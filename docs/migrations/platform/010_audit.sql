begin;
do $$ begin
    if to_regclass('mcp_private.tool_roles') is null then
        raise exception 'Missing platform permissions';
    end if;
end $$;
create role mcp_audit_writer nologin noinherit nosuperuser nocreatedb nocreaterole noreplication nobypassrls;
create table mcp_private.audit_events (
    call_id uuid not null,
    phase text not null check (phase in ('intent','result')),
    occurred_at timestamptz not null,
    received_at timestamptz not null default clock_timestamp(),
    trace_id text check (trace_id ~ '^[0-9a-f]{32}$'),
    span_id text check (span_id ~ '^[0-9a-f]{16}$'),
    service text not null,
    tool text not null check (tool ~ '^[a-zA-Z0-9_./-]{1,128}$'),
    actor_ref text check (actor_ref ~ '^[A-F0-9]{64}$'),
    confirmation_ref text check (confirmation_ref ~ '^[A-F0-9]{64}$'),
    outcome text not null check (outcome in ('intent','ok','failed','cancelled','denied','rate_limited','outcome_unknown','unavailable')),
    duration_ms bigint not null check (duration_ms >= 0),
    primary key (service, call_id, phase),
    constraint audit_service check (service='generic' or
        (service ~ '^[a-z][a-z0-9]{0,23}$' and phase='result' and confirmation_ref is null)),
    check ((phase='intent') = (outcome='intent')),
    check (phase <> 'intent' or confirmation_ref is not null)
);
revoke all on mcp_private.audit_events from public,anon,authenticated,mcp_readonly,mcp_gateway,mcp_audit_writer;
create index audit_trace on mcp_private.audit_events(trace_id);
create index audit_received on mcp_private.audit_events(received_at);
create index audit_actor on mcp_private.audit_events(actor_ref,received_at);
grant usage on schema mcp_private to mcp_audit_writer;
grant insert(service,call_id,phase,occurred_at,trace_id,span_id,tool,actor_ref,confirmation_ref,outcome,duration_ms)
    on mcp_private.audit_events to mcp_audit_writer;

create table mcp_private.audit_workloads (
    service text not null check (service ~ '^[a-z][a-z0-9]{0,23}$' and service <> 'generic'),
    tool text not null check (tool ~ '^[a-z][a-z0-9_]{0,63}$'),
    primary key(service,tool)
);
revoke all on mcp_private.audit_workloads from public,anon,authenticated,mcp_audit_writer;
create function mcp_private.check_workload_audit() returns trigger
language plpgsql security definer set search_path=pg_catalog as $$
begin
    if new.service<>'generic' and not exists(
        select from mcp_private.audit_workloads w where (w.service,w.tool)=(new.service,new.tool)
    ) then raise exception 'unregistered audit workload' using errcode='42501'; end if;
    return new;
end $$;
revoke all on function mcp_private.check_workload_audit() from public;
create trigger check_workload before insert on mcp_private.audit_events
    for each row execute function mcp_private.check_workload_audit();
commit;
