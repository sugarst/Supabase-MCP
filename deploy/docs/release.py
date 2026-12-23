"""Prepare locally. Only publish the exact image and manifests approved by the operator."""
import argparse
import base64
import hashlib
from http.client import HTTPSConnection
import json
import os
import re
from pathlib import Path
import shutil
import ssl
import subprocess
import sys
import tarfile
import tempfile
import time
from urllib.parse import urlsplit


HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
OUTPUT = ROOT / "artifacts/docs"
ARCHIVE = OUTPUT / "candidate.tar"
REGISTRY = os.environ.get("MCP_REGISTRY", "registry.example.invalid")
ORIGIN = os.environ.get("MCP_DOCS_ORIGIN", "https://mcp.example.invalid")
EXPECTED = os.environ.get("MCP_EXPECTED_API", "")
REPO = "infra/generic-mcp-docs"


def run(*args, **kwargs):
    return subprocess.run(args, cwd=ROOT, check=True, **kwargs)


def prepare():
    OUTPUT.mkdir(parents=True, exist_ok=True)
    npm = "npm.cmd" if os.name == "nt" else "npm"
    run(npm, "--prefix", "site", "test", env={**os.environ, "MCP_DOCS_GATEWAY": "1"})
    with tempfile.TemporaryDirectory(dir=OUTPUT) as temp:
        context = Path(temp)
        shutil.copytree(ROOT / "site/dist-gateway", context / "dist")
        for name in ("LICENSE", "NOTICE", "THIRD_PARTY_NOTICES.md", "third-party.csv"):
            shutil.copy(ROOT / name, context / "dist")
        shutil.copy(HERE / "nginx.conf", context)
        run("docker", "build", "--platform=linux/amd64", "--provenance=false", "--network=none",
            "--iidfile", str(context / "image-id"), "-f", str(HERE / "Dockerfile"), temp)
        image = (context / "image-id").read_text().strip()
        run("docker", "run", "--rm", "--read-only", "--network=none", "--cap-drop=ALL",
            "--tmpfs", "/tmp:rw,noexec,nosuid", image, "-t")
        run("docker", "save", "-o", str(context / "image.tar"), image)
        (context / "image.tar").replace(ARCHIVE)


def blob(archive, ref):
    digest = ref["digest"]
    data = archive.extractfile("blobs/" + digest.replace(":", "/")).read()
    if "sha256:" + hashlib.sha256(data).hexdigest() != digest:
        raise ValueError("Image digest mismatch")
    return data


def upload(archive, ref, manifest, version):
    context = ssl.create_default_context(cafile=os.environ["MCP_HARBOR_CA"])

    def request(method, path, expected, body=None, **headers):
        conn = HTTPSConnection(REGISTRY, context=context, timeout=120)
        try:
            conn.request(method, path, body=body, headers=headers)
            response = conn.getresponse()
            data = response.read()
            if response.status not in expected:
                raise RuntimeError(f"Harbor {method} {path.split('?')[0]} HTTP {response.status}")
            return response, data
        finally:
            conn.close()

    username = os.environ["MCP_HARBOR_USER"]
    password_file = Path(os.environ["MCP_HARBOR_PASSWORD_FILE"])
    password = password_file.read_text(encoding="utf-8-sig").strip()
    basic = base64.b64encode(f"{username}:{password}".encode()).decode()
    _, data = request("GET", f"/service/token?service=harbor-registry&scope=repository:{REPO}:pull,push",
                      {200}, Authorization="Basic " + basic)
    auth = {"Authorization": "Bearer " + json.loads(data)["token"]}
    prefix = f"/v2/{REPO}/"
    image = json.loads(manifest)
    for item in [image["config"], *image["layers"]]:
        digest = item["digest"]
        exists, _ = request("HEAD", prefix + "blobs/" + digest, {200, 404}, **auth)
        if exists.status == 200:
            continue
        session, _ = request("POST", prefix + "blobs/uploads/", {202}, **auth)
        target = urlsplit(session.getheader("Location"))
        if target.netloc not in ("", REGISTRY) or not target.path.startswith(prefix):
            raise ValueError("Unexpected Harbor upload location")
        query = target.query + "&" if target.query else ""
        request("PUT", target.path + "?" + query + "digest=" + digest, {201},
                blob(archive, item), **auth, **{"Content-Type": "application/octet-stream"})
    path = prefix + "manifests/" + version
    request("PUT", path, {201}, manifest, **auth, **{"Content-Type": ref["mediaType"]})
    result, _ = request("HEAD", path, {200}, **auth, Accept=ref["mediaType"])
    if result.getheader("Docker-Content-Digest") != ref["digest"]:
        raise RuntimeError("Harbor returned a different image digest")


def watch():
    """Rebuild local candidates on Markdown changes. Never contact the cluster."""
    previous = None
    while True:
        paths = [*ROOT.glob("*.md"), ROOT / "LICENSE", ROOT / "NOTICE", ROOT / "third-party.csv", ROOT / "deploy/k3s/README.md",
                 ROOT / "src/GenericMcp.Core/README.md", ROOT / "src/GenericMcp.Tools/Generated/README.md",
                 *(ROOT / "docs").rglob("*.md")]
        try:
            current = {path: path.stat().st_mtime_ns for path in paths if path.is_file()}
        except FileNotFoundError:
            time.sleep(1)
            continue
        if current != previous:
            previous = current
            result = subprocess.run([sys.executable, str(__file__), "prepare"], cwd=ROOT)
            if result.returncode:
                print("Build failed. Waiting for another edit.", flush=True)
            else:
                print("Local candidate ready. No upload or deployment performed.", flush=True)
        time.sleep(3)


def target_host(origin):
    # Limit substitutions to a DNS name and optional TCP port, never URL paths
    # or userinfo. Fail before rendering YAML or passing secrets to a client.
    if not re.fullmatch(r"https://[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?(?::[0-9]{1,5})?", origin):
        raise ValueError("Expected an HTTPS origin without credentials or path")
    parsed = urlsplit(origin)
    if parsed.port == 0 or ".." in parsed.hostname or any(
            part.startswith("-") or part.endswith("-") for part in parsed.hostname.split(".")):
        raise ValueError("Invalid origin")
    return parsed.hostname


def render(digest):
    if not re.fullmatch("sha256:[a-f0-9]{64}", digest):
        raise ValueError("Invalid image digest")
    target_host("https://" + REGISTRY)
    template = (HERE / "resources.yaml").read_text(encoding="utf-8")
    return (template.replace("IMAGE_DIGEST", digest).replace("REGISTRY_HOST", REGISTRY)
            .replace("DOCS_HOST", target_host(ORIGIN)).encode())


def main():
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="action", required=True)
    commands.add_parser("prepare", help="build and test a local candidate once")
    commands.add_parser("watch", help="rebuild locally on Markdown changes, without publishing")
    commands.add_parser("publish", help="deploy only the approved version to a configured cluster").add_argument("approved_version")
    args = parser.parse_args()
    target_host(ORIGIN)
    target_host("https://" + REGISTRY)
    if EXPECTED:
        target_host(EXPECTED)
    if args.action == "watch":
        return watch()
    if args.action == "prepare":
        prepare()
        (OUTPUT / "target.json").write_text(json.dumps([ORIGIN, REGISTRY, EXPECTED]), encoding="utf8")
    if json.loads((OUTPUT / "target.json").read_text(encoding="utf8")) != [ORIGIN, REGISTRY, EXPECTED]:
        raise SystemExit("Target changed. Prepare a new candidate.")
    with tarfile.open(ARCHIVE) as archive:
        ref, = json.load(archive.extractfile("index.json"))["manifests"]
        manifest = blob(archive, ref)
        resources = render(ref["digest"])
        # Bind approval to the complete origin (including port) and API endpoint.
        resources += f"\n# origin {ORIGIN} api {EXPECTED}\n".encode()
        version = hashlib.sha256(resources).hexdigest()[:16]
        print("Image:", ref["digest"], "Version:", version, flush=True)
        if args.action == "prepare":
            return
        if args.approved_version != version:
            raise SystemExit("Candidate changed. Review and approve the new version first.")
        if not EXPECTED or any(target_host(url).endswith(".invalid") for url in
                               (ORIGIN, "https://" + REGISTRY, EXPECTED)):
            raise SystemExit("Configure the target before preparing a release")
        for key in ("MCP_HARBOR_USER", "MCP_GATEWAY_CA", "MCP_HARBOR_CA",
                    "MCP_HARBOR_PASSWORD_FILE", "MCP_KUBECONFIG"):
            if not os.environ.get(key):
                raise SystemExit("Missing " + key)
            if key != "MCP_HARBOR_USER" and not Path(os.environ[key]).is_file():
                raise SystemExit("Missing local file for " + key)
        kube = ["kubectl", "--kubeconfig", os.environ["MCP_KUBECONFIG"],
                "--namespace=supabase", "--request-timeout=120s"]
        server = run(*kube, "config", "view", "--minify", "-o", "jsonpath={.clusters[0].cluster.server}",
                     capture_output=True).stdout
        if server != EXPECTED.encode():
            raise SystemExit("Unexpected Kubernetes API endpoint")
        run(*kube, "apply", "--dry-run=server", "-f", "-", input=resources)
        upload(archive, ref, manifest, version)
    run(*kube, "apply", "-f", "-", input=resources)
    run(*kube, "rollout", "status", "deployment/generic-mcp-docs", "--timeout=100s")
    run("node", str(HERE / "verify.mjs"), os.environ["MCP_GATEWAY_CA"])


if __name__ == "__main__":
    main()
