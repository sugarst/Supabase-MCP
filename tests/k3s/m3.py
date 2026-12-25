"""One disposable M3 namespace. No application overrides or inherited database."""
import argparse
import copy
import json
from pathlib import Path
import secrets
import subprocess
import time

import lab
import m0
import m1
import m2

OUT = Path("artifacts/m3")
ORIGIN = "https://delegation:8081"
AGENT_CALLBACK = ORIGIN + "/console/agent/callback"


def realm(config):
    m1.realm(config)
    portal = copy.deepcopy(config["clients"][0])
    secret = secrets.token_hex(32)
    portal.update(clientId="mcp-console", publicClient=False, secret=secret,
                  clientAuthenticatorType="client-secret", optionalClientScopes=["order.check"],
                  redirectUris=[ORIGIN + "/console/login/callback"])
    portal["protocolMappers"][0]["config"]["id.token.claim"] = "true"
    config["clients"].append(portal)
    agent = next(c for c in config["clients"] if c["clientId"] == m0.AGENT)
    agent["redirectUris"] = [AGENT_CALLBACK]
    lab.secret("portal-config", dict(PORTAL_SECRET=secret, PAT_HMAC_KEY=secrets.token_hex(32),
               DELEGATED_SECRET=lab.read_secret("m0-agent")["client_secret"]))


def install(sql, password):
    assert lab.ns.startswith(("mcp-verify-m3-", "mcp-verify-m4-"))
    assert sql("select to_regnamespace('mcp_identity') is null and to_regclass('public.orders') is null") == "t"
    script = Path("docs/migrations/platform/install.sql")
    sql(Path("tests/DatabaseChecks/provider.sql").read_text().split("create function public.verify")[0])
    for line in script.read_text().splitlines():
        if line.startswith("\\ir "):
            sql((script.parent / line[4:]).read_text(encoding="utf-8-sig"))
    sql(Path("samples/OrderExtension/database/order-read.sql").read_text(encoding="utf-8-sig"))
    sql(f"""alter role mcp_gateway login password '{password}';
        grant authenticated to mcp_gateway;
        alter role mcp_readonly login;
        update public.mcp_exposed_tables set exposed=true where table_name='orders' and not allow_write;
        update mcp_identity.guard_policy set required=true,pat_enabled=true;""")
    assert sql("select not has_table_privilege('authenticated','orders','INSERT')") == "t"
    print("PASS fresh platform, no write extension")


def configure(items):
    proofs = json.loads((OUT / "proofs.json").read_bytes())
    for app in (x for x in items if x["kind"] == "Deployment"):
        pod = app["spec"]["template"]["spec"]
        assert not pod.get("initContainers")
        for c in pod["containers"]:
            key = c["name"]
            if key in ("generic", "order", "delegation"):
                assert c["image"].endswith("@" + proofs[key]["digest"])
                assert "command" not in c and not any(v["mountPath"] == "/app" for v in c["volumeMounts"])
            if key == "delegation":
                c["env"] = [e for e in c["env"] if e["name"] != "WEB_CLIENT"]
                c["env"].extend(dict(name=k, value=v) for k, v in dict(
                    WEB_CLIENT="desktop", IDENTITY_GUARD="true", DELEGATED_CLIENT=m0.AGENT,
                    EVENTS_CLIENT="mcp-events", PAT_ENVIRONMENT="m3-isolated", PAT_ACCEPT_ENABLED="true",
                    PAT_ISSUANCE_ENABLED="true", DELEGATED_REDIRECT=AGENT_CALLBACK,
                    PORTAL_ENABLED="true", PORTAL_ORIGIN=ORIGIN, PORTAL_CLIENT="mcp-console").items())
                for secret in ("events-reader", "portal-config"):
                    c["envFrom"].append(dict(secretRef=dict(name=secret)))


def browser(*, stock=None):
    # Only loopback listeners, synthetic credentials on stdin and pins for the two disposable leaves.
    from contextlib import ExitStack
    from cryptography import x509
    from cryptography.hazmat.primitives import serialization
    import base64
    import hashlib
    import re
    assert lab.ns.startswith(("mcp-verify-m3-", "mcp-verify-m4-"))
    images = m0.runtime_images(m0.IMAGES | {"inventory"} if stock else None)
    # Both suites use the same synthetic actor. Preserve the real production quota.
    quiet = int(lab.sql("""select greatest(0,ceil(62-extract(epoch from
        (clock_timestamp()-max(received_at)))))::integer from mcp_private.audit_events"""))
    assert 0 <= quiet <= 62
    if quiet:
        print("Waiting for the next quota window", quiet, flush=True)
        time.sleep(quiet)
    baseline = int(lab.sql("select coalesce(max(seq),0) from mcp_identity.personal_events"))
    evidence = OUT / "browser.json"
    evidence.write_text('{"status":"pending"}')
    with ExitStack() as stack:
        def forward(name, remote):
            proc = subprocess.Popen(["kubectl", "-n", lab.ns, "port-forward", "--address=127.0.0.1",
                                     name, ":" + str(remote)], stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                    text=True, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            stack.callback(proc.wait, 5)
            stack.callback(proc.terminate)
            match = re.search(r"Forwarding from 127\.0\.0\.1:(\d+)", proc.stdout.readline())
            if not match:
                raise RuntimeError("Could not start lab-only forwarding")
            return int(match[1])

        def pin(name):
            pem = lab.read_secret(name + "-tls")["tls.crt"]
            key = x509.load_pem_x509_certificate(pem.encode()).public_key()
            raw = key.public_bytes(serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)
            return base64.b64encode(hashlib.sha256(raw).digest()).decode()

        if stock:
            pods = m2.replicas(images["delegation"], immutable=True)
        else:
            pods = m2.replicas(m1.assembly_digest() if lab.ns.startswith("mcp-verify-m4-") else images["delegation"])
        data = dict(password=lab.read_secret("bootstrap")["admin"], api=forward("deploy/api", 8443),
                    portals=[forward("pod/" + pod["metadata"]["name"], 8081) for pod in pods],
                    pins=[pin("api"), pin("delegation")], stock=stock)
        result = subprocess.run(["node", "tests/k3s/m3-browser.mjs"], input=json.dumps(data),
                                text=True, stdout=subprocess.PIPE, timeout=220, check=True)
        metrics = json.loads(result.stdout)
        assert metrics["lifecycle"] and metrics["tools"] == 2 and metrics["afterExpiry"] == 200
        assert lab.sql("select count(*) from mcp_identity.personal_tokens") == "0"
        assert lab.sql("select count(*) from mcp_identity.personal_authorizations") == "0"
        assert lab.sql("select count(*) from mcp_identity.portal_sessions where not pending") == "0"
        assert lab.sql(f"""select count(distinct action)=6 and count(distinct principal)=1
            and count(distinct authorization_id)=1 and count(*) filter(where action='pat_mint')=2
            from mcp_identity.personal_events where seq>{baseline}
            and action in ('consent','pat_mint','pat_replace','renew','revoke','revoke_all')""") == "t"
        metrics.update(namespace=lab.ns, runtimeImages=images)
        if stock:
            assert metrics["stockCheck"] and metrics["stockRead"] == metrics["stockExport"] == 403
        elif lab.ns.startswith("mcp-verify-m4-"):
            metrics["assemblySha256"] = m1.assembly_digest()
        evidence.write_text(json.dumps(metrics, indent=2))
        print("PASS browser, both replicas, one-time display, real MCP, lifecycle and audit")


def rollback():
    # Recreate both replicas with only the portal switched off. Keep the same immutable image and database.
    assert lab.ns.startswith("mcp-verify-m3-")
    source = (m0.BASE / "client.mjs").read_text().split("for (const u of input.users)")[0]
    source += (m0.BASE / "m0-client.mjs").read_text().split("async function execute()")[0]
    source += """
    requireOk((await request(base+'/console/')).status === 404, 'portal-disabled');
    const owner = {token:(await login(desktop,'employee-a','order.check')).access_token};
    await start(owner,userA);
    requireOk((await rpc(owner,'tools/list')).tools.length===8,'oauth-directory');
    requireOk((await tool(owner,'generic__count_orders',{})).count===1,'oauth-rls');
    requireOk((await send(owner,'/session',undefined,'DELETE')).status===204,'oauth-close');
    console.log('verified');
    """
    before = m0.runtime_images()

    def switch(value):
        lab.k("set", "env", "deploy/delegation", "-c", "delegation", "PORTAL_ENABLED=" + value)
        lab.k("rollout", "status", "deploy/delegation", "--timeout=90s")
        assert m0.runtime_images() == before

    try:
        switch("false")
        assert lab.node(source, dict(password=lab.read_secret("bootstrap")["admin"], orders=m0.orders())) == "verified"
    finally:
        switch("true")
    assert lab.node("console.log((await fetch('https://delegation:8081/console/')).status)") == "200"
    (OUT / "rollback.json").write_text(json.dumps(dict(namespace=lab.ns, portal=[404, 200], oauthTools=8)))
    print("PASS portal rollback and re-enable, OAuth directory and RLS")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["prepare", "provision", "database", "checks", "deploy",
                                           "fixtures", "regression", "browser", "rollback", "destroy"])
    parser.add_argument("name", nargs="?")
    args = parser.parse_args()
    m0.attach(args.action, args.name, "m3")
    m1.OUT = OUT
    if args.action == "provision":
        lab.provision(realm)
    elif args.action == "database":
        m0.initialize(m1.ROUTES + "\n location /resources/ {proxy_pass http://kc:8080;}\n", install)
    elif args.action == "checks":
        m1.database_checks()
    elif args.action == "deploy":
        m0.deploy(configure, json.loads((OUT / "template-images.json").read_bytes()))
    elif args.action == "fixtures":
        m0.fixtures()
        m0.restrict()
    elif args.action == "regression":
        m2.verify(OUT / "regression.json", lab.images["delegation"].split("@")[1])
    elif args.action == "browser":
        browser()
    elif args.action == "rollback":
        rollback()
    elif args.action == "destroy":
        lab.k("delete", "ns", lab.ns, "--wait=true", "--timeout=90s")
        lab.state.unlink()
        print("PASS removed M3 namespace")


if __name__ == "__main__":
    main()
