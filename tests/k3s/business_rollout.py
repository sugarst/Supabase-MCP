"""Isolated M4 extension. Invoke after m4.py report, before destroy. No platform activation."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import sys
import time

import lab
import m0
import m1
import m2
import m3
import m4

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools"))
from business_release import Ledger, deployment_spec, digest, image_patch


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def observe():
    objects = json.loads(lab.k("get", "deploy,pods,cm,networkpolicy,svc", "-o", "json"))["items"]
    protected = {}
    target = None
    for obj in objects:
        meta = obj["metadata"]
        name = meta["name"]
        key = obj["kind"] + "/" + name
        if key == "Deployment/order":
            target = obj
            protected[key] = meta["uid"]
        elif obj["kind"] == "Pod":
            if meta["labels"]["app"] == "order":
                continue
            protected[key] = [meta["uid"], [(c["imageID"], c["restartCount"], c["ready"])
                                           for c in obj["status"]["containerStatuses"]]]
        else:
            protected[key] = [meta["uid"], meta.get("generation"), obj.get("spec"), obj.get("data")]
        if key == "Deployment/delegation":
            app = next(c for c in obj["spec"]["template"]["spec"]["containers"] if c["name"] == "delegation")
            active = next(e["value"] for e in app["env"] if e["name"] == "CATALOG_SHA256")
    assert active == "f15a9ccf6241abe72b4481f5899749bfd7091a74191c7d7a692d0fb8e78bdba6"
    item = dict(deployment="order", container="order", contract=contract, rights=active, sdk=sdk)
    spec, idx, image = deployment_spec(target, item)
    pod = target["spec"]["template"]["spec"]
    app = pod["containers"][idx]
    assert not pod.get("initContainers") and not app.get("command") and not app.get("args")
    assert all(m["mountPath"] in ("/tls", "/identity") for m in app["volumeMounts"])
    item.update(spec=spec, image=image)
    manifest = sha(Path(os.environ["M0_RELEASE"]) / "manifest.json")
    assert manifest == "091a3707ade6f1c421b12af458d2fccdeeb9229370162788eac0e239b59f5c2f"
    state = dict(environment=lab.ns, revision=1, epoch=None, manifest=manifest, active=active,
                 platform=digest(protected), services={"order": item})
    return state, target


def switch(plan, target):
    patch = image_patch(plan, target)
    lab.k("patch", "deployment/order", "--type=json", "-p", json.dumps(patch))
    lab.k("rollout", "status", "deploy/order", "--timeout=90s")
    lab.images["order"] = plan["after"]["services"]["order"]["image"]
    m0.runtime_images()
    m2.replicas(assembly)
    assert observe()[0] == plan["after"], "non-target drift"
    print("PASS image and non-target observations", lab.images["order"].split("@")[1], flush=True)


def control(stage, traces, context):
    m0.check_audit(traces, {"promote": 2, "rollback": 5, "verified": 8}[stage])
    state, target = observe()
    if "pending" in context:
        assert ledger.reconcile(context["pending"], state, digest(traces)) == "active"
    if stage == "promote":
        context["base"] = ledger.head()["seq"]
    if stage == "verified":
        return
    key = "b" if stage == "promote" else "a"
    plan = ledger.propose(state, "order", refs[key], args.commit, key, proof[key],
                          rollback=context["base"] if stage == "rollback" else None)
    # The lab approval is local to these two test artifacts. No production signing here.
    context["pending"] = digest(plan)
    current, target = observe()
    approved = ledger.begin(plan, current, context["pending"], "isolated-lab")
    switch(approved, target)


if __name__ == "__main__":
    if not __debug__:
        raise SystemExit("Assertions required")
    parser = argparse.ArgumentParser()
    parser.add_argument("namespace")
    parser.add_argument("pair", type=Path)
    parser.add_argument("commit")
    args = parser.parse_args()
    m0.attach("verify", args.namespace, "m4")
    m1.OUT = m3.OUT = m4.OUT
    evidence = json.loads((m4.OUT / "acceptance.json").read_bytes())
    assembly = m1.assembly_digest()
    assert evidence["namespace"] == lab.ns and evidence["assemblySha256"] == assembly
    refs = json.loads((args.pair / "refs.json").read_bytes())
    assert set(refs) == {"a", "b"}
    contract = sha(args.pair / "evidence-a/order.json")
    assert contract == sha(args.pair / "evidence-b/order.json")
    sdk = sha(args.pair / "source/OrderMcp.Host/packages.lock.json")
    proof = {k: digest([refs[k], sha(args.pair / k / "OrderMcp.Domain.dll"), contract, sdk]) for k in refs}
    state, target = observe()
    if "isolation" not in state:
        raise SystemExit("B15: frozen M0 lacks a resource budget. Use governed.py with the current approved bundle.")
    actual = state["services"]["order"]["image"]
    assert actual in (lab.images["order"], refs["a"]), "unexpected initial image"
    lab.images["order"] = actual
    m0.runtime_images()
    # M0 deliberately uses Recreate. Restore the archive's rollout strategy BEFORE the SDK baseline.
    strategy = dict(type="RollingUpdate", rollingUpdate=dict(maxSurge=1, maxUnavailable=0))
    if target["spec"]["strategy"] != strategy:
        assert target["spec"]["strategy"] == {"type": "Recreate"}
        assert not (m4.OUT / "business-rolling.db").exists()
        patch = [dict(op="test", path="/metadata/resourceVersion", value=target["metadata"]["resourceVersion"]),
                 dict(op="replace", path="/spec/strategy", value=strategy)]
        lab.k("patch", "deployment/order", "--type=json", "-p", json.dumps(patch))
        lab.k("rollout", "status", "deploy/order", "--timeout=90s")
        state, target = observe()
        assert target["spec"]["strategy"] == strategy
        print("SETUP original rolling strategy (outside rule release)", flush=True)
    ledger = Ledger(m4.OUT / "business-rolling.db")
    if actual != refs["a"]:
        # Only the initial SDK cutover is outside the R sequence.
        import copy
        after = copy.deepcopy(state)
        after["services"]["order"]["image"] = refs["a"]
        switch(dict(before=state, after=after, kind="release", service="order"), target)
    state, _ = observe()
    context = {}
    pending = ledger.pending()
    if pending:
        assert pending["kind"] == "rollback" and pending["after"] == state
        context["pending"] = digest(pending)  # acknowledge only after a fresh successful A probe
    elif not ledger.head():
        ledger.migrate(state, "M4 baseline + SDK cutover")
    else:
        assert state == ledger.head()["after"]
    quiet = int(lab.sql("""select greatest(0,ceil(62-extract(epoch from
        (clock_timestamp()-max(received_at)))))::integer from mcp_private.audit_events"""))
    assert 0 <= quiet <= 62
    time.sleep(quiet)
    pods = m2.replicas(assembly)
    # M4 rollback opens a synthetic desktop link. Start the PAT scenario with fresh fixtures.
    lab.sql("delete from mcp_identity.bindings")
    assert lab.sql("select count(*) from mcp_identity.bindings") == "0"
    values = dict(password=lab.read_secret("bootstrap")["admin"], orders=m0.orders(),
                  pods=[p["status"]["podIP"] for p in pods])
    try:
        result = m0.run_client(values, context, profile="m2", steps=("promote", "rollback", "verified"),
                               handle=control, scenario=(m0.BASE / "business-client.mjs").read_text(encoding="utf8"))
    finally:
        lab.sql("delete from mcp_identity.bindings")
    assert ledger.head()["seq"] == context["base"] + 2 and ledger.head()["after"] == state
    result.update(baseline=state, images=refs, assembly=assembly, mode="M4-overlay")
    (m4.OUT / "business.json").write_text(json.dumps(result, indent=2))
    print("PASS A -> B -> A", result["metrics"])
