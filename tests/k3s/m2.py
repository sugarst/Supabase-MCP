"""M2 only runs inside a fresh, UID-pinned, quota-limited k3s namespace."""
import argparse
import json
from pathlib import Path
import secrets
import time

import lab
import m0
import m1

OUT = Path("artifacts/m2")
MIGRATION = Path("docs/migrations/025_personal_tokens.sql")


def customize(items):
    m1.OUT = OUT
    m1.customize(items)
    app = next(o for o in items if o["kind"] == "Deployment" and o["metadata"]["name"] == "delegation")
    pod = app["spec"]["template"]["spec"]
    container = next(c for c in pod["containers"] if c["name"] == "delegation")
    container["env"].extend(dict(name=k, value=v) for k, v in dict(
        PAT_ENVIRONMENT="m2-isolated", PAT_ACCEPT_ENABLED="true", PAT_ISSUANCE_ENABLED="true",
        DELEGATED_REDIRECT="https://console.test/agent/callback").items())
    container["envFrom"].append(dict(secretRef=dict(name="pat-config")))


STEPS = ("issued", "expire", "sample", "scoped", "restart", "renewed", "disable", "enable", "clean")


def sample(enable):
    # Reuse the exact WorkBuddy order series in this synthetic namespace only.
    # Preserve the ownership/tenant guards of the original four-row RLS fixture.
    assert lab.ns.startswith(("mcp-verify-m2-", "mcp-verify-m3-", "mcp-verify-m4-"))
    if not enable:
        lab.sql("""begin;
            delete from public.orders where id::text like 'dec02401-b001-4000-8000-%'
                and user_id=(select id from auth.users where email='alice@example.com');
            update public.orders set tenant_id='north' where tenant_id='m2-hold'
                and user_id=(select id from auth.users where email='alice@example.com');
            commit;""")
        return
    original = Path("tests/k3s/seed-workbuddy.sql").read_text(encoding="utf-8")
    projection = original[original.index("    insert into public.orders"):original.index("    on conflict")]
    assert projection.count("owner_id, null,") == 1
    projection = projection.replace("owner_id, null,", "owner_id, 'north',")
    lab.sql("""do $m2$
        declare owner_id uuid;
        begin
        select id into strict owner_id from auth.users where email='alice@example.com';
        update public.orders set tenant_id='m2-hold' where user_id=owner_id and tenant_id='north';
        """ + projection + "; end $m2$;")
    assert lab.sql("""select count(*)=36 and sum(amount)=35072.17 from public.orders
        where tenant_id='north' and user_id=(select id from auth.users where email='alice@example.com')""") == "t"


def control(stage, traces, context):
    if stage == "issued":
        assert lab.sql("select count(*) from mcp_identity.personal_tokens") == "5"
        assert lab.sql("""select count(*)=1 and bool_and(keycloak_sealed<>supabase_sealed)
            from mcp_identity.personal_authorizations""") == "t"
        assert int(lab.sql(m0.COUNT)) == context["baseline"] + 2
    elif stage == "expire":
        assert lab.sql("""update mcp_identity.sessions set expires=now()-interval '1 second'
            where id in (select session_id from mcp_identity.personal_sessions)
            returning 1""").splitlines() == ["1"] * 3
    elif stage == "sample":
        sample(True)
    elif stage in ("scoped", "renewed"):
        if stage == "scoped":
            sample(False)
        generation = 0 if stage == "scoped" else 1
        assert lab.sql(f"""select count(*)=2 and bool_and(generation={generation} and lease is null)
            from mcp_identity.personal_refresh""") == "t"
        if generation:
            assert lab.sql("select count(*) from mcp_identity.personal_events where authorization_id in (select id from mcp_identity.personal_authorizations) and action like 'pat_commit_%'") == "2"
    elif stage == "restart":
        before = lab.sql("select count(*) from mcp_identity.transport_links")
        assert before == "3"
        lab.k("rollout", "restart", "deployment/delegation")
        lab.k("rollout", "status", "deployment/delegation", "--timeout=90s")
        pods = replicas(context["digest"])
        assert all(p["metadata"]["uid"] not in context["uids"] for p in pods)
        assert lab.sql("select count(*) from mcp_identity.transport_links") == before
        return [p["status"]["podIP"] for p in pods]
    elif stage == "disable":
        m0.check_audit(traces, 6)
        lab.sql("update mcp_identity.guard_policy set pat_enabled=false")
    elif stage == "enable":
        lab.sql("update mcp_identity.guard_policy set pat_enabled=true")
    elif stage == "clean":
        for table in ("personal_tokens", "personal_sessions", "personal_authorizations",
                      "personal_refresh", "transport_links", "personal_challenges"):
            assert lab.sql("select count(*) from mcp_identity." + table) == "0", table
        assert lab.sql("select count(*) from mcp_identity.sessions") == "1"


def replicas(digest, *, immutable=False):
    pods = json.loads(lab.k("get", "pods", "-l", "app=delegation", "-o", "json"))["items"]
    pods = [pod for pod in pods if not pod["metadata"].get("deletionTimestamp")]
    assert len(pods) == 2
    for pod in pods:
        if immutable or lab.ns.startswith("mcp-verify-m3-"):
            assert not pod["spec"].get("initContainers")
            assert any(c["name"] == "delegation" and c["ready"] and c["imageID"].endswith(digest)
                       for c in pod["status"]["containerStatuses"])
            continue
        assert digest in pod["spec"]["initContainers"][0]["command"][-1]
        assert pod["status"]["initContainerStatuses"][0]["state"]["terminated"]["exitCode"] == 0
    return pods


def verify(evidence=OUT / "result.json", image=None):
    evidence.write_text('{"status":"pending"}', encoding="utf-8")
    digests = m0.runtime_images()
    digest = image or m1.assembly_digest()
    pods = replicas(digest)
    assert lab.sql("select count(*) from auth.users") == "2"
    assert lab.sql("select count(*) from mcp_identity.bindings") == "0"
    assert lab.sql("select required and pat_enabled from mcp_identity.guard_policy") == "t"
    quiet = int(lab.sql("""select greatest(0,ceil(62-extract(epoch from
        (clock_timestamp()-max(received_at)))))::integer from mcp_private.audit_events"""))
    assert 0 <= quiet <= 62
    if quiet:
        print("Waiting for a new quota window", quiet, flush=True)
        time.sleep(quiet)
    values = dict(password=lab.read_secret("bootstrap")["admin"], orders=m0.orders(),
                  pods=[p["status"]["podIP"] for p in pods])
    try:
        result = m0.run_client(values, dict(baseline=int(lab.sql(m0.COUNT)),
                               digest=digest, uids=[p["metadata"]["uid"] for p in pods]), profile="m2",
                               steps=STEPS, handle=control)
    finally:
        sample(False)
        lab.sql("delete from mcp_identity.bindings; update mcp_identity.guard_policy set pat_enabled=true;")
    result.update(steps=list(STEPS), namespace=lab.ns, runtimeImages=digests, assemblySha256=None if image else digest)
    evidence.write_text(json.dumps(result, indent=2), encoding="utf-8")
    print("PASS M2", result["metrics"])


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["prepare", "provision", "database", "deploy", "fixtures",
                                           "checks", "verify", "destroy"])
    parser.add_argument("name", nargs="?")
    args = parser.parse_args()
    m0.attach(args.action, args.name, "m2")
    m1.OUT = OUT
    if args.action == "provision":
        lab.provision(m1.realm)
        lab.secret("pat-config", {"DELEGATED_SECRET": lab.read_secret("m0-agent")["client_secret"],
                                  "PAT_HMAC_KEY": secrets.token_hex(32)})
    elif args.action == "database":
        m0.initialize(m1.ROUTES)
        lab.sql("update mcp_identity.guard_policy set required=true,pat_enabled=true")
    elif args.action == "deploy":
        m0.deploy(customize)
    elif args.action == "fixtures":
        m0.fixtures()
        m0.restrict()
    elif args.action == "checks":
        m1.database_checks()
    elif args.action == "verify":
        verify()
    elif args.action == "destroy":
        lab.k("delete", "ns", lab.ns, "--wait=true", "--timeout=90s")
        lab.state.unlink()
        print("PASS removed M2 namespace")


if __name__ == "__main__":
    main()
