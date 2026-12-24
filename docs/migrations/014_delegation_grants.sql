begin;
create table mcp_identity.grants (
    digest text primary key,
    session_id uuid not null references mcp_identity.sessions on delete cascade,
    expires timestamptz not null,
    sealed text not null,
    consumed_at timestamptz
);
create index on mcp_identity.grants(session_id);
create index on mcp_identity.grants(expires);
create table mcp_identity.quotas (
    actor text primary key, minute bigint not null, hits int not null
);
revoke all on mcp_identity.grants,mcp_identity.quotas from public,anon,authenticated;
commit;
