"""Exercise the operator ledger with actual verified and rendered bundles, no cluster access."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools"))
from business_release import Ledger, digest, deployment_spec, check_live


def render(request, approved=None):
    path = work / "input.json"
    path.write_text(json.dumps(request), encoding="utf8")
    command = ["node", str(ROOT / "tools/GenericMcp.Catalog/implementation.mjs"), str(path)]
    if approved:
        path = work / "approved.json"
        path.write_text(json.dumps(approved), encoding="utf8")
        command.append(str(path))
    result = json.loads(subprocess.check_output(command))
    check_live(result["state"],result["objects"])
    return result


def apply(plan):
    key = digest(plan)
    current = ledger.head()["after"]
    approved = ledger.begin(plan, current, key, "offline-rehearsal")
    output = render(request, approved["after"])
    assert ledger.reconcile(key, output["state"], output["renderedSha256"]) == "active"
    return output["state"]


if __name__ == "__main__":
    if not __debug__:
        raise SystemExit("Assertions required")
    review = Path(sys.argv[1]).resolve()
    report = json.loads(review.read_bytes())
    assert report["offlineOnly"]
    with tempfile.TemporaryDirectory() as directory:
        work = Path(directory)
        ledger = Ledger(work / "rehearsal.db")
        try:
            for stage in report["profiles"]["business"]:
                original = stage["plan"]
                record = original["record"]
                revision = record["revision"]
                sdk = {w["name"]: digest(w["name"]) for w in original["identity"]["workloads"]}
                request = dict(directory=str(review.parent / "business" / f"r{revision}"),
                               manifest=record["manifestSha256"], environment=record["environment"],
                               epoch=revision, sdk=sdk)
                initial = render(request)
                archive = initial["state"]
                for item in archive["services"].values():
                    obj, = [o for o in initial["objects"] if o["kind"] == "Deployment" and
                            o["metadata"]["name"] == item["deployment"]]
                    spec, _, image = deployment_spec(obj, item)
                    assert spec == item["spec"] and image == item["image"]
                assert archive["active"] == record["policySha256"]
                if revision == 1:
                    ledger.migrate(archive, "offline-rehearsal")
                    current = archive
                    # First install A, then release B, roll back to A with a higher sequence.
                    refs = ["registry.example.invalid/mcp/order@sha256:" + digest(k) for k in "ab"]
                    for i in (0, 1, 0):
                        rollback = 2 if ledger.head()["seq"] == 3 else None
                        current = apply(ledger.propose(current, "order", refs[i], report["sourceBase"],
                                                       str(i), digest(refs[i]), rollback=rollback))
                    assert ledger.head()["seq"] == 4 and current["epoch"] == 1
                else:
                    live = ledger.head()["after"]
                    current = apply(ledger.platform(live, archive, original["planSha256"]))
                assert current["services"]["order"]["image"] == refs[0]
                assert current["services"].keys() == sdk.keys()
                assert current["manifest"] == request["manifest"]
                assert render(request) == initial, "archived bundle mutated"
                print("PASS offline revision", revision, "seq", ledger.head()["seq"], sorted(sdk))
        finally:
            ledger.db.close()
