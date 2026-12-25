-- Forward-only after 022. No existing release, block or business permission is inferred.
begin;
create role mcp_catalog_publisher nologin noinherit;
create role mcp_catalog_operator nologin noinherit;
grant usage on schema mcp_private to mcp_catalog_publisher,mcp_catalog_operator;

create table mcp_private.catalog_releases (
    environment text not null check (environment ~ '^[a-z][a-z0-9-]{0,47}$'),
    release_id text not null check (release_id ~ '^[a-zA-Z0-9][a-zA-Z0-9._-]{0,111}$'),
    previous_id text,
    revision integer not null check (revision>0),
    manifest_sha256 text not null check (manifest_sha256 ~ '^[a-f0-9]{64}$'),
    plan_sha256 text not null check (plan_sha256 ~ '^[a-f0-9]{64}$'),
    policy_sha256 text not null check (policy_sha256 ~ '^[a-f0-9]{64}$'),
    generic_sha256 text not null check (generic_sha256 ~ '^[a-f0-9]{64}$'),
    source_commit text not null check (source_commit ~ '^[a-f0-9]{40}$'),
    business_approval text not null check (business_approval ~ '^[a-zA-Z0-9._/-]{1,96}$'),
    data_approval text not null check (data_approval ~ '^[a-zA-Z0-9._/-]{1,96}$'),
    visibility jsonb not null,
    check (business_approval<>data_approval),
    activated_at timestamptz not null default clock_timestamp(),
    activated_by name not null default session_user,
    retired_at timestamptz,
    primary key(environment,release_id),
    unique(environment,revision), unique(environment,policy_sha256), unique(environment,manifest_sha256),
    foreign key(environment,previous_id) references mcp_private.catalog_releases(environment,release_id)
);
create unique index catalog_one_active on mcp_private.catalog_releases(environment) where retired_at is null;
-- An environment-wide generation deliberately invalidates outstanding grants on *any* change.
create table mcp_private.catalog_heads (
    environment text primary key,
    release_id text,
    epoch bigint not null default 0 check (epoch>=0),
    foreign key(environment,release_id) references mcp_private.catalog_releases(environment,release_id)
);
create table mcp_private.catalog_blocks (
    environment text references mcp_private.catalog_heads(environment),
    epoch bigint not null,
    kind text not null,
    target text not null,
    blocked boolean not null,
    reason_ref text not null check (reason_ref ~ '^[a-zA-Z0-9._/-]{1,96}$'),
    changed_at timestamptz not null default clock_timestamp(),
    changed_by name not null default session_user,
    primary key(environment,epoch),
    check (case kind
      when 'service' then target ~ '^[a-z][a-z0-9]{0,23}$'
      when 'tool' then target ~ '^[a-z][a-z0-9]{0,23}__[a-z][a-z0-9_]{0,63}$'
      when 'resource' then target ~ '^public\.[a-z][a-z0-9_]{0,62}$'
      when 'subject' then target ~ '^[0-9a-f]{64}$'
      else false end)
);
create index catalog_latest_block on mcp_private.catalog_blocks(environment,kind,target,epoch desc);
revoke all on mcp_private.catalog_releases,mcp_private.catalog_heads,mcp_private.catalog_blocks
    from public,anon,authenticated,mcp_delegation_runtime,mcp_readonly,mcp_gateway,mcp_catalog_publisher,mcp_catalog_operator;
grant select on mcp_private.catalog_releases,mcp_private.catalog_heads,mcp_private.catalog_blocks
    to mcp_audit_reader,mcp_catalog_publisher,mcp_catalog_operator;

-- A reviewed change is a compare-and-swap, including optional per-table visibility transitions.
-- Rollback is a new revision with a fresh policy digest. Never replay old approvals.
create function mcp_private.publish_catalog(p jsonb) returns bigint
language plpgsql security definer set search_path=pg_catalog,mcp_private,pg_temp as $$
declare
    env text := p->>'environment';
    prior text;
    change record;
    generation bigint;
begin
    if not p ? 'previousManifestSha256' or not p ? 'previousId' or jsonb_typeof(p->'visibility') is distinct from 'object'
        or (p->>'releaseId') not like ('%-r'||(p->>'revision')) then
        raise exception 'Invalid release record';
    end if;
    insert into catalog_heads(environment) values(env) on conflict do nothing;
    select release_id into prior from catalog_heads where environment=env for update;
    if (select manifest_sha256 from catalog_releases where environment=env and release_id=prior)
        is distinct from (p->>'previousManifestSha256') or prior is distinct from (p->>'previousId') or exists (
        select from catalog_releases where environment=env and revision>=(p->>'revision')::integer
    ) then raise exception 'Stale catalog release'; end if;
    for change in select * from jsonb_each(p->'visibility') order by key loop
        if change.key !~ '^[a-z][a-z0-9_]{0,62}$' or jsonb_typeof(change.value)<>'boolean' then
            raise exception 'Invalid visibility transition';
        end if;
        update public.mcp_exposed_tables set exposed=change.value::boolean
            where schema_name='public' and table_name=change.key and exposed<>change.value::boolean
              and not allow_write;
        if not found then raise exception 'Unexpected resource state'; end if;
    end loop;
    update catalog_releases set retired_at=clock_timestamp() where environment=env and release_id=prior;
    insert into catalog_releases(environment,release_id,previous_id,revision,manifest_sha256,plan_sha256,policy_sha256,
        generic_sha256,source_commit,business_approval,data_approval,visibility)
    values(env,p->>'releaseId',prior,(p->>'revision')::integer,p->>'manifestSha256',p->>'planSha256',p->>'policySha256',
        p->>'genericSha256',p->>'sourceCommit',p->>'businessApproval',p->>'dataApproval',p->'visibility');
    update catalog_heads set release_id=p->>'releaseId',epoch=epoch+1 where environment=env returning epoch into generation;
    return generation;
end $$;

create function mcp_private.set_catalog_block(env text,scope text,item text,deny boolean,reason text,expected bigint)
returns bigint language plpgsql security definer set search_path=pg_catalog,mcp_private,pg_temp as $$
declare generation bigint;
begin
    update catalog_heads set epoch=epoch+1 where environment=env and epoch=expected and release_id is not null
        returning epoch into generation;
    if not found then raise exception 'Stale catalog generation'; end if;
    if coalesce((select blocked from catalog_blocks where environment=env and kind=scope and target=item
        order by epoch desc limit 1),false)=deny then raise exception 'Unchanged block'; end if;
    insert into catalog_blocks(environment,epoch,kind,target,blocked,reason_ref)
        values(env,generation,scope,item,deny,reason);
    return generation;
end $$;

-- Do not disclose other subjects, change tickets or table contents to the two runtime roles.
create function mcp_private.catalog_state(env text,policy text,projection text,subject_hash text) returns jsonb
language sql stable security definer set search_path=pg_catalog,mcp_private,pg_temp as $$
    select jsonb_build_object('epoch',h.epoch,'denied',coalesce((
        select jsonb_agg(case when kind='subject' then 'subject' else kind||':'||target end order by kind,target)
        from (select distinct on (kind,target) kind,target,blocked from catalog_blocks
              where environment=env and (kind<>'subject' or target=subject_hash)
              order by kind,target,epoch desc) latest where blocked
    ),'[]'::jsonb))
    from catalog_heads h join catalog_releases r using(environment,release_id)
    where h.environment=env and r.policy_sha256=policy and r.generic_sha256=projection
        and r.retired_at is null and subject_hash ~ '^[0-9a-f]{64}$'
$$;
revoke all on function mcp_private.publish_catalog(jsonb),mcp_private.set_catalog_block(text,text,text,boolean,text,bigint),
    mcp_private.catalog_state(text,text,text,text) from public,anon,authenticated;
grant execute on function mcp_private.publish_catalog(jsonb) to mcp_catalog_publisher;
grant execute on function mcp_private.set_catalog_block(text,text,text,boolean,text,bigint) to mcp_catalog_operator;
grant execute on function mcp_private.catalog_state(text,text,text,text) to mcp_readonly;

alter table mcp_identity.grants add column catalog_environment text, add column catalog_epoch bigint;
alter function mcp_identity.apply(text,jsonb) rename to apply_v3;
revoke all on function mcp_identity.apply_v3(text,jsonb) from mcp_delegation_runtime,public,anon,authenticated;
create function mcp_identity.apply(op text,p jsonb) returns jsonb
language plpgsql security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
declare
    env text := p->>'environment';
    generation bigint;
    result jsonb;
begin
    if op='catalog' then
        return mcp_private.catalog_state(env,p->>'policy',p->>'projection',p->>'subject');
    end if;
    if op in ('issue','consume','live') then
        if env is not null then
            -- Serializes with block/unblock and activation, through the actual one-use UPDATE.
            select h.epoch into generation from mcp_private.catalog_heads h
              join mcp_private.catalog_releases r using(environment,release_id)
              where h.environment=env and r.policy_sha256=p->>'policy'
                and h.epoch=(p->>'epoch')::bigint for share of h;
            if not found or (op<>'issue' and not exists (
                select from grants where digest=p->>'digest' and catalog_environment=env and catalog_epoch=generation
            )) then return null; end if;
        elsif exists(select from mcp_private.catalog_heads where release_id is not null) then
            -- No unversioned issuer or redeemer after the first activation in this identity store.
            return null;
        end if;
    end if;
    result := apply_v3(op,p);
    if op='issue' and generation is not null and result='true'::jsonb then
        update grants set catalog_environment=env,catalog_epoch=generation where digest=p->>'digest';
        if not found then raise exception 'Missing grant'; end if;
    end if;
    return result;
end $$;
revoke all on function mcp_identity.apply(text,jsonb) from public,anon,authenticated;
grant execute on function mcp_identity.apply(text,jsonb) to mcp_delegation_runtime;
commit;
