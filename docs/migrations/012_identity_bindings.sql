-- Run as a trusted migration owner, separate from application logins.
begin;
create schema mcp_identity;
revoke all on schema mcp_identity from public;
create role mcp_delegation_runtime nologin;
create role mcp_delegation_maintenance nologin;
grant usage on schema mcp_identity to mcp_delegation_runtime, mcp_delegation_maintenance;

-- Keys are domain-separated hashes. A tenant change must never create a second mapping.
create table mcp_identity.bindings (
    id uuid primary key default gen_random_uuid(),
    principal text not null unique,
    account text not null unique,
    actor text not null,
    linked_at timestamptz not null default clock_timestamp()
);
revoke all on mcp_identity.bindings from public, anon, authenticated;
commit;
