-- After 018. Preserve registrations and audit history while allowing multiple
-- independently approved tools per service. The insert trigger checks both fields.
begin;
alter table mcp_private.audit_workloads drop constraint audit_workloads_pkey,
    add primary key(service,tool);
-- 010 had a second, anonymous Order-only constraint on both tables.
-- 018 already restricts every workload to result events with no confirmation.
alter table mcp_private.audit_events drop constraint audit_events_check;
alter table mcp_private.audit_archive drop constraint audit_events_check;
commit;
