"""M0 integration test. Only fresh, UID-pinned disposable namespaces on an existing k3s cluster."""
import argparse
from datetime import datetime, timezone
import copy
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import subprocess
import time
import uuid

import yaml
from cryptography import x509
from cryptography.hazmat.primitives import hashes

import lab

OUT = Path("artifacts/m0")
OWNER = OUT / "owner.json"
BASE = Path("tests/k3s")
ISSUER = "https://api/realms/mcp"
AGENT = "mcp-pat-agent"
IMAGES = {"db", "auth", "kc", "adapter", "edge", "postgrest", "router", "generic", "order", "delegation"}


def attach(action, name, profile="m0"):
    if profile not in ("m0", "m1", "m2", "m3", "m4"):
        raise ValueError("Unsupported lab profile")
    prefix = "mcp-verify-" + profile + "-"
    directory = Path("artifacts") / profile
    if not Path(os.environ.get("KUBECONFIG", "")).is_file():
        raise SystemExit("Set KUBECONFIG to one explicit file")
    lab.state = directory / 'owner.json'
    if action != "destroy":
        images = json.loads((directory / "images.json").read_text(encoding="utf-8-sig"))
        if set(images) != IMAGES or not all(re.fullmatch(r"[^\s@]+@sha256:[0-9a-f]{64}", v) for v in images.values()):
            raise SystemExit("Require ten approved digest-pinned images")
        lab.images = images
    if action == "prepare":
        if lab.state.exists():
            raise SystemExit("Refusing to overwrite another verification run")
        lab.ns = prefix + secrets.token_hex(4)
        lab.start()
        return
    owner = json.loads(lab.state.read_text())
    lab.ns = owner["name"]
    if not re.fullmatch(prefix + "[0-9a-f]{8}", lab.ns) or name != lab.ns:
        raise SystemExit("Specify the current lab name explicitly")
    if lab.k("get", "ns", lab.ns, "-o", "jsonpath={.metadata.uid}") != owner["uid"]:
        raise SystemExit("Lab namespace UID mismatch")


def offline_realm(realm):
    # No change to desktop permissions or to a real realm. The agent uses code + S256 only.
    agent_secret = secrets.token_hex(32)
    lab.secret("m0-agent", {"client_secret": agent_secret})
    realm.update(revokeRefreshToken=True, refreshTokenMaxReuse=0, offlineSessionMaxLifespanEnabled=True,
                 offlineSessionMaxLifespan=1800, offlineSessionIdleTimeout=900)
    realm["clientScopes"].append(dict(name="offline_access", protocol="openid-connect",
                                     attributes={"include.in.token.scope": "true"}))
    realm["scopeMappings"] = [dict(clientScope="offline_access", roles=["offline_access"])]
    desktop, exchange = realm["clients"][:2]
    exchange["attributes"]["access.token.lifespan"] = "30"
    agent = copy.deepcopy(desktop)
    agent.update(clientId=AGENT, publicClient=False, secret=agent_secret, clientAuthenticatorType="client-secret",
                 redirectUris=["https://console.test/agent/callback"], optionalClientScopes=["order.check", "offline_access"])
    agent["attributes"]["access.token.lifespan"] = "75"
    realm["clients"].append(agent)
    for user in realm["users"]:
        user["realmRoles"] = ["offline_access"]
    controller(realm)


def controller(realm):
    # A lab-only service account controls the single synthetic user's enabled flag.
    # It has no MCP audiences and never goes to the test client or through the MCP gateway.
    control = secrets.token_hex(32)
    lab.secret("m0-controller", {"client_secret": control})
    realm["clients"].append(dict(clientId="m0-controller", secret=control, protocol="openid-connect",
        serviceAccountsEnabled=True, standardFlowEnabled=False, directAccessGrantsEnabled=False,
        publicClient=False, fullScopeAllowed=True, defaultClientScopes=[], optionalClientScopes=[],
        protocolMappers=[dict(name="realm-management roles", protocol="openid-connect",
            protocolMapper="oidc-usermodel-client-role-mapper", config={
                "usermodel.clientRoleMapping.clientId": "realm-management",
                "claim.name": "resource_access.realm-management.roles", "multivalued": "true",
                "jsonType.label": "String", "access.token.claim": "true"})]))
    realm["users"].append(dict(username="service-account-m0-controller", enabled=True,
        serviceAccountClientId="m0-controller", clientRoles={"realm-management": ["manage-users"]}))


def employee_enabled(enabled):
    # Use the same private kc hop as the API sidecar. The public route never exposes /admin.
    control = lab.read_secret("m0-controller")["client_secret"]
    source = """
        const base='http://kc:8080/';
        const post=await fetch(base+'realms/mcp/protocol/openid-connect/token',{
            method:'POST',redirect:'error',body:new URLSearchParams({grant_type:'client_credentials',
                client_id:'m0-controller',client_secret:input.control})});
        if(!post.ok)throw Error('token');
        const headers={authorization:'Bearer '+(await post.json()).access_token,'content-type':'application/json'};
        const api=base+'admin/realms/mcp/users';
        const list=await fetch(api+'?username=employee-a&exact=true',{headers,redirect:'error'});
        if(!list.ok) throw Error('lookup');
        const users=await list.json();
        if(users.length!==1 || users[0].username!=='employee-a' || !/^[0-9a-f-]{36}$/.test(users[0].id))
            throw Error('identity');
        const r=await fetch(api+'/'+users[0].id,{method:'PUT',headers,redirect:'error',
            body:JSON.stringify({enabled:input.enabled})});
        console.log(r.status);
    """
    assert lab.k("exec", "-i", "deploy/api", "-c", "relay", "--", "node", "--input-type=module", "-",
                 data="const input=" + json.dumps(dict(enabled=enabled, control=control)) + ";\n" + source) == "204"


def wait_api():
    for _ in range(75):
        status = lab.node("""
        try {
          for (const path of ['/realms/mcp/.well-known/openid-configuration','/auth/v1/health']) {
            if (!(await fetch('https://api'+path,{signal:AbortSignal.timeout(3000)})).ok) throw Error();
          }
          console.log('ok')
        } catch { console.log('wait') }
        """)
        if status == "ok":
            return
        time.sleep(2)
    raise RuntimeError("Keycloak and Auth not ready")


def initialize(extra_routes="", migrate=lab.migrate_readonly):
    for app in ("db", "client", "kc"):
        lab.k("rollout", "status", "deploy/" + app, "--timeout=90s")
    lab.k("exec", "deploy/db", "--", "sh", "-ec",
          "for i in $(seq 1 45); do pg_isready -U postgres -d postgres -q && exit 0; sleep 1; done; exit 1")
    lab.database(migrate)
    lab.foundation({"GOTRUE_JWT_EXP": "80", "GOTRUE_SECURITY_REFRESH_TOKEN_ROTATION_ENABLED": "true"}, extra_routes)
    lab.k("rollout", "status", "deploy/api", "--timeout=90s")
    wait_api()
    print("PASS synthetic Keycloak and GoTrue ready")


def create_secrets(resource="https://gateway.test/mcp"):
    s = lab.read_secret("bootstrap")
    anon = "sb_publishable_" + secrets.token_hex(24)
    lab.secret("generic-env", dict(Supabase__AnonKey=anon, Auth__Supabase__Issuer="https://api/auth/v1",
        Supabase__Url="https://api", Database__ReadOnlyConnectionString=lab.conn("mcp_readonly", s["read"]),
        Audit__ConnectionString=lab.conn("mcp_audit_login", s["auditdb"]), Audit__CorrelationKey=s["correlation"]))
    lab.secret("rest-env", dict(PGRST_DB_URI="postgres://mcp_gateway:" + s["gateway"] +
        "@db:5432/postgres?sslmode=require", PGRST_JWT_SECRET=s["hs"]))
    lab.secret("adapter-env", dict(SEAL_KEY=s["seal"], EXCHANGE_SECRET=s["exchange"], ANON_KEY=anon,
        IDENTITY_DB=lab.conn("lab_identity", s["runtime"]), ISSUER=ISSUER, RESOURCE=resource,
        EXCHANGE_CLIENT="exchange", AUTH_URL="https://api/auth/v1"))
    lab.secret("order-env", dict(Delegation__Issuer=ISSUER, Delegation__JwksUrl=ISSUER+"/protocol/openid-connect/certs",
                                 Delegation__ExchangeClient="exchange"))
    lab.secret("order-proof", {"workload": s["workload"], "audit-check_order": s["audit"]})
    lab.secret("router-env", {"AIGW_MCP_SESSION_ENCRYPTION_SEED": secrets.token_hex(32),
                              "AIGW_FILE_ID_ENCRYPTION_SEED": secrets.token_hex(32)})
    cert = x509.load_pem_x509_certificate(lab.read_secret("delegation-tls")["tls.crt"].encode())
    lab.resource("ConfigMap", "catalog-verification", data={"delegationCertificateSha256":
                 cert.fingerprint(hashes.SHA256()).hex()})


def render(root, images, jwks, replacements=None):
    # Pin the four-workload platform release. M0 never activates a catalog head.
    raw = (root / "manifest.json").read_bytes()
    if hashlib.sha256(raw).hexdigest() != "091a3707ade6f1c421b12af458d2fccdeeb9229370162788eac0e239b59f5c2f":
        raise ValueError("Expected the archived M0 reference release")
    manifest = json.loads(raw)
    assert manifest["releaseId"] == "phase2-readonly-v1-r1"
    for filename, digest in manifest["sha256"].items():
        assert Path(filename).name == filename
        assert hashlib.sha256((root / filename).read_bytes()).hexdigest() == digest
    docs = list(yaml.safe_load_all(subprocess.check_output(["kubectl", "kustomize", str(root)])))
    policy = json.loads((root / "delegation.json").read_bytes())
    assert policy.pop("revision") == 1 and policy.pop("metadata") == {}
    expected = json.loads(Path("catalog/releases/phase2-readonly-v1/delegation.json").read_bytes())
    expected["rules"][0]["workloadKeyRef"] = "ORDER_WORKLOAD_KEY"
    assert policy == expected
    encoded = json.dumps(policy, indent=2) + "\n"
    digest = hashlib.sha256(encoded.encode()).hexdigest()
    assert digest == "f15a9ccf6241abe72b4481f5899749bfd7091a74191c7d7a692d0fb8e78bdba6"
    assert json.loads(jwks)["keys"]
    items = []
    for obj in docs:
        name, kind = obj["metadata"]["name"], obj["kind"]
        if kind == "CronJob" or name == "delegation-cleanup":
            continue
        if kind == "ConfigMap":
            data = obj["data"]
            if "route.yaml" in data:
                data["route.yaml"] = (data["route.yaml"].replace("__PUBLIC_JWKS__", jwks)
                    .replace("https://id.example.invalid/realms/mcp", ISSUER)
                    .replace("https://mcp.example.invalid/mcp", "https://gateway.test/mcp"))
            if "delegation.json" in data:
                data["delegation.json"] = encoded
            if "PERMITS_PER_MINUTE" in data:
                assert data["RENEW_SESSIONS"] == "true" and data["ENABLE_MRTR"] == "false"
        elif kind == "Deployment":
            assert name in {"delegation", "gateway", "order", "generic"}
            obj["spec"]["strategy"] = {"type": "Recreate"}
            obj["spec"]["replicas"] = 2 if name == "delegation" else 1
            pod = obj["spec"]["template"]["spec"]
            assert pod["automountServiceAccountToken"] is False and "initContainers" not in pod
            pod["terminationGracePeriodSeconds"] = 5
            if os.getenv("LAB_PULL_SECRET"):
                pod["imagePullSecrets"] = [{"name": os.environ["LAB_PULL_SECRET"]}]
            for c in pod["containers"]:
                key = c["name"]
                image = images["router" if key == "gateway" else key]
                assert c["image"].endswith("@" + image.split("@")[1])
                if replacements and key in ("generic", "order", "delegation"):
                    assert key in ("generic", "order", "delegation") and image != replacements[key]
                    image = replacements[key]
                c.update(image=image, imagePullPolicy="IfNotPresent")
                c["securityContext"]["runAsUser"] = 1654
                if key in ("delegation", "generic", "order"):
                    fields = {e["name"]: e for e in c["env"] if e["name"] not in (
                        "CATALOG_ENVIRONMENT", "CATALOG_GENERIC_SHA256", "Catalog__Environment",
                        "Catalog__DelegationSha256")}
                    if key == "delegation":
                        fields["CATALOG_SHA256"]["value"] = digest
                        # Test stand-in for the internal validator. Never expose this port outside the lab.
                        fields["WEB_CLIENT"] = dict(name="WEB_CLIENT", value=AGENT)
                    c["env"] = [*fields.values(), dict(name="DOTNET_PROCESSOR_COUNT", value="2")]
        elif kind == "Service":
            assert obj["spec"].get("type", "ClusterIP") == "ClusterIP" and "externalIPs" not in obj["spec"]
        elif kind == "NetworkPolicy":
            spec = obj["spec"]
            if name == "delegation":
                spec["ingress"][0]["from"] = [{"podSelector": {"matchLabels": {"app": "client"}}}]
            for target, port, allowed in (("api", 8443, ("order", "delegation", "generic")),
                                          ("db", 5432, ("generic", "delegation"))):
                if name in allowed:
                    spec["egress"].append({"to": [{"podSelector": {"matchLabels": {"app": target}}}],
                                           "ports": [{"port": port}]})
        else:
            raise ValueError(kind)
        items.append(obj)
    assert {o["metadata"]["name"] for o in items if o["kind"] == "Deployment"} == {
        "generic", "order", "gateway", "delegation"}
    return digest, items


def deploy(customize=None, template_images=None, resource="https://gateway.test/mcp"):
    wait_api()
    jwks = lab.node("console.log(JSON.stringify(await (await fetch('https://api/realms/mcp/protocol/openid-connect/certs')).json()))")
    digest, items = render(Path(os.environ["M0_RELEASE"]), template_images or lab.images, jwks,
                           lab.images if template_images else None)
    lab.sql("insert into mcp_private.audit_workloads(service,tool) values ('order','check_order') on conflict do nothing")
    create_secrets(resource)
    if customize:
        customize(items)
    lab.resource("ConfigMap", "catalog-approval", data={"delegationSha256": digest})
    for item in items:
        item["metadata"]["namespace"] = lab.ns
    lab.k("apply", "--server-side", "-f", "-", data=json.dumps(dict(apiVersion="v1", kind="List", items=items)))
    for app in ("generic", "order", "delegation", "gateway"):
        lab.k("rollout", "status", "deploy/" + app, "--timeout=90s")
    print("PASS isolated enforce deployment", digest[:12])


def fixtures():
    # Only synthetic users exist in this private GoTrue database.
    s = lab.read_secret("bootstrap")
    for email in ("alice@example.com", "bob@example.com"):
        lab.node("""
            const r=await fetch('https://api/auth/v1/signup',{method:'POST',redirect:'error',
                headers:{'content-type':'application/json'},body:JSON.stringify(input)});
            if (!r.ok) throw Error('fixture-signup-'+r.status);
        """, dict(email=email, password=s["admin"]))
    assert lab.sql("select count(*) from auth.users") == "2"
    lab.sql("""
        begin;
        create function auth.m0_claims(event jsonb) returns jsonb language sql stable
        set search_path=pg_catalog as $$
            select jsonb_set(event,'{claims,tenant_id}',event#>'{claims,app_metadata,tenant_id}')
        $$;
        revoke all on function auth.m0_claims(jsonb) from public;
        grant execute on function auth.m0_claims(jsonb) to auth_admin;
        update auth.users set raw_app_meta_data = raw_app_meta_data || '{"tenant_id":"north"}'::jsonb
            where email in ('alice@example.com','bob@example.com');
        insert into public.orders(user_id,tenant_id,status,amount)
            select id,'north','paid',case when email='alice@example.com' then 10 else 20 end from auth.users;
        insert into public.orders(user_id,tenant_id,status,amount)
            select id,tenant,'hidden',999 from auth.users cross join (values ('south'),(null)) v(tenant)
            where email='alice@example.com';
        commit;
    """)
    lab.k("set", "env", "deploy/api", "-c", "auth", "GOTRUE_HOOK_CUSTOM_ACCESS_TOKEN_ENABLED=true",
          "GOTRUE_HOOK_CUSTOM_ACCESS_TOKEN_URI=pg-functions://postgres/auth/m0_claims")
    lab.k("rollout", "status", "deploy/api", "--timeout=90s")
    wait_api()
    print("PASS tenant fixture and user token hook")


def orders():
    ids = lab.sql("""select o.id from public.orders o join auth.users u on u.id=o.user_id
        where u.email in ('alice@example.com','bob@example.com')
        order by u.email, o.tenant_id nulls last""").splitlines()
    assert len(ids) == len(set(ids)) == 4
    return [str(uuid.UUID(value)) for value in ids]


def restrict():
    # Keep release policies. Replace the bootstrap's same-namespace allow rule.
    dns = {"to": [{"namespaceSelector": {"matchLabels": {"kubernetes.io/metadata.name": "kube-system"}},
                   "podSelector": {"matchLabels": {"k8s-app": "kube-dns"}}}],
           "ports": [{"protocol": p, "port": 53} for p in ("TCP", "UDP")]}
    edges = {"db": ([("api", 5432), ("generic", 5432), ("delegation", 5432)], []),
             "kc": ([("api", 8080)], []),
             "api": ([(app, 8443) for app in ("client", "generic", "order", "delegation")],
                     [("db", 5432), ("kc", 8080)]),
             "client": ([], [("api", 8443), ("delegation", 8081)])}

    def path(direction, pair):
        target, port = pair
        return {direction: [{"podSelector": {"matchLabels": {"app": target}}}], "ports": [{"port": port}]}

    for name, (ingress, egress) in edges.items():
        lab.resource("NetworkPolicy", name, dict(podSelector={"matchLabels": {"app": name}},
            policyTypes=["Ingress", "Egress"], ingress=[path("from", p) for p in ingress],
            egress=[dns, *[path("to", p) for p in egress]]))
    lab.k("patch", "networkpolicy", "isolate", "--type=merge", "-p", '{"spec":{"ingress":[],"egress":[]}}')


STEPS = ("linked", "rotated", "suspend", "resume", "revoked", "disable", "enable", "contain", "release", "data-revoked", "tenant", "audit")
COUNT = """select count(distinct s.id) from auth.sessions s join auth.users u on u.id=s.user_id
           where u.email='alice@example.com'"""


def check_audit(traces, expected=8):
    assert len(traces) == len(set(traces)) == expected and all(re.fullmatch("[0-9a-f]{32}", t) for t in traces)
    ids = ",".join("'" + t + "'" for t in traces)
    assert lab.sql(f"""select count(*) from (
        select trace_id from mcp_private.audit_events where trace_id in ({ids})
        group by trace_id having count(*)=3 and count(distinct call_id)=3
            and bool_and(phase='result' and outcome='ok' and actor_ref is not null)
            and count(*) filter(where service='generic' and tool='internal/capabilities')=1
            and count(*) filter(where service='generic' and tool='get_orders')=1
            and count(*) filter(where service='order' and tool='check_order')=1) a""") == str(expected)


def control(stage, traces, baseline):
    if stage in ("linked", "rotated"):
        assert int(lab.sql(COUNT)) == baseline + 2, "two distinct GoTrue sessions"
        generation = lab.sql("select generation from mcp_identity.credentials")
        assert generation == ("0" if stage == "linked" else "1"), "wrong refresh generation"
    elif stage == "suspend":
        assert lab.sql("""insert into mcp_identity.read_revocations(principal)
                          select principal from mcp_identity.bindings returning 1""") == "1"
    elif stage == "resume":
        assert lab.sql("delete from mcp_identity.read_revocations returning 1") == "1"
    elif stage in ("disable", "enable"):
        employee_enabled(stage == "enable")
    elif stage == "contain":
        # The sole binding at this stage is the synthetic employee-a. Invalidate every session.
        assert lab.sql("select count(*) from mcp_identity.bindings") == "1"
        assert lab.sql("""begin;
            insert into mcp_identity.read_revocations(principal) select principal from mcp_identity.bindings;
            select mcp_identity.apply('suspend', jsonb_build_object('id',s.id,'login',s.login,'principal',b.principal))
                from mcp_identity.bindings b join mcp_identity.sessions s on s.binding=b.id limit 1;
            commit;""") == "true"
        assert lab.sql("select count(*) from mcp_identity.sessions") == "0"
    elif stage == "release":
        assert lab.sql("delete from mcp_identity.read_revocations returning 1") == "1"
    elif stage == "data-revoked":
        assert lab.sql("select count(*) from mcp_identity.bindings where not suspended") == "2"
    elif stage == "tenant":
        assert lab.sql("""update auth.users set raw_app_meta_data=raw_app_meta_data || '{"tenant_id":"south"}'::jsonb
                          where email='bob@example.com' returning 1""") == "1"
    elif stage == "audit":
        assert lab.sql("""select count(*) from mcp_identity.bindings b where suspended
                          and not exists (select from mcp_identity.sessions s where s.binding=b.id)""") == "1"
        check_audit(traces)


def run_client(values, baseline, *, profile='m0', steps=STEPS, handle=control, scenario=None):
    # Test code contains no credentials. All runtime input travels via stdin, never argv or files.
    import threading
    header = """
    import {createInterface} from 'node:readline';
    const channel = createInterface({input:process.stdin})[Symbol.asyncIterator]();
    const read = async () => JSON.parse((await channel.next()).value);
    const input = await read();
    async function step(stage, traces=[]) {
        console.log(JSON.stringify({stage,traces}));
        const reply = await read();
        if (reply === stage) return;
        if (reply?.stage !== stage) throw Error('stage');
        return reply.data;
    }
    """
    shared = (BASE / "client.mjs").read_text(encoding="utf-8").split("for (const u of input.users)")[0]
    contract = (BASE / (profile + "-contract.mjs")).read_text(encoding="utf-8")
    client = (BASE / "m0-client.mjs").read_text(encoding="utf-8")
    if profile in ("m1", "m2"):
        client = client.split("async function execute()")[0] + (BASE / (profile + "-client.mjs")).read_text(encoding="utf-8")
    if profile == "m2":
        if scenario:
            contract = ""
            client = client.split("async function execute()")[0] + scenario
        shared = shared.replace("return fetch(base+path,", "return onReplica(path,")
    source = header + shared + contract + client + """
    try {
        const metrics = await execute();
        const recovery = validateM0(metrics);
        console.log(JSON.stringify({metrics, recovery}));
        process.exit(0);
    } catch (e) {
        const frame = e.stack?.match(/m0[.]mjs:(\\d+):/);
        const message = e.message?.split('\\n')[0].trim();
        const reason = /^(?:[a-z0-9-]+|[a-z_\\/]+ (?:HTTP [0-9]+|rejected|RPC -?[0-9]+))$/.test(message)
            ? message : 'client-error';
        console.log(JSON.stringify({error:reason,line:Number(frame?.[1]||0)}));
        process.exit(1);
    }
    """
    if profile in ("m1", "m2"):
        source = source.replace("validateM0(metrics)", "validate" + profile.upper() + "(metrics)")
    lab.k("exec", "-i", "deploy/client", "--", "node", "-e",
          "require('fs').writeFileSync('/tmp/m0.mjs', require('fs').readFileSync(0))", data=source)
    with subprocess.Popen(["kubectl", "-n", lab.ns, "exec", "-i", "deploy/client", "--", "node", "/tmp/m0.mjs"],
                         stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True) as proc:
        # The isolated fault scenario includes three fixed one-minute cooldowns.
        timeout = 360 if profile == "m2" and scenario and values.get("probe") and values["probe"].get("stage") == "fault" else 280
        timer = threading.Timer(timeout, proc.kill)
        timer.start()
        try:
            for expected in (*steps, "done"):
                print(json.dumps(values), file=proc.stdin, flush=True)
                event = json.loads(proc.stdout.readline() or "{}")
                if "error" in event:
                    raise AssertionError(f"client {event['error']} at line {event['line']}")
                if expected == "done":
                    assert proc.wait(timeout=15) == 0
                    assert event["recovery"] in (("verified",) if profile == "m2" else ("enforced",) if profile == "m1" else
                        ("platform-revocation-required", "no-reactivation-observed"))
                    return event
                assert event.get("stage") == expected, "missing client stage " + expected
                data = handle(expected, event["traces"], baseline)
                print("PASS", expected, flush=True)
                values = expected if data is None else {"stage": expected, "data": data}
        finally:
            timer.cancel()
            if proc.poll() is None:
                proc.kill()


def runtime_images(expected=None):
    # Compare running pods to the lock, including both delegation replicas.
    rows = json.loads(lab.k("get", "pods", "-o", "json"))["items"]
    observed = {}
    replicas = {}
    keys = {"gateway": "router", "client": "adapter", "relay": "adapter"}
    for row in rows:
        name = row["metadata"]["labels"]["app"]
        if row["metadata"].get("deletionTimestamp"):
            continue
        statuses = row["status"]["containerStatuses"]
        assert len(statuses) == len(row["spec"]["containers"])
        for c in statuses:
            key = keys.get(c["name"], c["name"])
            assert c["ready"] and c["imageID"].endswith(lab.images[key].split("@")[1]), key
            observed[key] = lab.images[key].split("@")[1]
        replicas[name] = replicas.get(name, 0) + 1
    assert set(observed) == (IMAGES if expected is None else expected) and replicas.get("delegation") == 2
    return observed


def verify():
    assert lab.sql("select count(*) from mcp_identity.bindings") == "0", "Require a clean M0 fixture"
    assert lab.sql("select count(*) from mcp_identity.read_revocations") == "0"
    assert lab.sql("select count(*) from auth.users") == "2"
    (OUT / "result.json").write_text('{"status":"pending"}', encoding="utf-8")
    digests = runtime_images()
    # Back-to-back verification runs share the lab's per-minute quotas. Do not relax
    # them or retry failed reads. Start with a fresh window before issuing any token.
    quiet = int(lab.sql("""select greatest(0,ceil(62-extract(epoch from
        (clock_timestamp()-max(received_at)))))::integer from mcp_private.audit_events"""))
    if not 0 <= quiet <= 62:
        raise RuntimeError("Invalid database clock")
    if quiet:
        print("Waiting for the previous functional run's quota window:", quiet, flush=True)
        time.sleep(quiet)
    employee_enabled(True)
    s = lab.read_secret("bootstrap")
    values = dict(password=s["admin"], exchange=s["exchange"], orders=orders(),
                  agent=lab.read_secret("m0-agent")["client_secret"])
    try:
        result = run_client(values, int(lab.sql(COUNT)))
    finally:
        # No pre-existing binding in this run. Restore synthetic users, never touch the shared realm.
        lab.sql("""begin;
          delete from mcp_identity.read_revocations where principal in (select principal from mcp_identity.bindings);
          delete from mcp_identity.bindings;
          update auth.users set raw_app_meta_data=raw_app_meta_data || '{"tenant_id":"north"}'::jsonb
              where email='bob@example.com';
          commit;""")
        employee_enabled(True)
    result.update(status="feasibility-only", steps=list(STEPS), namespace=lab.ns,
                  at=datetime.now(timezone.utc).isoformat(),
                  images=digests)
    (OUT / "result.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    print("M0 feasibility only:", result["recovery"], json.dumps(result["metrics"]))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["prepare", "provision", "database", "deploy", "fixtures", "verify", "destroy"])
    parser.add_argument("name", nargs="?")
    args = parser.parse_args()
    attach(args.action, args.name)
    if args.action == "provision":
        lab.provision(offline_realm)
    elif args.action == "database":
        initialize()
    elif args.action == "deploy":
        deploy()
    elif args.action == "fixtures":
        fixtures()
        restrict()
    elif args.action == "verify":
        verify()
    elif args.action == "destroy":
        lab.k("delete", "ns", lab.ns, "--wait=true", "--timeout=90s")
        OWNER.unlink()
        print("PASS removed M0 namespace")


if __name__ == "__main__":
    main()
