"""Prepare an isolated platform from a committed revision. Only data crosses from the business bundle."""
import argparse
import json
import shutil
import subprocess
import zipfile
from pathlib import Path

from lifecycle_contract import inspect, parse, require, sha

ROOT = Path(__file__).resolve().parents[2]
OUT = Path("artifacts/m4")
INPUTS = ("catalog", "deploy", "docs/migrations", "tests/k3s", "tests/DatabaseChecks",
          "tests/p0", "tests/GenericMcp.Delegation.Tests/entry-contract.json", "tools",
          "samples/InventoryMcp/database", "samples/OrderExtension/database", "src/GenericMcp.Host/appsettings.json")
CONTROL = ("delegation", "discovery", "generic-extended", "generic", "inventory", "order", "stock")


def write(path, data):
    path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf8")


def git(root, *args):
    return subprocess.check_output(["git", "-C", str(root), *args], text=True).strip()


def scripts(root):
    return {p.name: sha(p.read_bytes()) for p in sorted((root / "tests/k3s").iterdir())
            if p.suffix in (".py", ".mjs")}


def stage(args):
    data, raw = inspect(args.bundle, args.approved)
    name = data["case"]["service"]
    destination = args.destination.resolve()
    destination.mkdir(parents=True, exist_ok=False)
    revision = git(ROOT, "rev-parse", "HEAD")
    archive = destination / "platform.zip"
    git(ROOT, "archive", "--format=zip", "--output=" + str(archive), revision, *INPUTS)
    with zipfile.ZipFile(archive) as z:
        z.extractall(destination)
    deps = Path("tools/GenericMcp.Catalog/node_modules")
    shutil.copytree(ROOT / deps, destination / deps)
    out = destination / OUT
    out.mkdir(parents=True)
    (out / "input").mkdir()
    for file, content in raw.items():
        (out / "input" / file).write_bytes(content)
    # The platform supplies its own four locks and captured control data, never the applicant.
    for file in ("images.json", "refs.json", "proofs.json", "locks.json"):
        shutil.copyfile(args.platform / file, out / file)
    evidence = out / "evidence"
    evidence.mkdir()
    for key in CONTROL:
        file = key + ".json"
        shutil.copyfile(args.evidence / file, evidence / file)
    units = data.get("workloads")
    workloads = units or {name:data["builds"]}
    for service in workloads:
        (evidence / (service + ".json")).write_bytes(raw[(service+"." if units else "")+"sdk.json"])
    registry = destination / "catalog/business"
    write(registry / "partners.v1.json", data["registry"])
    profiles = registry / "isolation-services.json"
    write(profiles, {**parse(profiles.read_bytes()), **{s:data["case"]["isolation"] for s in workloads}})
    locks = out / "locks.json"
    write(locks, {**parse(locks.read_bytes().removeprefix(b"\xef\xbb\xbf")), **{s:versions[0]["lock"] for s,versions in workloads.items()}})
    write(out / "lifecycle.json", data)
    write(out / "source.json", dict(platform=revision, scripts=scripts(destination)))
    git(destination, "init", "-q")
    git(destination, "config", "core.autocrlf", "false")
    git(destination, "add", "-f", "--", *[str(p) for p in INPUTS if p != "tools"],
        "tools/GenericMcp.Catalog/*.mjs", "tools/business_release.py", str(OUT))
    git(destination, "-c", "user.name=Isolated acceptance", "-c", "user.email=lab@example.invalid",
        "commit", "-qm", "Approve isolated test " + data["sha256"] + " on " + revision)
    print("PASS staged", name, git(destination, "rev-parse", "HEAD"))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("inspect").add_argument("bundle", type=Path)
    prepare = sub.add_parser("stage")
    prepare.add_argument("bundle", type=Path)
    for key in ("platform", "evidence", "destination"):
        prepare.add_argument("--" + key, required=True, type=Path)
    prepare.add_argument("--approved", required=True)
    run = sub.add_parser("run")
    run.add_argument("namespace")
    run.add_argument("--approved", required=True)
    run.add_argument("--commit", required=True)
    args = parser.parse_args()
    if args.command == "inspect":
        data, _ = inspect(args.bundle)
        print(json.dumps(dict(case=data["case"], sha256=data["sha256"], files=data["hashes"]), indent=2))
    elif args.command == "stage":
        stage(args)
    else:
        require(Path.cwd().resolve() == ROOT and git(ROOT, "rev-parse", "HEAD") == args.commit,
                "run in the approved isolated export")
        require(not git(ROOT, "status", "--porcelain", "--untracked-files=no"), "modified platform inputs")
        data, _ = inspect(OUT / "input", args.approved)
        require(data == parse((OUT / "lifecycle.json").read_bytes()), "registration drift")
        source = parse((OUT / "source.json").read_bytes())
        require(source["scripts"] == scripts(ROOT), "acceptance scripts changed")
        from lifecycle_run import exercise
        exercise(args.namespace, args.commit, data, source)
        require(source["scripts"] == scripts(ROOT) and not git(ROOT, "status", "--porcelain", "--untracked-files=no"),
                "modified platform or scripts during acceptance")
        (OUT / "summary.pending").rename(OUT / "lifecycle-results.json")
        print("PASS lifecycle and frozen platform scripts", data["sha256"])


if __name__ == "__main__":
    main()
