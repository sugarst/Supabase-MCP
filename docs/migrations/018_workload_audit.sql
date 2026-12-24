-- Keep historical audit rows readable even after a workload is retired.
begin;
create table mcp_private.audit_workloads (
    service text primary key check (service ~ '^[a-z][a-z0-9]{0,23}$' and service <> 'generic'),
    tool text not null check (tool ~ '^[a-z][a-z0-9_]{0,63}$')
);
revoke all on mcp_private.audit_workloads from public,anon,authenticated,mcp_audit_writer;
insert into mcp_private.audit_workloads values ('order','check_order');
alter table mcp_private.audit_events drop constraint audit_events_service_check,
    add constraint audit_service check (service='generic' or
        (service ~ '^[a-z][a-z0-9]{0,23}$' and phase='result' and confirmation_ref is null));
alter table mcp_private.audit_archive drop constraint audit_events_service_check,
    add constraint audit_service check (service='generic' or
        (service ~ '^[a-z][a-z0-9]{0,23}$' and phase='result' and confirmation_ref is null));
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
