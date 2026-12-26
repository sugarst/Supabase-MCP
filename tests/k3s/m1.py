"""M1 testing: isolated Keycloak history, PostgreSQL revocation and the current .NET build."""
import argparse
import hashlib
import re
import time
import json
from pathlib import Path
import secrets

import lab
import m0

OUT = Path("artifacts/m1")
ROUTES = """
 location = /admin/realms/mcp/admin-events { limit_except GET { deny all; } proxy_pass http://kc:8080; }
 location = /admin/realms/mcp/events/config { limit_except GET { deny all; } proxy_pass http://kc:8080; }
"""


def realm(config):
    m0.offline_realm(config)
    config.update(adminEventsEnabled=True, adminEventsDetailsEnabled=False)
    for client in config["clients"]:
        if client["clientId"] in ("desktop", m0.AGENT):
            client["protocolMappers"].append(dict(name="auth time", protocol="openid-connect",
                protocolMapper="oidc-usersessionmodel-note-mapper", config={"access.token.claim": "true",
                    "user.session.note": "AUTH_TIME", "claim.name": "mcp_auth_time", "jsonType.label": "long",
                    "id.token.claim": "true", "introspection.token.claim": "true"}))
    monitor = secrets.token_hex(32)
    lab.secret("events-reader", {"EVENTS_SECRET": monitor})
    config["clients"].append(dict(clientId="mcp-events", secret=monitor, protocol="openid-connect",
        serviceAccountsEnabled=True, standardFlowEnabled=False, directAccessGrantsEnabled=False,
        publicClient=False, fullScopeAllowed=False, defaultClientScopes=[], optionalClientScopes=[],
        protocolMappers=config["clients"][-1]["protocolMappers"]))
    config["clientScopeMappings"] = {"realm-management": [dict(client="mcp-events", roles=["view-events"])]}
    config["users"].append(dict(username="service-account-mcp-events", enabled=True,
        serviceAccountClientId="mcp-events", clientRoles={"realm-management": ["view-events"]}))


def assembly_digest():
    return hashlib.sha256((OUT / "adapter/GenericMcp.Delegation.Host.dll").read_bytes()).hexdigest()


def overlay(items):
    # k3s unpacks only the digest-checked .NET publish into an emptyDir. The public
    # deployment, registry and existing lab are untouched.
    lab.out = OUT
    init = lab.package("adapter")
    init["image"] = lab.images["adapter"]
    init["command"][-1] += f'; echo "{assembly_digest()}  /work/GenericMcp.Delegation.Host.dll" | sha256sum -c -'
    init["securityContext"]["runAsUser"] = 1654
    app = next(o for o in items if o["kind"] == "Deployment" and o["metadata"]["name"] == "delegation")
    pod = app["spec"]["template"]["spec"]
    pod["securityContext"]["fsGroup"] = 1654
    pod["initContainers"] = [init]
    mount = dict(name="work", mountPath="/work")
    pod["volumes"].extend(dict(name=k, **v) for k, v in init.pop("_vol").items())
    app = next(c for c in pod["containers"] if c["name"] == "delegation")
    app["command"] = ["dotnet", "/work/GenericMcp.Delegation.Host.dll"]
    app["volumeMounts"].append(dict(mount, readOnly=True))
    return app


def customize(items):
    app = overlay(items)
    app["env"] = [e for e in app["env"] if e["name"] != "WEB_CLIENT"]
    app["env"].extend(dict(name=k, value=v) for k, v in dict(WEB_CLIENT="desktop", IDENTITY_GUARD="true",
        DELEGATED_CLIENT=m0.AGENT, EVENTS_CLIENT="mcp-events").items())
    app["envFrom"].append(dict(secretRef=dict(name="events-reader")))


STEPS = ("disable", "enable", "rapid", "block", "release", "tenant", "audit")


def control(stage, traces, ctx):
    if stage == "disable":
        assert lab.sql("select count(*) from mcp_identity.bindings") == "2"
        key = lab.sql("select principal from mcp_identity.bindings order by linked_at limit 1")
        assert re.fullmatch("[a-f0-9]{64}", key)
        ctx["key"] = key
        m0.employee_enabled(False)
        # Require proactive cleanup while no MCP request is running.
        for _ in range(23):
            if lab.sql(f"""select exists(select from mcp_identity.bindings b where b.principal='{key}'
                and suspended and not exists(select from mcp_identity.sessions s where s.binding=b.id))""") == "t":
                break
            time.sleep(1)
        else:
            raise AssertionError("Missing background revocation")
    elif stage == "enable":
        m0.employee_enabled(True)
    elif stage == "rapid":
        # No client calls between the two changes.
        m0.employee_enabled(False)
        m0.employee_enabled(True)
    elif stage in ("block", "release"):
        key = ctx["key"]
        deny = "true" if stage == "block" else "false"
        revision = int(lab.sql(f"select revision from mcp_identity.principal_access where principal='{key}'"))
        assert int(lab.sql(f"""set role mcp_identity_operator;
            select mcp_identity.set_principal_block('{key}',{deny},{revision})""")) == revision + 1
    elif stage == "tenant":
        m0.control(stage, [], 0)
    elif stage == "audit":
        m0.control(stage, traces, 0)
        key = ctx["key"]
        assert lab.sql(f"""select count(*)>=3 and count(distinct revision)=count(*)
                          from mcp_identity.access_events where principal='{key}' and reason='provider'""") == "t"


def verify():
    assert lab.sql("select count(*) from auth.users") == "2"
    assert lab.sql("select count(*) from mcp_identity.bindings") == "0"
    (OUT / "result.json").write_text('{"status":"pending"}', encoding="utf-8")
    digests = m0.runtime_images()
    digest = assembly_digest()
    assert lab.sql("select required from mcp_identity.guard_policy") == "t"
    pods = json.loads(lab.k("get", "pods", "-l", "app=delegation", "-o", "json"))["items"]
    active = [p for p in pods if not p["metadata"].get("deletionTimestamp")]
    assert len(active) == 2
    for pod in active:
        assert digest in pod["spec"]["initContainers"][0]["command"][-1]
        assert pod["status"]["initContainerStatuses"][0]["state"]["terminated"]["exitCode"] == 0
        app = next(c for c in pod["spec"]["containers"] if c["name"] == "delegation")
        assert app["command"] == ["dotnet", "/work/GenericMcp.Delegation.Host.dll"]
    quiet = int(lab.sql("""select greatest(0,ceil(62-extract(epoch from
        (clock_timestamp()-max(received_at)))))::integer from mcp_private.audit_events"""))
    assert 0 <= quiet <= 62
    if quiet:
        print("Waiting for a new functional quota window", quiet, flush=True)
        time.sleep(quiet)
    s = lab.read_secret("bootstrap")
    values = dict(password=s["admin"], exchange=s["exchange"], orders=m0.orders(),
                  agent=lab.read_secret("m0-agent")["client_secret"])
    m0.employee_enabled(True)
    time.sleep(2)
    try:
        result = m0.run_client(values, {}, profile="m1", steps=STEPS, handle=control)
    finally:
        lab.sql("""begin;
            delete from mcp_identity.bindings;
            update auth.users set raw_app_meta_data=raw_app_meta_data || '{"tenant_id":"north"}'::jsonb
                where email='bob@example.com';
            commit;""")
        m0.employee_enabled(True)
    result.update(steps=list(STEPS), namespace=lab.ns, runtimeImages=digests, assemblySha256=digest)
    (OUT / "result.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    print("PASS M1", result["metrics"])


MIGRATION = Path("docs/migrations/024_identity_guard.sql")


# Run only against the private, temporary "governed" PostgreSQL instance. Use
# pg_blocking_pids to prove overlap instead of inferring a race from timestamps.
RACE = """
psql -XqAt -v ON_ERROR_STOP=1 <<'BLOCK' &
set statement_timeout='12s';
begin;
set local role mcp_identity_operator;
select verify(mcp_identity.set_principal_block(repeat('f',64),true,0)=1,'block');
reset role;
do $$ begin
    loop
        perform pg_stat_clear_snapshot();
        exit when exists(select from pg_stat_activity where application_name='m1-consume'
            and pg_backend_pid()=any(pg_blocking_pids(pid)));
        perform pg_sleep(0.02);
    end loop;
end $$;
commit;
BLOCK
blocker=$!
PGAPPNAME=m1-consume psql -XqAt -v ON_ERROR_STOP=1 <<'CONSUME'
set statement_timeout='15s';
do $$ begin
    loop
        perform pg_stat_clear_snapshot();
        exit when exists(select from pg_locks where locktype='advisory' and granted and mode='ExclusiveLock');
        perform pg_sleep(0.02);
    end loop;
end $$;
set role mcp_delegation_runtime;
select verify(mcp_identity.apply_guarded('consume',jsonb_build_object(
    'environment','fixture','policy',repeat('3',64),'epoch',6,
    'id','22222222-aaaa-aaaa-aaaa-aaaaaaaaaaaa','principal',repeat('f',64),'login','bound',
    'digest','m1-race','generation',1,'call',true)) is null,'waiting consumer denied');
CONSUME
wait "$blocker"
psql -XqAt -v ON_ERROR_STOP=1 -c "select verify(not exists(select from mcp_identity.grants
    where digest='m1-race'),'pending grant removed');select 'verified'"
"""


def database_checks():
    (OUT / "checks.json").write_text('{"status":"pending"}', encoding="utf-8")
    # Separate data directories and private sockets also isolate cluster-wide roles.
    bootstrap = """
d=$(mktemp -d /work/m1-check.XXXXXXXX)
initdb -U postgres -D "$d/data" --auth-local=trust --auth-host=reject --locale=C -E UTF8 --no-sync >/dev/null
pg_ctl -D "$d/data" -l "$d/log" -o "-h '' -k $d -p 55432 -c shared_buffers=16MB -c fsync=off" -w start >/dev/null
trap 'pg_ctl -D "$d/data" -m fast -w stop >/dev/null' EXIT
export PGHOST="$d" PGPORT=55432 PGUSER=postgres PGDATABASE=postgres
psql -XqAt -v ON_ERROR_STOP=1
"""
    checks = Path("tests/DatabaseChecks")
    migrations = MIGRATION.parent
    install = migrations / "platform/install.sql"
    base = [install.parent / line[4:] for line in install.read_text(encoding="utf-8").splitlines()
            if line.startswith("\\ir ")]
    next_migration = migrations / "025_personal_tokens.sql"
    portal = migrations / "026_portal_sessions.sql"
    reservations = migrations / "027_delegation_reservations.sql"
    assert [p.resolve() for p in base[-4:]] == [p.resolve() for p in (MIGRATION, next_migration, portal, reservations)]
    historical = [migrations / (name + ".sql") for name in (
        "001_exposed_tables", "002_readonly_role", "003_rls_policies", "005_read_only_launch",
        "optional/006_select_rows", "optional/007_order_writes", "009_tool_rbac", "010_audit_events",
        "011_audit_lifecycle", "012_identity_bindings", "013_delegation_sessions", "014_delegation_grants",
        "015_delegation_lifecycle", "optional/016_atomic_order_writes", "017_binding_recovery",
        "018_workload_audit", "optional/019_order_receipt", "020_identity_upgrade", "021_workload_tools")]
    regular = [checks / "identity-guard.sql", checks / "personal-tokens.sql", checks / "portal.sql", checks / "governance.sql"]
    cases = {
        "empty": [*base, checks / "empty.sql", *regular],
        "upgrade": [checks / "historical-table.sql", *historical, checks / "before-upgrade.sql",
                    migrations / "022_platform_upgrade.sql", migrations / "023_catalog_governance.sql",
                    MIGRATION, next_migration, portal, reservations, checks / "after-upgrade.sql", *regular],
        "governed": [*base[:-4], checks / "governance.sql", MIGRATION, next_migration, portal, reservations,
                     checks / "after-governed.sql", checks / "personal-tokens.sql", checks / "portal.sql"],
    }
    for scenario, files in cases.items():
        sql = "-- M1\nset client_min_messages=warning;\n" + "\n".join(
            p.read_text(encoding="utf-8-sig") for p in [checks / "provider.sql", *files])
        script = bootstrap
        if scenario == "governed":
            sql += """
update mcp_identity.bindings set principal=repeat('f',64) where principal='governed';
select verify(mcp_identity.apply_guarded('issue',pg_temp.payload('m1-race',6,3) ||
    jsonb_build_object('principal',repeat('f',64)))='true','race fixture');
"""
            script += RACE
        output = lab.k("exec", "-i", "deploy/db", "--", "sh", "-ec", script,
                       data=sql + "\nselect 'verified';\n")
        assert output.endswith("verified")
        print("PASS PostgreSQL", scenario, flush=True)
    (OUT / "checks.json").write_text(json.dumps(dict(namespace=lab.ns, passed=list(cases))), encoding="utf-8")


def persistence():
    # Keep the provider and PostgreSQL running. Replace both delegation processes.
    evidence = OUT / "result.json"
    result = json.loads(evidence.read_text(encoding="utf-8"))
    assert result["namespace"] == lab.ns and result["assemblySha256"] == assembly_digest()
    assert result["recovery"] == "enforced" and result["steps"] == list(STEPS)
    result["restart"] = "pending"
    evidence.write_text(json.dumps(result, indent=2), encoding="utf-8")
    snapshot = """select count(*)||':'||max(a.revision)||':'||max(a.cutoff_ms)
        from mcp_identity.principal_access a join mcp_identity.access_events e using(principal)
        where e.reason in ('block','release') and not a.blocked"""
    before = lab.sql(snapshot)
    count, revision, cutoff = map(int, before.split(":"))
    assert count >= 2 and revision >= count and cutoff > 0

    def pod_ids():
        pods = json.loads(lab.k("get", "pods", "-l", "app=delegation", "-o", "json"))["items"]
        return {p["metadata"]["uid"] for p in pods if not p["metadata"].get("deletionTimestamp")}

    old = pod_ids()
    assert len(old) == 2
    lab.k("rollout", "restart", "deployment/delegation")
    lab.k("rollout", "status", "deployment/delegation", "--timeout=90s")
    new = pod_ids()
    assert len(new) == 2 and not old.intersection(new)
    assert m0.runtime_images() == result["runtimeImages"]
    assert lab.sql(snapshot) == before
    assert lab.sql("select required from mcp_identity.guard_policy") == "t"
    result["restart"] = "preserved"
    evidence.write_text(json.dumps(result, indent=2), encoding="utf-8")
    print("PASS both delegation pods replaced; revocation revision and cutoff preserved")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["prepare", "provision", "database", "deploy", "fixtures", "checks", "verify", "persistence", "destroy"])
    parser.add_argument("name", nargs="?")
    args = parser.parse_args()
    m0.attach(args.action, args.name, "m1")
    if args.action == "provision":
        lab.provision(realm)
    elif args.action == "database":
        m0.initialize(ROUTES)
        lab.sql("update mcp_identity.guard_policy set required=true")
    elif args.action == "checks":
        database_checks()
    elif args.action == "deploy":
        m0.deploy(customize)
    elif args.action == "fixtures":
        m0.fixtures()
        m0.restrict()
    elif args.action == "verify":
        verify()
    elif args.action == "persistence":
        persistence()
    elif args.action == "destroy":
        lab.k("delete", "ns", lab.ns, "--wait=true", "--timeout=90s")
        lab.state.unlink()
        print("PASS removed M1 namespace")


if __name__ == "__main__":
    main()
