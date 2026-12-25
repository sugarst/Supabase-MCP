"""Disposable, immutable two-workload acceptance. See the F0-F3 report for prerequisites."""
import argparse
import copy
import hashlib
import json
import os
from pathlib import Path
import secrets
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

OUT = m4.OUT
ENV = "m4-isolated"
SERVICES = ("inventory", "order")


def realm(config):
    m4.realm(config)
    scopes = ["inventory.read", "inventory.export", "inventory.check"]
    for name in scopes:
        config["clientScopes"].append(dict(name=name, protocol="openid-connect",
                                           attributes={"include.in.token.scope": "true"}))
    for client in config["clients"]:
        cid = client["clientId"]
        if cid == "desktop":
            client["optionalClientScopes"].extend(scopes)
        if cid in (m0.AGENT, "mcp-console"):
            client["optionalClientScopes"].append("inventory.check")
            client["defaultClientScopes"].append("inventory.read")
        if cid == "exchange":
            client["optionalClientScopes"].append("inventory.check")
            mapper = copy.deepcopy(client["protocolMappers"][-1])
            assert mapper["config"]["included.client.audience"] == "order-mcp"
            mapper["name"] = mapper["config"]["included.client.audience"] = "inventory-mcp"
            client["protocolMappers"].append(mapper)
    config["clients"].append(dict(clientId="inventory-mcp", protocol="openid-connect", bearerOnly=True))


def install(sql, password):
    m3.install(sql, password)
    sql(Path("samples/InventoryMcp/database/stock-read.sql").read_text(encoding="utf8"))
    assert sql("select count(*) from mcp_private.catalog_heads") == "0"


def db():
    m0.initialize(m1.ROUTES + "\n location /resources/ {proxy_pass http://kc:8080;}\n", install)
    m0.fixtures()
    lab.sql("""insert into public.stock_items(sku,available,user_id,tenant_id,private_note)
        select 'LAB',2,id,'north','hidden' from auth.users where email='alice@example.com'""")
    m0.create_secrets(m4.RESOURCE)
    lab.secret("inventory-env", lab.read_secret("order-env"))
    lab.secret("inventory-proof", {"workload": secrets.token_hex(32), "audit-check_stock": secrets.token_hex(32)})
    print("PASS clean governed database and two independent workloads")


def read(path):
    return json.loads((OUT / path).read_text(encoding="utf-8-sig"))


def load_plan(revision):
    release = read(f"plan-{revision}.json")
    assert release["owner"] == read("owner.json")
    assert release["archive"]["environment"] == ENV
    assert release["plan"]["record"]["revision"] == revision
    return release


def render(release, approved=None):
    import subprocess
    template = OUT / "render.json"
    template.write_text(json.dumps(release["archive"]))
    command = ["node", os.getenv("MCP_RENDERER", "tools/GenericMcp.Catalog/implementation.mjs"), str(template)]
    if approved:
        state = OUT / "approved.json"
        state.write_text(json.dumps(approved))
        command.append(str(state))
    result = json.loads(subprocess.check_output(command))
    assert result["state"] == (approved or release["state"])
    if not approved:
        assert result["renderedSha256"] == release["renderedSha256"]
    return result["objects"]


def head():
    return json.loads(lab.sql("""select row_to_json(t) from (
        select h.environment,h.epoch,r.revision,r.policy_sha256 as active,r.manifest_sha256 as manifest,
               r.generic_sha256 as projection,r.plan_sha256 as plan
        from mcp_private.catalog_heads h join mcp_private.catalog_releases r using(environment,release_id)
        where r.retired_at is null and h.environment='m4-isolated') t""") or "null")


def check_head(release):
    current = head()
    state = release["state"]
    assert all(current[k] == state[k] for k in ("environment","epoch","revision","active","manifest")), current
    assert current["projection"] == release["plan"]["record"]["genericSha256"]
    assert current["plan"] == release["plan"]["planSha256"]
    return current


def activate(release):
    # Only the synthetic database in the attached namespace is reachable through lab.sql.
    assert lab.ns.startswith("mcp-verify-m4-") and release["owner"] == read("owner.json")
    render(release)
    directory = OUT / ("r" + str(release["state"]["revision"]))
    assert directory.resolve() == Path(release["archive"]["directory"]).resolve()
    lab.sql((directory / "prepare.sql").read_text())
    plan = release["plan"]
    body = dict(**plan["record"], planSha256=plan["planSha256"],
                businessApproval="lab-business-" + lab.ns, dataApproval="lab-data-" + lab.ns)
    encoded = json.dumps(body, sort_keys=True, separators=(",", ":"))
    assert "'" not in encoded and "\\" not in encoded
    assert release["sql"] == "begin;\nselect mcp_private.publish_catalog('" + encoded + "'::jsonb);\ncommit;"
    lab.sql("set role mcp_catalog_publisher;\n" + release["sql"])
    print("PASS real catalog activation", check_head(release), flush=True)


def setup():
    release = load_plan(2)
    if not head():
        activate(load_plan(1))
    if head()["revision"] == 1:
        activate(release)
    check_head(release)
    images = read("refs.json")
    lab.images.update(order=images["a"], generic=images["generic"], inventory=images["inventory"])
    proofs = read("proofs.json")
    assert proofs["delegation"]["digest"] == lab.images["delegation"].split("@")[1]
    for name in ("inventory", "order", "generic"):
        assert proofs[name]["digest"] == lab.images[name].split("@")[1]
    objects = render(release)
    items = []
    for obj in objects:
        name, kind = obj["metadata"]["name"], obj["kind"]
        if kind == "CronJob" or name == "delegation-cleanup":
            continue
        obj["metadata"]["namespace"] = lab.ns
        if kind == "ConfigMap":
            data = obj["data"]
            if "route.yaml" in data:
                data["route.yaml"] = (data["route.yaml"].replace("__PUBLIC_JWKS__", '{"keys":[]}')
                                     .replace("https://id.example.invalid/realms/mcp",m0.ISSUER)
                                     .replace("https://mcp.example.invalid/mcp","https://gateway.test/mcp"))
        elif kind == "Deployment":
            assert name in ("delegation","gateway","generic",*SERVICES)
            if name != "order":
                obj["spec"]["strategy"] = {"type": "Recreate"}
            obj["spec"]["replicas"] = 2 if name == "delegation" else 1
            pod = obj["spec"]["template"]["spec"]
            assert not pod["automountServiceAccountToken"] and not pod.get("initContainers")
            pod["terminationGracePeriodSeconds"] = 5
            if os.getenv("LAB_PULL_SECRET"):
                pod["imagePullSecrets"] = [{"name": os.environ["LAB_PULL_SECRET"]}]
            for c in pod["containers"]:
                key = c["name"]
                image = lab.images["router" if key == "gateway" else key]
                assert c["image"].endswith("@" + image.split("@")[1])
                c.update(image=image,imagePullPolicy="IfNotPresent")
                c["securityContext"]["runAsUser"] = 1654
                if key in ("generic","delegation",*SERVICES):
                    c["env"].append(dict(name="DOTNET_PROCESSOR_COUNT",value="2"))
        elif kind == "NetworkPolicy":
            spec = obj["spec"]
            if name == "delegation":
                spec["ingress"][0]["from"] = [{"podSelector":{"matchLabels":{"app":"client"}}}]
            for target, port, allowed in (("api",8443,("generic","delegation",*SERVICES)),
                                          ("db",5432,("generic","delegation"))):
                if name in allowed:
                    spec["egress"].append({"to":[{"podSelector":{"matchLabels":{"app":target}}}],
                                           "ports":[{"port":port}]})
        else:
            assert kind == "Service" and obj["spec"].get("type","ClusterIP") == "ClusterIP"
        items.append(obj)
    assert not lab.k("get","deployment/delegation","--ignore-not-found","-o","name")
    m4.configure(items, immutable=True)
    lab.resource("ConfigMap","catalog-approval",data={"environment":ENV,"delegationSha256":release["state"]["active"]})
    lab.k("apply","--server-side","-f","-",data=json.dumps(dict(apiVersion="v1",kind="List",items=items)))
    for name in ("generic","inventory","order","gateway","delegation"):
        lab.k("rollout","status","deploy/"+name,"--timeout=90s")
    m0.restrict()
    lab.k("patch","networkpolicy/api","--type=json","-p",json.dumps([dict(op="add",path="/spec/ingress/-",
          value={"from":[{"podSelector":{"matchLabels":{"app":"inventory"}}}],"ports":[{"port":8443}]})]))
    print("PASS governed applications ready",flush=True)


def run(stage):
    if stage == "native":
        state,_,_ = observe(4,read("refs.json")["a"])
        assert state == read("platform.json")["after"]
        lab.sql("delete from mcp_identity.bindings")
        m4.verify(immutable=True)
        assert state == observe(4,read("refs.json")["a"])[0]
    elif stage == "isolation":
        isolation()
    elif stage == "audit":
        audit()
    elif stage == "race":
        race()
    elif stage == "platform":
        platform()
    elif stage == "portal":
        portal()
    elif stage == "recover":
        recover()
    elif stage == "deploy":
        setup()
    elif stage == "access":
        access()
    elif stage == "roll":
        rollout()
    else:
        raise ValueError(stage)


def observe(revision, order_image, *, snapshot=None):
    release = load_plan(revision)
    current = check_head(release)
    refs = read("refs.json")
    lab.images.update(generic=refs["generic"],inventory=refs["inventory"],order=order_image)
    objects = json.loads(lab.k("get","deploy,pods,cm,networkpolicy,svc,resourcequota","-o","json"))["items"]
    protected, pods, deployments = {}, [], {}
    state = copy.deepcopy(release["state"])
    for obj in objects:
        meta = obj["metadata"]
        name, kind = meta["name"], obj["kind"]
        key = kind + "/" + name
        if kind == "Pod":
            if meta.get("deletionTimestamp"):
                assert meta["labels"]["app"] == "order"
                continue
            service = meta["labels"]["app"]
            pod = obj["spec"]
            assert not pod.get("initContainers"), name
            for c in pod["containers"]:
                if c["name"] in ("generic","delegation",*SERVICES):
                    assert not c.get("command") and not c.get("args")
                    assert all(m["mountPath"] in ("/catalog","/tls","/identity") and m.get("readOnly")
                               for m in c.get("volumeMounts",[])), name
            if service == "delegation":
                pods.append(obj["status"]["podIP"])
            if service != "order":
                protected[key] = [meta["uid"], sorted((c["name"],c["imageID"],c["restartCount"],c["ready"])
                                                       for c in obj["status"]["containerStatuses"])]
        elif kind == "Deployment":
            deployments[name] = obj
            if name in SERVICES:
                item = state["services"][name]
                spec, _, image = deployment_spec(obj,item)
                assert image == lab.images[name]
                item.update(spec=spec,image=image)
            if name == "order":
                protected[key] = [meta["uid"],spec]
            else:
                protected[key] = [meta["uid"],meta["generation"],obj["spec"]]
        else:
            protected[key] = [meta["uid"],meta["resourceVersion"],obj.get("spec"),obj.get("data")] if kind == "ConfigMap" else [
                meta["uid"],obj.get("spec")]
    assert len(pods)==2 and all(name in deployments for name in (*SERVICES,"generic","delegation"))
    assert all(d["spec"]["replicas"] == (2 if name=="delegation" else 1)
               for name,d in deployments.items() if name in (*SERVICES,"generic","delegation"))
    for app, field in (("delegation","CATALOG_SHA256"),("generic","Catalog__DelegationSha256")):
        container, = [c for c in deployments[app]["spec"]["template"]["spec"]["containers"] if c["name"]==app]
        assert next(e["value"] for e in container["env"] if e["name"]==field) == current["active"]
    images = m0.runtime_images(m0.IMAGES | {"inventory"})
    protected["database"] = current
    protected["images"] = {k:v for k,v in images.items() if k!="order"}
    if snapshot is not None:
        snapshot.update(protected)
    if revision == 4:
        # The platform plan permits replacement only of the two policy readers.
        state["platform"] = digest(platform_view(protected))
    else:
        state["platform"] = digest(protected)
    return state, deployments["order"], pods


def check_business(traces, count):
    assert len(set(traces)) == len(traces) == count*2
    m0.check_audit(traces[:count],count)
    check_stock(traces[count:],count)


def check_stock(traces,count):
    import re
    assert len(set(traces)) == len(traces) == count and all(re.fullmatch("[0-9a-f]{32}",t) for t in traces)
    ids = ",".join("'" + t + "'" for t in traces)
    assert lab.sql(f"""select count(*) from (
        select trace_id from mcp_private.audit_events where trace_id in ({ids})
        group by trace_id having count(*)=3 and count(distinct call_id)=3
        and bool_and(phase='result' and outcome='ok' and actor_ref is not null)
        and count(*) filter(where service='generic' and tool='internal/capabilities')=1
        and count(*) filter(where service='generic' and tool='get_stock_items')=1
        and count(*) filter(where service='inventory' and tool='check_stock')=1) a""") == str(count)


def client(state,pods,steps,control,scenario=""):
    source = (m0.BASE / "governed-client.mjs").read_text(encoding="utf8")
    if scenario:
        source = source.split("async function execute()")[0] + (m0.BASE / scenario).read_text(encoding="utf8")
    quiet = int(lab.sql("""select greatest(0,ceil(62-extract(epoch from
        (clock_timestamp()-max(received_at)))))::integer from mcp_private.audit_events"""))
    assert 0 <= quiet <= 62
    time.sleep(quiet)
    lab.sql("delete from mcp_identity.bindings")
    stock = lab.sql("select id from public.stock_items where sku='LAB'")
    values = dict(password=lab.read_secret("bootstrap")["admin"],orders=m0.orders(),stock=stock,
                  pods=pods,policy=state["active"])
    return m0.run_client(values,{},profile="m2",steps=steps,handle=control,scenario=source)


def access():
    assert not (OUT/"rules.db").exists()
    # Provide headroom for one extra order replica BEFORE measuring the platform.
    lab.k("patch","resourcequota/bounds","--type=merge","-p",'{"spec":{"hard":{"limits.memory":"6100Mi"}}}')
    state,_,pods = observe(2,read("refs.json")["a"])
    print("PASS immutable stack",state["platform"],flush=True)
    result = client(state,pods,("access",),lambda stage,traces,ctx: check_business(traces,2))
    assert state == observe(2,read("refs.json")["a"])[0]
    result["baseline"] = state
    (OUT/"access.json").write_text(json.dumps(result,indent=2))
    print("PASS desktop and PAT",result["metrics"])


def rollout():
    refs, proofs = read("refs.json"), read("proofs.json")
    initial = read("access.json")["baseline"]
    assert initial == observe(2,refs["a"])[0]
    ledger = Ledger(OUT/"rules.db")
    pending = ledger.pending()
    if pending:
        assert pending["kind"] == "rollback" and pending["after"] == initial
    elif not ledger.head():
        ledger.migrate(initial, "verified-r2-" + lab.ns)
    else:
        assert ledger.head()["after"] == initial
    windows = []
    version = "a"

    def control(stage,traces,context):
        nonlocal version
        check_business(traces,{"promote":2,"rollback":5,"verified":8}[stage])
        state, _, _ = observe(2,refs[version])
        outstanding = ledger.pending()
        if outstanding:
            assert ledger.reconcile(digest(outstanding),state,digest(traces)) == "active"
        if stage == "verified":
            return
        if stage == "promote":
            context["start"] = ledger.head()["seq"]
        key = "b" if stage == "promote" else "a"
        plan = ledger.propose(state,"order",refs[key],proofs[key]["commit"],key,digest(proofs[key]),
                              rollback=context["start"] if key=="a" else None)
        # Scope the lab approval to the frozen artifacts and exact plan, with a fresh head read.
        current,target,_ = observe(2,refs[version])
        approved = ledger.begin(plan,current,digest(plan),"isolated-order-" + key)
        patch = image_patch(approved,target)
        check_head(load_plan(2))
        before = time.time_ns()//1000000
        lab.k("patch","deployment/order","--type=json","-p",json.dumps(patch))
        lab.k("rollout","status","deployment/order","--timeout=90s")
        after = time.time_ns()//1000000
        windows.append(dict(stage=stage,seq=plan["seq"],start=before,end=after,plan=digest(plan)))
        version = key
        assert observe(2,refs[key])[0] == approved["after"]
        print("PASS single workload update",windows[-1],flush=True)

    state,_,pods = observe(2,refs["a"])
    result = client(state,pods,("promote","rollback","verified"),control,"governed-roll.mjs")
    assert ledger.head()["after"] == initial and ledger.head()["kind"] == "rollback"
    assert len(windows)==2
    for w in windows:
        sample, = [s for s in result["metrics"]["samples"] if s["phase"] == "during-"+w["stage"]]
        assert w["start"] <= sample["start"] <= sample["start"]+sample["elapsed"] <= w["end"]
    result.update(windows=windows,baseline=state,namespace=lab.ns)
    (OUT/"roll.json").write_text(json.dumps(result,indent=2))
    print("PASS governed rollout",result["metrics"])


def recover():
    # An interrupted operation must never be treated as accepted by the rollout test.
    ledger = Ledger(OUT/"rules.db")
    refs, proofs = read("refs.json"), read("proofs.json")
    initial = read("access.json")["baseline"]
    plan = ledger.pending()
    assert plan and plan["kind"] in ("release","rollback")
    image = plan["after"]["services"]["order"]["image"]
    state,target,pods = observe(2,image)
    assert state == plan["after"]
    receipt = client(state,pods,("access",),lambda stage,traces,ctx: check_business(traces,2))
    current,target,_ = observe(2,image)
    assert ledger.reconcile(digest(plan),current,digest(receipt)) == "active"
    print("PASS interrupted rollout reconciled by independent probes",plan["seq"],flush=True)
    if plan["kind"] == "release":
        back = ledger.propose(current,"order",refs["a"],proofs["a"]["commit"],"a",digest(proofs["a"]),
                              rollback=plan["seq"]-1)
        assert back["after"] == initial
        approved = ledger.begin(back,current,digest(back),"lab-recovery")
        check_head(load_plan(2))
        lab.k("patch","deployment/order","--type=json","-p",json.dumps(image_patch(approved,target)))
        lab.k("rollout","status","deployment/order","--timeout=90s")
        assert observe(2,refs["a"])[0] == initial
        print("PASS recovery A running, pending fresh probes")


def platform_view(snapshot):
    # The order Deployment UID and spec, inventory Pods and runtime images stay pinned.
    # Check both business Pod sets separately across platform activation.
    # New Pod IDs and the new policy ConfigMap UID cannot be known at approval time.
    result = copy.deepcopy(snapshot)
    for key in list(result):
        if key.startswith(("Pod/generic-","Pod/delegation-")):
            del result[key]
        elif key.startswith("ConfigMap/catalog-delegation-"):
            result[key] = result[key][3]
        elif key == "ConfigMap/catalog-approval":
            result[key][1] = None
    return result


def platform_plan(ledger):
    old, new = load_plan(2), load_plan(4)
    refs = read("refs.json")
    protected = {}
    state,_,_ = observe(2,refs["a"],snapshot=protected)
    assert state == read("roll.json")["baseline"] == ledger.head()["after"]
    # The r4 archive deliberately contains the predecessor image. The ledger must override it.
    approved = copy.deepcopy(new["state"])
    assert approved["services"]["order"]["image"].split("@")[1] != refs["a"].split("@")[1]
    for name in SERVICES:
        approved["services"][name]["image"] = state["services"][name]["image"]
    old_target = copy.deepcopy(old["state"])
    for name in SERVICES:
        old_target["services"][name]["image"] = state["services"][name]["image"]
    original = render(old,old_target)
    effective = render(new,approved)

    def policy_config(objects):
        cm, = [o for o in objects if o["kind"]=="ConfigMap" and "delegation.json" in o["data"]]
        return cm

    prior = policy_config(original)
    cm = policy_config(effective)
    before = prior["metadata"]["name"]
    after = cm["metadata"]["name"]
    policy = cm["data"]["delegation.json"]
    assert hashlib.sha256(policy.encode()).hexdigest() == approved["active"]
    assert json.loads(policy) == dict(json.loads(prior["data"]["delegation.json"]),revision=4)
    mapping = {before:after,state["active"]:approved["active"]}

    def replace(value):
        if isinstance(value,list):
            return [replace(v) for v in value]
        if isinstance(value,dict):
            return {k:replace(v) for k,v in value.items()}
        return mapping.get(value,value)

    original[original.index(prior)] = cm
    assert replace(original) == effective, "unexpected changes beyond the reviewed revision"
    readers = ("generic","delegation")
    patches = {}
    for name in readers:
        obj = json.loads(lab.k("get","deploy/"+name,"-o","json"))
        entry = protected["Deployment/"+name]
        assert obj["spec"] == entry[2] and obj["metadata"]["uid"] == entry[0]
        spec = replace(entry[2])
        assert spec != entry[2]
        entry[1] += 1
        entry[2] = spec
        patches[name] = [dict(op="test",path="/metadata/"+field,value=obj["metadata"][field])
                         for field in ("uid","resourceVersion")]
        patches[name].append(dict(op="replace",path="/spec/template",value=spec["template"]))
    protected["ConfigMap/"+after] = [None,None,None,cm["data"]]
    protected["ConfigMap/catalog-approval"][3]["delegationSha256"] = approved["active"]
    protected["database"] = dict(environment=ENV,epoch=approved["epoch"],revision=4,manifest=approved["manifest"],
                                 active=approved["active"],projection=new["plan"]["record"]["genericSha256"],
                                 plan=new["plan"]["planSha256"])
    candidate = copy.deepcopy(new["state"])
    candidate["platform"] = digest(platform_view(protected))
    for name in SERVICES:
        assert old["state"]["services"][name]["spec"] == candidate["services"][name]["spec"]
        candidate["services"][name]["spec"] = state["services"][name]["spec"]
    plan = ledger.platform(state,candidate,digest([new["plan"]["planSha256"],effective]))
    assert all(plan["after"]["services"][name] == state["services"][name] for name in SERVICES)
    return plan,cm,patches


def business_pods():
    result = {}
    for app in SERVICES:
        items = json.loads(lab.k("get","pods","-l","app="+app,"-o","json"))["items"]
        pod, = [p for p in items if not p["metadata"].get("deletionTimestamp")]
        result[app] = [pod["metadata"]["uid"],sorted((c["name"],c["restartCount"],c["imageID"])
                                                  for c in pod["status"]["containerStatuses"])]
    return result


def platform():
    ledger = Ledger(OUT/"rules.db")
    refs = read("refs.json")
    initial,_,pods = observe(2,refs["a"])
    identities = business_pods()
    plan,_,_ = platform_plan(ledger)
    key = digest(plan)
    print("PASS verified r4 plan, stale archive image overridden",key,flush=True)

    def control(stage,traces,context):
        check_business(traces,1)
        if stage == "verified":
            live,_,_ = observe(4,refs["a"])
            assert identities == business_pods()
            assert ledger.reconcile(key,live,digest(traces)) == "active"
            return
        reviewed,cm,patches = platform_plan(ledger)
        assert digest(reviewed)==key
        live,_,_ = observe(2,refs["a"])
        approved = ledger.begin(reviewed,live,key,"lab-platform-"+lab.ns)
        activate(load_plan(4))
        cm["metadata"]["namespace"] = lab.ns
        lab.k("create","-f","-",data=json.dumps(cm))
        lab.k("patch","cm/catalog-approval","--type=json","-p",json.dumps([
            dict(op="test",path="/data/delegationSha256",value=initial["active"]),
            dict(op="replace",path="/data/delegationSha256",value=approved["after"]["active"])]))
        for name, patch in patches.items():
            lab.k("patch","deployment/"+name,"--type=json","-p",json.dumps(patch))
        for name in patches:
            lab.k("rollout","status","deployment/"+name,"--timeout=90s")
        observed,_,addresses = observe(4,refs["a"])
        assert observed == approved["after"], "post-platform drift"
        return dict(active=observed["active"],pods=addresses)

    result = client(initial,pods,("platform","verified"),control,"governed-platform.mjs")
    assert ledger.head()["after"] == plan["after"]
    result.update(namespace=lab.ns,plan=key,after=plan["after"],businessPods=identities)
    (OUT/"platform.json").write_text(json.dumps(result,indent=2))
    print("PASS platform release and grant invalidation",result["metrics"])


def portal():
    state,_,_ = observe(4,read("refs.json")["a"])
    assert state == read("platform.json")["after"]
    lab.sql("delete from mcp_identity.portal_sessions;delete from mcp_identity.bindings")
    m3.browser(stock=lab.sql("select id from public.stock_items where sku='LAB'"))
    assert state == observe(4,read("refs.json")["a"])[0]


def race():
    # Final test: never undo a real revocation to reset the lab.
    state,target,pods = observe(4,read("refs.json")["a"])
    ledger = Ledger(OUT/"rules.db")
    previous = ledger.head()
    assert previous["after"] == state == read("platform.json")["after"] and not ledger.pending()
    proof = read("proofs.json")["b"]
    plan = ledger.propose(state,"order",read("refs.json")["b"],proof["commit"],"b",digest(proof))
    before = head()
    assert before["epoch"] == 3
    expected = dict(before,epoch=4)

    def control(stage,traces,context):
        if stage == "block":
            check_business(traces,1)
            context["orders"] = lab.sql("select count(*) from mcp_private.audit_events where service='order'")
            next_epoch = lab.sql("""set role mcp_catalog_operator;
                select mcp_private.set_catalog_block('m4-isolated','service','order',true,'lab-revoke',3)""")
            assert next_epoch == "4"
            observed = head()
            assert observed == expected
            try:
                ledger.begin(plan,dict(state,epoch=observed["epoch"]),digest(plan),"lab-stale")
            except ValueError as error:
                assert str(error) == "platform or business drift"
            else:
                raise AssertionError("stale plan accepted")
            print("PASS epoch fence",digest(plan),flush=True)
        else:
            assert lab.sql("select count(*) from mcp_private.audit_events where service='order'") == context["orders"]
            check_stock(traces,1)

    result = client(state,pods,("block","checked"),control,"governed-race.mjs")
    assert head() == expected and ledger.head() == previous and not ledger.pending()
    live = json.loads(lab.k("get","deploy/order","-o","json"))
    assert live["spec"] == target["spec"]
    assert all(live["metadata"][k] == target["metadata"][k] for k in ("uid","generation"))
    result.update(namespace=lab.ns,before=before,after=expected,rejected=digest(plan))
    (OUT/"race.json").write_text(json.dumps(result,indent=2))
    print("PASS stale plan rejected after real service revocation",result["metrics"])


def audit():
    import re
    state,_,pods = observe(4,read("refs.json")["a"])
    assert state == read("platform.json")["after"]
    injected = False
    evidence = {}

    def restore():
        nonlocal injected
        if injected:
            lab.sql("""begin; drop trigger acceptance_gap on mcp_private.audit_events;
                       drop function mcp_private.acceptance_gap(); commit;""")
            injected = False

    def control(stage,traces,context):
        nonlocal injected
        if stage == "inject":
            check_business(traces,1)
            context["marker"] = "lab-gap-"+secrets.token_hex(6)
            lab.sql(f"""begin;
              create function mcp_private.acceptance_gap() returns trigger language plpgsql as $gap$
                begin
                  raise log 'lab-gap trace=% call=%',new.trace_id,new.call_id;
                  raise exception 'synthetic audit outage {context["marker"]}';
                end; $gap$;
              create trigger acceptance_gap before insert on mcp_private.audit_events
              for each row when (new.service='order') execute function mcp_private.acceptance_gap();
              commit;""")
            injected = True
        elif stage == "reconcile":
            restore()
            gap,stock = traces
            check_stock([stock],1)
            assert re.fullmatch("[0-9a-f]{32}",gap)
            calls = re.findall(r"lab-gap trace="+gap+r" call=([a-f0-9-]+)",lab.k("logs","deploy/db","--since=90s"))
            assert len(calls)==1, f"audit attempts {len(calls)}"
            # The workload's default Warning level suppresses successful read logs.
            # Correlate a unique server failure with the rejected insert and the client's trace.
            entries = lab.k("logs","deploy/generic","-c","generic","--since=90s")
            assert context["marker"] in entries and "WorkloadAuditIngress" in entries
            evidence.update(trace=gap,call=calls[0],marker=context["marker"],attempts=1)
        else:
            check_business(traces,1)
            gap = evidence["trace"]
            assert lab.sql(f"""select count(*)=2 and count(distinct call_id)=2 and
                bool_and(service='generic' and outcome='ok') and
                array_agg(tool order by tool)::text='{{get_orders,internal/capabilities}}'
                from mcp_private.audit_events where trace_id='{gap}'""") == "t"

    try:
        result = client(state,pods,("inject","reconcile","restored"),control,"governed-audit.mjs")
    finally:
        restore()
    assert state == observe(4,read("refs.json")["a"])[0]
    result.update(namespace=lab.ns,exception=evidence)
    (OUT/"audit-gap.json").write_text(json.dumps(result,indent=2))
    print("PASS one missing durable order event matched to ingress and database receipts",evidence)


def isolation():
    # Temporary business-only admission control experiment. No changes to the release ledger.
    state,target,_ = observe(4,read("refs.json")["a"])
    assert state == read("platform.json")["after"] == Ledger(OUT/"rules.db").head()["after"]
    spec = target["spec"]["template"]["spec"]
    i, = [i for i,c in enumerate(spec["containers"]) if c["name"]=="order"]
    j, = [j for j,e in enumerate(spec["containers"][i]["env"]) if e["name"]=="RateLimit__MaxConcurrent"]
    path = f"/spec/template/spec/containers/{i}/env/{j}"

    def limit(current,old,new):
        patch = [dict(op="test",path="/metadata/"+key,value=current["metadata"][key])
                 for key in ("uid","resourceVersion")]
        patch += [dict(op="test",path=path+"/name",value="RateLimit__MaxConcurrent"),
                  dict(op="test",path=path+"/value",value=old),dict(op="replace",path=path+"/value",value=new)]
        lab.k("patch","deployment/order","--type=json","-p",json.dumps(patch))

    def ready():
        lab.k("rollout","status","deployment/order","--timeout=90s")
        return observe(4,read("refs.json")["a"])

    assert not Ledger(OUT/"rules.db").pending()
    limit(target,"16","2")
    try:
        modified,live,pods = ready()
        expected = copy.deepcopy(target["spec"])
        expected["template"]["spec"]["containers"][i]["env"][j]["value"]="2"
        assert live["spec"] == expected
        result = measure(modified,live,pods)
    finally:
        current = json.loads(lab.k("get","deploy/order","-o","json"))
        assert current["metadata"]["uid"] == target["metadata"]["uid"]
        limit(current,"2","16")
        assert ready()[0] == state
        print("PASS original order configuration restored",flush=True)
    (OUT/"isolation.json").write_text(json.dumps(result,indent=2))
    m = result["metrics"]
    print("Measured",m,flush=True)
    assert m["readP95"] <= 500 and m["inventoryP95"] <= 2000
    print("PASS bounded order fault under temporary limit")


def measure(state,target,pods):
    from concurrent.futures import ThreadPoolExecutor
    container, = [c for c in target["spec"]["template"]["spec"]["containers"] if c["name"]=="order"]
    limits = container["resources"]["limits"]
    assert limits["cpu"] and limits["memory"]
    lock = """select exists(select 1 from pg_locks where relation='public.orders'::regclass
              and mode='AccessExclusiveLock' and granted)"""
    summary = []

    def control(stage,traces,context):
        if stage == "lock":
            check_business(traces,1)
            assert lab.sql(lock) == "f"
            context["start"] = lab.sql("select clock_timestamp()")
            # A bounded stall on the synthetic order relation only. Automatic transaction cleanup
            # also releases the lock if the client disconnects or the controller is interrupted.
            context["worker"] = pool.submit(lab.sql,"""begin; set local lock_timeout='2s';
                set local statement_timeout='26s'; lock table public.orders in access exclusive mode;
                select pg_sleep(22); rollback;""")
            for _ in range(10):
                if lab.sql(lock) == "t":
                    return
                time.sleep(0.15)
            raise AssertionError("order stall not acquired")
        elif stage == "unlock":
            assert lab.sql(lock) == "t", "controls exceeded the bounded fault window"
            check_stock(traces,10)
            context["worker"].result(timeout=28)
            assert lab.sql(lock) == "f"
            start = context["start"]
            import datetime
            since = datetime.datetime.fromisoformat(start).isoformat()
            rows = json.loads(lab.sql(f"""select json_agg(x) from (
                select service,tool,outcome,count(*) as n,count(distinct trace_id) as traces
                from mcp_private.audit_events where received_at>='{since}' and
                (service='order' or tool='get_orders') group by service,tool,outcome) x""") or "[]")
            summary.append(dict(limits=limits,events=rows))
            print("Fault window",summary,flush=True)
            for tool in ("get_orders","check_order"):
                events = [row for row in rows if row["tool"]==tool]
                assert sum(row["n"] for row in events)==(8 if tool=="check_order" else 2)
                assert all(row["n"]==row["traces"] and row["outcome"] in ("failed","cancelled","rate_limited")
                           for row in events)
                if tool == "check_order":
                    assert sum(row["n"] for row in events if row["outcome"]=="rate_limited")==6
        else:
            check_business(traces,1)

    with ThreadPoolExecutor(max_workers=1) as pool:
        result = client(state,pods,("lock","unlock","lock","unlock","restored"),control,"governed-isolation.mjs")
    assert state == observe(4,read("refs.json")["a"])[0]
    result.update(namespace=lab.ns,summary=summary)
    return result


def main():
    if not __debug__:
        raise SystemExit("Assertions required")
    parser = argparse.ArgumentParser()
    parser.add_argument("stage")
    parser.add_argument("namespace")
    args = parser.parse_args()
    m0.attach("verify", args.namespace, "m4")
    m1.OUT = m3.OUT = OUT
    if args.stage not in ("provision","db"):
        load_plan(2)
        load_plan(4)
    if args.stage == "provision":
        lab.provision(realm, certificates=("db","api","generic","order","inventory","gateway","delegation","client"))
    elif args.stage == "db":
        db()
    else:
        run(args.stage)


if __name__ == "__main__":
    main()
