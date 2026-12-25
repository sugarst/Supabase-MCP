"""Read-only cross-check of synthetic lab receipts, including the separate consumer build."""
import argparse
import hashlib
import json
import sqlite3
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from business_release import digest, check_state


def load(file):
    return json.loads(file.read_text(encoding="utf-8-sig"))


def sha(file):
    return hashlib.sha256(file.read_bytes()).hexdigest()


def verify_fault(record,fault,platform,images):
    assert record["recovery"]=="verified" and record["fault"]==fault
    assert record["platform"]==platform["after"]["platform"]
    assert record["policy"]==platform["after"]["isolation"] and record["runtimeImages"]==images
    assert record["businessPods"]==platform["businessPods"]
    tool,lookup = ("check_order","get_orders") if fault=="order" else ("check_stock","get_stock_items")
    metrics = record["metrics"]
    assert len(record["summary"])==2 and len(metrics["burst"])==16
    for i,wave in enumerate(record["summary"]):
        samples = metrics["burst"][8*i:8*i+8]
        assert sum(s["outcome"]=="aborted" for s in samples)==1-i
        assert all(s["outcome"]=="aborted" or s["outcome"].startswith("error-") for s in samples)
        assert len(wave)==3 and all(e["n"]==e["traces"] for e in wave)
        assert {(e["service"],e["tool"],e["outcome"]):e["n"] for e in wave}=={
            (fault,tool,"rate_limited"):7,(fault,tool,"cancelled"):1,("generic",lookup,"cancelled"):1}
    assert metrics["burst"][8]["ms"]>=4000
    for name,p95,budget in (("samples","readP95",500),("checks","controlP95",2000)):
        values=metrics[name]
        assert len(values)==20 and min(values)>0 and sorted(values)[18]==metrics[p95]<=budget


def verify(root, builds, feed, *, b15_only=False):
    def read(name):
        return load(root / (name + ".json"))

    packages = load(builds / "packages.json")
    assert len(packages) == 9 and packages == {p.name: sha(p) for p in feed.glob("*.nupkg")}
    refs, proofs = read("refs"), read("proofs")
    for version in ("a", "b", "inventory"):
        proof = proofs[version]
        assert refs[version].endswith("@"+proof["digest"])
        assert proof["commit"] == (builds/(version+".commit")).read_text().strip()
        files = {p.name: "sha256:"+sha(p) for p in (builds/version).iterdir()
                 if p.is_file() and p.name != "web.config" and not p.name.endswith(".staticwebassets.endpoints.json")}
        assert proof["files"] == files
    a,b = (proofs[key]["files"] for key in ("a","b"))
    assert a.keys() == b.keys() and [k for k in a if a[k]!=b[k]] == ["OrderMcp.Domain.dll"]
    assert sha(builds/"evidence-a/order.json") == sha(builds/"evidence-b/order.json")
    for key, project in (("order","OrderMcp"),("inventory","InventoryMcp")):
        assert sha(builds/project/(project+".Host")/"packages.lock.json") == read("locks")[key]

    owner = read("plan-2")["owner"]
    baseline = read("access")["baseline"]
    assert (baseline["revision"],baseline["epoch"]) == (2,2)
    assert all(read("plan-"+str(r))["owner"]==owner for r in (1,2,4))
    check_state(baseline)
    required = ["roll","platform","isolation","isolation-inventory"]
    if not b15_only:
        required.extend(["native","browser","audit-gap","race"])
    assert all(read(k)["namespace"]==owner["name"] for k in required)
    images = dict(read("images"),generic=refs["generic"],inventory=refs["inventory"],order=refs["a"])
    observed = {k:v.split("@")[1] for k,v in images.items()}
    assert len(images)==11
    if not b15_only:
        assert observed==read("native")["runtimeImages"]==read("browser")["runtimeImages"]
    assert observed["delegation"] == proofs["delegation"]["digest"]
    assert observed["generic"] == proofs["generic"]["digest"]
    roll,platform = read("roll"),read("platform")
    assert roll["baseline"] == baseline and roll["metrics"]["orders"] == roll["metrics"]["stock"] == 8
    assert [w["stage"] for w in roll["windows"]] == ["promote","rollback"]
    with sqlite3.connect((root/"rules.db").resolve().as_uri()+"?mode=ro",uri=True) as db:
        rows = db.execute("select seq,id,body,receipt from journal order by seq").fetchall()
    journal = {}
    previous = None
    for seq,key,body,receipt in rows:
        plan = json.loads(body)
        assert plan["seq"] == seq == len(journal)+1 and digest(plan)==key and len(receipt)==64
        assert plan["previous"] == previous
        if previous:
            assert plan["before"] == journal[seq-1]["after"]
        previous = key
        journal[seq] = plan
    for w,k in zip(roll["windows"],("b","a"),strict=True):
        sample, = [s for s in roll["metrics"]["samples"] if s["phase"] == "during-"+w["stage"]]
        assert w["start"] <= sample["start"] <= sample["start"]+sample["elapsed"] <= w["end"]
        plan = journal[w["seq"]]
        assert digest(plan)==w["plan"] and plan["evidence"]==digest(proofs[k])
        assert plan["commit"]==proofs[k]["commit"] and plan["service"]=="order"
        expected = json.loads(json.dumps(baseline))
        expected["services"]["order"]["image"] = refs[k]
        assert plan["after"]==expected
    assert journal[roll["windows"][0]["seq"]]["before"]==baseline
    assert journal[roll["windows"][1]["seq"]]["kind"]=="rollback"
    assert journal[len(journal)]["kind"]=="platform" and previous==platform["plan"]
    after = platform["after"]
    assert journal[len(journal)]["after"]==after and after["services"]==baseline["services"]
    assert (after["revision"],after["epoch"]) == (4,3) and after["active"]!=baseline["active"]
    assert read("plan-4")["state"]["services"]["order"]["image"].split("@")[1]!=observed["order"]
    check_state(after)
    assert platform["metrics"]==dict(old=403,stale=409,reauthorized=True,revoked=401)
    if not b15_only:
        race = read("race")
        assert race["before"]["epoch"]==3 and race["after"]==dict(race["before"],epoch=4)
        assert race["metrics"]["blocked"]==403 and race["rejected"] not in {row[1] for row in rows}
        assert read("audit-gap")["exception"]["attempts"]==1
        assert race["metrics"]["patHint"] is False
        assert read("browser")["stockCheck"] and read("browser")["stockRead"]==read("browser")["stockExport"]==403
        assert read("native")["businessTraces"]==4 and read("native")["insufficientScope"]==403
    verify_fault(read("isolation"),"order",platform,observed)
    verify_fault(read("isolation-inventory"),"inventory",platform,observed)
    return dict(scope="B15" if b15_only else "full",owner=owner,images=observed,packages=digest(packages),
                journal=digest(rows),results={k:sha(root/(k+".json")) for k in [*required,"access","proofs","locks"]})


if __name__ == "__main__":
    if not __debug__:
        raise SystemExit("Assertions required")
    parser = argparse.ArgumentParser()
    for name in ("root","builds","feed"):
        parser.add_argument(name,type=Path)
    parser.add_argument("--b15-only",action="store_true",help="No browser, native, revocation or audit outage sign-off")
    args = parser.parse_args()
    print(json.dumps(verify(args.root,args.builds,args.feed,b15_only=args.b15_only),indent=2))
