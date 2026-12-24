begin;
create table mcp_identity.sessions (
    id uuid primary key,
    binding uuid not null references mcp_identity.bindings on delete cascade,
    login text unique not null,
    expires timestamptz not null,
    idle_until timestamptz not null,
    idle_seconds integer not null check (idle_seconds between 1 and 28800),
    refreshing uuid
);
create index on mcp_identity.sessions(binding);
create index on mcp_identity.sessions(least(expires,idle_until));
create table mcp_identity.credentials (
    session_id uuid primary key references mcp_identity.sessions on delete cascade,
    sealed text not null,
    generation bigint not null default 0
);
revoke all on mcp_identity.sessions,mcp_identity.credentials from public,anon,authenticated;
commit;
