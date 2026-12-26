"""Disposable, UID-bound F4 acceptance. The platform is never exposed outside this lab."""
import argparse
import copy
import json
import secrets

import governed as g
from governed import lab, m0, m1, m3, m4, OUT, read, load_plan, check_head


def realm(config, service="partner"):
    g.realm(config)
    for name in ([service] if isinstance(service, str) else service):
        add_identity(config, name)


def add_identity(config, service):
    config["clientScopes"].append(dict(name=service + ".check", protocol="openid-connect",
        attributes={"include.in.token.scope": "true"}))
    for client in config["clients"]:
        if client["clientId"] in ("desktop", m0.AGENT, "mcp-console", "exchange"):
            client["optionalClientScopes"].append(service + ".check")
        if client["clientId"] == "exchange":
            template, = [m for m in client["protocolMappers"]
                         if m["config"].get("included.client.audience") == "inventory-mcp"]
            mapper = copy.deepcopy(template)
            mapper["name"] = mapper["config"]["included.client.audience"] = service + "-mcp"
            client["protocolMappers"].append(mapper)
    config["clients"].append(dict(clientId=service + "-mcp", protocol="openid-connect", bearerOnly=True))


def access_rule(enabled, service="partner"):
    # Do not re-apply unrelated rules or take ownership of API ingress as a whole.
    policy = json.loads(lab.k("get","networkpolicy/api","-o","json"))
    entries = policy["spec"]["ingress"]
    rule = {"from":[{"podSelector":{"matchLabels":{"app":service}}}],"ports":[{"port":8443,"protocol":"TCP"}]}
    assert entries.count(rule)<=1
    if (rule in entries) == enabled:
        return
    update = dict(op="add",path="/spec/ingress/-",value=rule) if enabled else dict(
        op="remove",path="/spec/ingress/"+str(entries.index(rule)))
    lab.k("patch","networkpolicy/api","--type=json","-p",json.dumps([
        dict(op="test",path="/spec/ingress",value=entries),update]))
    after = json.loads(lab.k("get","networkpolicy/api","-o","json"))["spec"]["ingress"]
    assert after == (entries+[rule] if enabled else [e for e in entries if e!=rule])


def deploy(revision, service="partner", *, active=None):
    release = load_plan(revision)
    services = tuple(release["state"]["services"])
    if active is None:
        active = revision in (5,7,9)
    names = [service] if isinstance(service, str) else service
    assert set(services) == ({"order", *names} if active else {"order"})
    if g.head() is None or g.head()["revision"] != revision:
        g.activate(release)
    check_head(release)
    items = g.lab_objects(release, services)
    reuse = bool(lab.k("get","secret/internal-signing","--ignore-not-found","-o","name"))
    m4.configure(items, immutable=True, reuse_signer=reuse)
    lab.resource("ConfigMap","catalog-approval",data={"environment":g.ENV,"delegationSha256":release["state"]["active"]})
    lab.k("apply","--server-side","-f","-",data=json.dumps(dict(apiVersion="v1",kind="List",items=items)))
    for name in ("generic",*services,"gateway","delegation"):
        lab.k("rollout","status","deploy/"+name,"--timeout=90s")
    if revision==1:
        m0.restrict()
    else:
        for name in names:
            access_rule(active, name)
    print("PASS deployed revision", revision, flush=True)


def run(stage):
    refs = read("refs.json")
    lab.images.update(order=refs["a"], generic=refs["generic"], partner=refs["partner"])
    proofs = read("proofs.json")
    for key in ("order","generic","delegation","partner"):
        assert proofs[key]["digest"] == lab.images[key].split("@")[1]
    if stage=="report":
        report()
    elif stage=="withdraw":
        withdraw()
    elif stage=="drain":
        drain()
    elif stage=="recover":
        check_head(load_plan(6))
        access_rule(False)
        validate_partner(read("active.json")["traces"])
        deploy(7)
    elif stage in ("deploy1","deploy5","deploy7","deploy9"):
        deploy(int(stage[-1]))
    else:
        verify(stage)


def replicas():
    rows = json.loads(lab.k("get","pods","-l","app=delegation","-o","json"))["items"]
    addresses = [p["status"]["podIP"] for p in rows if not p["metadata"].get("deletionTimestamp")]
    assert len(addresses)==2
    return addresses


def withdraw():
    revision = g.head()["revision"]
    assert revision in (5,7,9)
    state = load_plan(revision)
    check_head(state)
    validate_partner(read("active.json")["traces"])
    def retire(stage,traces,context):
        if stage=="old-denied":
            assert traces in ([401],[403])
            print("PASS old PAT denied",traces[0],flush=True)
            return
        assert len(traces)==1
        validate_partner([traces[0],read("active.json")["traces"][1]])
        deploy(revision+1)
        return dict(pods=replicas(),active=check_head(load_plan(revision+1))["active"])
    result = g.client(state["state"],replicas(),("retire","old-denied"),retire,"partner-exit.mjs")
    (OUT/("withdraw"+str(revision+1)+".json")).write_text(json.dumps(result["metrics"]))
    print("PASS withdrawn",result["metrics"],flush=True)


def drain():
    release = load_plan(10)
    check_head(release)
    assert read("withdraw10.json")["old"] in (401,403) and read("withdraw10.json")["stale"]==409
    validate_partner(read("active.json")["traces"])
    # Only objects removed from the verified archive in this synthetic namespace.
    def objects(plan):
        return {(o["kind"].lower(),o["metadata"]["name"]) for o in g.render(plan)}
    removed = set().union(*(objects(load_plan(r)) for r in (5,6,7,8,9))) - objects(release)
    assert {("deployment","partner"),("service","partner"),("networkpolicy","partner")} <= removed
    assert all(kind=="configmap" or name=="partner" for kind,name in removed)
    lab.k("delete","deployment/partner","--cascade=foreground","--wait=true","--ignore-not-found")
    assert not lab.k("get","pods","-l","app=partner","-o","name")
    retired = [k+"/"+n for k,n in sorted(removed) if k!="deployment"]
    retired.extend(["secret/partner-env","secret/partner-proof","secret/partner-tls"])
    lab.k("delete",*retired,"--ignore-not-found")
    assert not lab.k("get",*retired,"--ignore-not-found","-o","name")
    assert [p["tool"] for p in release["plan"]["retired"]] == ["order_seen","stock_seen"]
    lab.sql((OUT/"r10/after-drain.sql").read_text())
    validate_partner(read("active.json")["traces"])
    print("PASS removed partner and retained audit",len(retired)+1,flush=True)


def verify(stage):
    revision = {"before":1,"active":5,"rejoined":7,"retry":9,"after":10}[stage]
    release = load_plan(revision)
    current = check_head(release)
    images = m0.runtime_images(m0.IMAGES | ({"partner"} if revision in (5,7,9) else set()))
    pods = json.loads(lab.k("get","pods","-o","json"))["items"]
    addresses = [p["status"]["podIP"] for p in pods if p["metadata"]["labels"]["app"]=="delegation"]
    order, = (p for p in pods if p["metadata"]["labels"]["app"]=="order")
    control = [order["metadata"]["uid"],[c["restartCount"] for c in order["status"]["containerStatuses"]],
               g.digest(json.loads(lab.k("get","deploy/order","-o","json"))["spec"])]
    if revision != 1:
        before = read("before.json")
        assert control == before["control"] and current["projection"] == before["head"]["projection"]
        assert before["images"] == {k:v for k,v in images.items() if k!="partner"}
    assert len(addresses)==2
    evidence = dict(control=control,images=images,head=current)
    def audit(_, traces, context):
        assert len(set(traces)) == len(traces) == (3 if revision in (5,7,9) else 1)
        m0.check_audit(traces[:1],1)
        if revision in (5,7,9):
            validate_partner(traces[1:])
            evidence["traces"]=traces[1:]
    result = g.client(release["state"],addresses,("verified",),audit,"partner-client.mjs",fault="active" if stage in ("rejoined","retry") else stage)
    evidence.update(result["metrics"])
    if revision != 1:
        assert before["tools"] == [n for n in evidence["tools"] if not n.startswith("partner__")]
    if revision == 10:
        validate_partner(read("retry.json")["traces"])
        validate_partner(read("rejoined.json")["traces"])
        validate_partner(read("active.json")["traces"])
        assert lab.sql("select count(*) from mcp_private.audit_workloads where service='partner'") == "0"
    (OUT/(stage+".json")).write_text(json.dumps(evidence,indent=2))
    print("PASS",stage,control,evidence["blocked"],"denials",flush=True)


def validate_partner(traces):
    import re
    assert len(traces)==2
    for trace,tool,target in zip(traces,("order_seen","stock_seen"),("get_orders","get_stock_items")):
        assert re.fullmatch("[0-9a-f]{32}",trace)
        assert lab.sql(f"""select count(*)=3 and count(distinct call_id)=3 and
            bool_and(phase='result' and outcome='ok' and actor_ref is not null)
            and count(*) filter(where service='generic' and tool='internal/capabilities')=1
            and count(*) filter(where service='generic' and tool='{target}')=1
            and count(*) filter(where service='partner' and tool='{tool}')=1
            from mcp_private.audit_events where trace_id='{trace}'""") == "t"


def report():
    # Read back the actual database after drain. Do not infer a deployment from a plan.
    releases = json.loads(lab.sql("""select json_agg(t order by revision) from (
        select revision, release_id, previous_id, manifest_sha256, plan_sha256, policy_sha256,
            generic_sha256, source_commit, retired_at is not null as retired
        from mcp_private.catalog_releases where environment='m4-isolated') t"""))
    assert [r["revision"] for r in releases]==[1,5,6,7,8,9,10]
    previous = None
    for epoch,row in enumerate(releases,1):
        plan = load_plan(row["revision"])
        record = plan["plan"]["record"]
        assert plan["archive"]["epoch"]==epoch and row["retired"]==(epoch!=len(releases))
        assert row["previous_id"]==previous and row["release_id"]==record["releaseId"]
        assert row["source_commit"]==record["sourceCommit"] and row["manifest_sha256"]==record["manifestSha256"]
        assert row["plan_sha256"]==plan["plan"]["planSha256"] and row["policy_sha256"]==record["policySha256"]
        assert row["generic_sha256"]==record["genericSha256"]==releases[0]["generic_sha256"]
        previous = row["release_id"]
    final = check_head(load_plan(10))
    assert final["epoch"]==len(releases)
    before = read("before.json")
    old = read("withdraw10.json")
    assert old["old"] in (401,403) and old["stale"]==409
    assert not lab.k("get","deployment/partner","service/partner","networkpolicy/partner","secret/partner-proof",
                     "secret/partner-tls","secret/partner-env","--ignore-not-found","-o","name")
    assert lab.sql("select count(*) from mcp_private.audit_workloads where service='partner'")=="0"
    policy = json.loads(lab.k("get","networkpolicy/api","-o","json"))["spec"]
    assert "partner" not in json.dumps(policy)
    observations = []
    seen = set()
    for stage,revision in (("before",1),("active",5),("rejoined",7),("retry",9),("after",10)):
        data = read(stage+".json")
        active = revision in (5,7,9)
        assert data["head"]["revision"]==revision and data["head"]["plan"]==load_plan(revision)["plan"]["planSha256"]
        assert data["control"]==before["control"] and data["active"]==active
        assert data["blocked"]==(10 if active else 2)
        expected = before["images"] | ({"partner":lab.images["partner"].split("@")[1]} if active else {})
        assert data["images"]==expected
        assert data["tools"]==before["tools"]+(["partner__order_seen","partner__stock_seen"] if active else [])
        if active:
            validate_partner(data["traces"])
            seen.update(data["traces"])
        observations.append(dict(revision=revision, tools=len(data["tools"]),denied=data["blocked"]))
    assert len(seen)==6 and read("after.json")["head"]==final
    assert m0.runtime_images()==before["images"]
    summary = dict(environment=g.ENV, head=final, releases=releases, sharedImages=before["images"],
                   partnerImage=read("proofs.json")["partner"]["digest"], orderControl=before["control"],
                   retainedTraces=len(seen), observations=observations, withdrawal=old)
    (OUT/"f4-summary.json").write_text(json.dumps(summary,indent=2)+"\n")
    print("PASS verified head, history, pinned images, control and retained traces",len(seen))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("stage")
    parser.add_argument("namespace")
    args = parser.parse_args()
    m0.attach("verify", args.namespace, "m4")
    m1.OUT = m3.OUT = OUT
    if args.stage == "provision":
        lab.provision(realm, certificates=("db","api","generic","order","partner","gateway","delegation","client"))
    elif args.stage == "db":
        g.db()
        lab.secret("partner-env", lab.read_secret("order-env"))
        lab.secret("partner-proof", {k:secrets.token_hex(32) for k in ("workload","audit-order_seen","audit-stock_seen")})
    else:
        run(args.stage)


if __name__ == "__main__":
    main()
