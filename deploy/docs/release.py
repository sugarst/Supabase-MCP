"""Prepare locally. Only publish the exact image and manifests approved by the operator."""
import argparse
import base64
import hashlib
from http.client import HTTPSConnection
import json
import os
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
CLUSTER = Path(os.environ.get("MCP_K3S", "./.local/cluster"))
KUBE = ["kubectl", "--kubeconfig", str(CLUSTER / ".local/kubeconfig/k3s-example.yaml"),
        "--namespace=supabase", "--request-timeout=120s"]
REGISTRY = "registry.example.invalid"
REPO = "infra/generic-mcp-docs"


def run(*args, **kwargs):
    return subprocess.run(args, cwd=ROOT, check=True, **kwargs)


def prepare():
    OUTPUT.mkdir(parents=True, exist_ok=True)
    npm = "npm.cmd" if os.name == "nt" else "npm"
    run(npm, "--prefix", "site", "test", env={**os.environ, "MCP_DOCS": "1"})
    with tempfile.TemporaryDirectory(dir=OUTPUT) as temp:
        context = Path(temp)
        shutil.copytree(ROOT / "site/dist-example", context / "dist")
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
    # Docker Desktop does not trust the internal CA. Use Harbor's scoped registry
    # token over verified TLS, without changing global trust or storing a login.
    # The existing LAN certificate lacks an Authority Key Identifier. Use the
    # project's TLS client profile, with hostname and CA validation required.
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.load_verify_locations(cafile=str(CLUSTER / "deploy/harbor/ca.crt"))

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

    username = os.environ.get("MCP_HARBOR_USER", "admin")
    password_file = Path(os.environ.get("MCP_HARBOR_PASSWORD_FILE", CLUSTER / ".local/harbor/private/admin.txt"))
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
        paths = [ROOT / "README.md", ROOT / "deploy/k3s/README.md",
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


def main():
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="action", required=True)
    commands.add_parser("prepare", help="build and test a local candidate once")
    commands.add_parser("watch", help="rebuild locally on Markdown changes, without publishing")
    commands.add_parser("publish", help="deploy only the approved version to example").add_argument("approved_version")
    args = parser.parse_args()
    if args.action == "watch":
        return watch()
    if args.action == "prepare":
        prepare()
    with tarfile.open(ARCHIVE) as archive:
        ref, = json.load(archive.extractfile("index.json"))["manifests"]
        manifest = blob(archive, ref)
        resources = (HERE / "resources.yaml").read_text().replace("IMAGE_DIGEST", ref["digest"]).encode()
        version = hashlib.sha256(resources).hexdigest()[:16]
        print("Image:", ref["digest"], "Version:", version, flush=True)
        if args.action == "prepare":
            return
        if args.approved_version != version:
            raise SystemExit("Candidate changed. Review and approve the new version first.")
        server = run(*KUBE, "config", "view", "--minify", "-o", "jsonpath={.clusters[0].cluster.server}",
                     capture_output=True).stdout
        if server != b"https://192.0.2.10:6443":
            raise SystemExit("Unexpected Kubernetes API endpoint")
        run(*KUBE, "apply", "--dry-run=server", "-f", "-", input=resources)
        upload(archive, ref, manifest, version)
    run(*KUBE, "apply", "-f", "-", input=resources)
    run(*KUBE, "rollout", "status", "deployment/generic-mcp-docs", "--timeout=100s")
    run("node", str(HERE / "verify.mjs"), str(CLUSTER / "deploy/example/example-ca.crt"))


if __name__ == "__main__":
    main()
