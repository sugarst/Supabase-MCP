"""M4-only negative control after business_rollout.py. No governed catalog head in this lab."""
import hashlib
import json
import sys
import time

import lab
import m0
import m1
import m2
import m3
import m4


def control(stage, traces, context):
    m0.check_audit(traces, 1 if stage == "policy" else 2)
    if stage == "checked":
        return
    app = json.loads(lab.k("get", "deploy/delegation", "-o", "json"))
    pod = app["spec"]["template"]["spec"]
    index, volume = next((i, v) for i, v in enumerate(pod["volumes"]) if v["name"] == "catalog-delegation")
    current = lab.k("get", "cm", volume["configMap"]["name"], "-o", "json")
    raw = json.loads(current)["data"]["delegation.json"]
    context["previous"] = hashlib.sha256(raw.encode()).hexdigest()
    policy = json.loads(raw)
    previous = policy.pop("metadata", None)
    assert previous in (None, {}, {"orders": ["generic.read"]})
    original = json.dumps(policy, indent=2) + "\n"
    assert hashlib.sha256(original.encode()).hexdigest() == baseline["active"]
    # Explicit read scope on metadata. Keep the Generic projection, release ID and all tool names.
    policy["metadata"] = {} if previous else {"orders": ["generic.read"]}
    encoded = json.dumps(policy, indent=2) + "\n"
    active = hashlib.sha256(encoded.encode()).hexdigest()
    context.update(active=active)
    name = "business-policy-" + active[:12]
    lab.resource("ConfigMap", name, data={"delegation.json": encoded, "delegationSha256": active})
    app_index, container = next((i, c) for i, c in enumerate(pod["containers"]) if c["name"] == "delegation")
    patch = [dict(op="test", path="/metadata/resourceVersion", value=app["metadata"]["resourceVersion"])]
    root = "/spec/template/spec/"
    patch.append(dict(op="replace", path=root + f"volumes/{index}/configMap/name", value=name))
    env = {e["name"]: i for i, e in enumerate(container["env"])}
    path = root + f"containers/{app_index}/env/"
    patch.append(dict(op="replace", path=path + str(env["CATALOG_SHA256"]) + "/value", value=active))
    patch.append(dict(op="replace", path=path + str(env["CATALOG_APPROVED_SHA256"]) +
                      "/valueFrom/configMapKeyRef/name", value=name))
    lab.k("patch", "deployment/delegation", "--type=json", "-p", json.dumps(patch))
    lab.k("rollout", "status", "deploy/delegation", "--timeout=90s")
    assert m0.runtime_images() == images
    pods = m2.replicas(m1.assembly_digest())
    return dict(pods=[p["status"]["podIP"] for p in pods], active=active)


if __name__ == "__main__":
    if not __debug__:
        raise SystemExit("Assertions required")
    m0.attach("verify", sys.argv[1], "m4")
    m1.OUT = m3.OUT = m4.OUT
    baseline = json.loads((m4.OUT / "business.json").read_bytes())["baseline"]
    assert baseline["environment"] == lab.ns and baseline["epoch"] is None
    lab.images["order"] = baseline["services"]["order"]["image"]
    images = m0.runtime_images()
    pods = m2.replicas(m1.assembly_digest())
    values = dict(password=lab.read_secret("bootstrap")["admin"], orders=m0.orders(),
                  pods=[p["status"]["podIP"] for p in pods])
    lab.sql("delete from mcp_identity.bindings")
    assert lab.sql("select count(*) from mcp_identity.bindings") == "0"
    quiet = int(lab.sql("""select greatest(0,ceil(62-extract(epoch from
        (clock_timestamp()-max(received_at)))))::integer from mcp_private.audit_events"""))
    assert 0 <= quiet <= 62
    time.sleep(quiet)
    context = dict(namespace=lab.ns)
    result = m0.run_client(values, context, profile="m2", steps=("policy", "checked"),
                           handle=control, scenario=(m0.BASE / "business-policy.mjs").read_text(encoding="utf8"))
    result.update(context)
    (m4.OUT / "business-policy.json").write_text(json.dumps(result, indent=2))
    print("PASS distinct policy change", result["metrics"])
