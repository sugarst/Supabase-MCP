"""Overlap two genuine HTTPS requests in the disposable lifecycle database."""
import json

import lab


# Pause the admitted read after authorization but before ticket issuance. The
# quota INSERT holds neither a session lock nor a principal lock. Success requires
# observing this exact reservation contested by a refresh, or removed by revoke.
INSTALL = """-- Synthetic M4 only
begin;
create table mcp_identity.lab_overlap (
    retiring boolean, started timestamptz, observed timestamptz, consumed int default 0);
create function mcp_identity.lab_overlap_probe() returns trigger language plpgsql
set search_path=pg_catalog,mcp_identity,pg_temp as $probe$
declare
    req uuid;
    retiring_now boolean;
    started_at timestamptz := clock_timestamp();
    seen timestamptz;
begin
    if tg_table_name='grants' then
        update lab_overlap set consumed=consumed+1;
        return new;
    end if;
    if not exists(select from bindings where actor=new.actor) then return new; end if;
    select retiring into retiring_now from lab_overlap where started is null;
    if not found then return new; end if;
    select reservation into strict req from read_reservations;
    loop
        select waiting_since into seen from read_reservations where reservation=req;
        if retiring_now and not found then seen := clock_timestamp(); exit; end if;
        exit when not retiring_now and seen is not null;
        if clock_timestamp()-started_at > interval '3.5 seconds' then
            raise exception 'no overlap';
        end if;
        perform pg_sleep(0.015);
    end loop;
    update lab_overlap set started=started_at,observed=seen;
    return new;
end $probe$;
create trigger lab_before_issue before insert on mcp_identity.quotas
    for each row execute function mcp_identity.lab_overlap_probe();
create trigger lab_consumed after update of consumed_at on mcp_identity.grants
    for each row when (old.consumed_at is null and new.consumed_at is not null)
    execute function mcp_identity.lab_overlap_probe();
commit;"""

REMOVE = """drop trigger lab_before_issue on mcp_identity.quotas;
drop trigger lab_consumed on mcp_identity.grants;
drop function mcp_identity.lab_overlap_probe();
drop table mcp_identity.lab_overlap;"""

# The desktop has an 8h lifetime. The offline providers are issued just before
# consent. The timestamps schedule the first call only. The claim itself and
# the exact committed generations determine whether the test passed.
BOUNDARIES = {
    "oauth": "select expires-interval '8 hours'+interval '20 seconds' from mcp_identity.sessions",
    "keycloak": """select max(occurred_at)+interval '40 seconds'
        from mcp_identity.personal_events where action='consent'""",
    "supabase": """select max(occurred_at)+interval '60 seconds'
        from mcp_identity.personal_events where action='consent'"""
}


def generations(label):
    if label == "oauth":
        return [int(lab.sql("select generation from mcp_identity.credentials"))]
    return json.loads(lab.sql("""select json_agg(generation order by provider)
        from mcp_identity.personal_refresh where lease is null"""))


def run(trial, baseline):
    assert lab.ns.startswith("mcp-verify-m4-")
    expected = {"oauth": ([0], [1]), "keycloak": ([0, 0], [1, 0]), "supabase": ([1, 0], [1, 1])}
    evidence = {}
    labels = (*expected, "revoke", "logout")
    steps = [label + suffix for label in labels for suffix in ("-arm", "-done")]

    def handle(stage, events, context):
        if stage == "clean":
            assert len(events) == 6 and all(e["kind"] == "control" for e in events)
            assert lab.sql("""select (select count(*) from mcp_identity.read_reservations)
                + (select count(*) from mcp_identity.sessions) + (select count(*) from mcp_identity.credentials)
                + (select count(*) from mcp_identity.personal_tokens) + (select count(*) from mcp_identity.grants)
                + (select count(*) from mcp_identity.transport_links)
                + (select count(*) from mcp_identity.personal_refresh)""") == "0"
            trial.verify_events(events)
            return
        label, phase = stage.split("-")
        retiring = label not in expected
        if phase == "arm":
            lab.sql("truncate mcp_identity.lab_overlap; insert into mcp_identity.lab_overlap(retiring) values("
                    + ("true" if retiring else "false") + ")")
            if not retiring:
                assert generations(label) == expected[label][0]
                lab.sql(f"""select pg_sleep(greatest(0,extract(epoch from
                    (({BOUNDARIES[label]})-interval '1.7 seconds'-clock_timestamp()))))""")
            return
        result = json.loads(lab.sql("""select json_build_object('overlapMs',
            floor(extract(epoch from (observed-started))*1000),'consumed',consumed)
            from mcp_identity.lab_overlap"""))
        assert 0 < result["overlapMs"] < 3600 and result["consumed"] == (0 if retiring else 2)
        if not retiring:
            assert len(events) == (labels.index(label)+1)*2
            result["generations"] = generations(label)
            assert result["generations"] == expected[label][1]
        evidence[label] = result

    lab.sql(INSTALL)
    try:
        metrics = trial.client("concurrent", baseline, (*steps, "clean"), handle)
    finally:
        lab.sql(REMOVE)
    assert metrics["revoked"] == metrics["logout"] == 403 and metrics["blocked"] == 1
    assert metrics["scopeDenials"] == 8 and metrics["retiredTokens"] == 2
    assert trial.observe(0)[0] == baseline
    trial.record("concurrent", dict(probes=evidence, platform=baseline["platform"], **metrics))
