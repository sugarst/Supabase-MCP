begin;
alter table mcp_identity.guard_policy add column pat_enabled boolean not null default false,
    add constraint pat_requires_guard check (not pat_enabled or required);
alter table mcp_identity.personal_authorizations
    add column environment text, add column policy text, add column permitted jsonb,
    add column interrupted boolean not null default false;
create table mcp_identity.personal_refresh (
    authorization_id uuid references mcp_identity.personal_authorizations on delete cascade,
    provider text check (provider in ('keycloak','supabase')),
    generation bigint not null default 0,
    lease uuid, started timestamptz,
    primary key(authorization_id,provider), check ((lease is null)=(started is null))
);
create table mcp_identity.personal_tokens (
    id uuid primary key,
    authorization_id uuid not null references mcp_identity.personal_authorizations on delete cascade,
    label text not null check (length(label) between 1 and 64),
    key_id text not null check (key_id ~ '^[0-9a-f]{64}$'),
    verifier text not null check (verifier ~ '^[0-9a-f]{64}$'),
    rights jsonb not null check (jsonb_typeof(rights)='array' and jsonb_array_length(rights) between 1 and 128),
    version integer not null check (version>0), expires timestamptz not null,
    created timestamptz not null default clock_timestamp(), last_used timestamptz
);
create index on mcp_identity.personal_tokens(authorization_id);
create index on mcp_identity.personal_tokens(expires);
create table mcp_identity.personal_sessions (
    token_id uuid primary key references mcp_identity.personal_tokens on delete cascade,
    session_id uuid unique not null references mcp_identity.sessions on delete cascade
);
create table mcp_identity.transport_links (
    handle text primary key check (handle ~ '^[0-9a-f]{64}$'),
    session_id uuid not null references mcp_identity.sessions on delete cascade,
    token_id uuid references mcp_identity.personal_tokens on delete cascade,
    context_hash text not null check (context_hash ~ '^[0-9a-f]{64}$'),
    protocol text not null check (protocol in ('2025-06-18','2025-11-25')),
    initialized boolean not null default false,
    created timestamptz not null default clock_timestamp(),
    idle_until timestamptz not null, expires timestamptz not null
);
create index on mcp_identity.transport_links(token_id);
create index on mcp_identity.transport_links(session_id);
create index on mcp_identity.transport_links((least(idle_until,expires)));
create table mcp_identity.personal_challenges (
    digest text primary key, session_id uuid not null references mcp_identity.sessions on delete cascade,
    sealed text not null, expires timestamptz not null
);
create table mcp_identity.personal_events (
    seq bigint generated always as identity primary key, principal text not null,
    token_id uuid, authorization_id uuid, action text not null, request_id uuid,
    occurred_at timestamptz not null default clock_timestamp(),
    unique(principal,request_id)
);
revoke all on mcp_identity.personal_refresh,mcp_identity.personal_tokens,mcp_identity.personal_sessions,
    mcp_identity.transport_links,mcp_identity.personal_challenges,mcp_identity.personal_events
    from public,anon,authenticated,mcp_delegation_runtime,mcp_identity_operator;
grant select on mcp_identity.personal_events to mcp_audit_reader;

-- Removing the consent, its binding or one token must also destroy all of that
-- token's short sessions, credentials and unconsumed tickets, including on FK cascade.
create function mcp_identity.retire_token() returns trigger
language plpgsql security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
begin
    delete from sessions where login='pat:'||old.id::text;
    return old;
end $$;
revoke all on function mcp_identity.retire_token() from public;
create trigger personal_retire before delete on mcp_identity.personal_tokens
    for each row execute function mcp_identity.retire_token();

create function mcp_identity.dispatch_personal(op text,p jsonb) returns jsonb
language plpgsql security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
declare
    subject text := p->>'principal';
    who text := p->>'login';
    b bindings%rowtype;
    a personal_authorizations%rowtype;
    t personal_tokens%rowtype;
    r personal_refresh%rowtype;
    tk uuid;
    sid uuid;
    deadline timestamptz;
    old_id uuid;
    gen integer := 1;
    value jsonb;
    moment timestamptz;
    app text := p->>'patEnvironment';
    audience text := p->>'resource';
    binding_session uuid;
    locked boolean;
    link transport_links%rowtype;
begin
    if op='keys' then
        if exists(select from personal_challenges where expires>clock_timestamp()
              and not (p->'ids' ? split_part(sealed,'.',1))) then return 'false'; end if;
        return dispatch_identity(op,p);
    end if;
    if op='pat_keys' then
        return to_jsonb(exists(select from guard_policy where required) and not exists(
            select from personal_tokens where expires>clock_timestamp() and not (p->'ids' ? key_id)));
    end if;
    if op in ('transport_open','transport_get','transport_check','transport_initialize','transport_drop') then
        if subject is null or who is null or p->>'id' is null then return null; end if;
        -- Serialize admission across the subject's logins, including concurrent PAT opens.
        if op='transport_open' then perform pg_advisory_xact_lock(hashtextextended(subject,24)); end if;
        value := dispatch_personal('authorized_session',p);
        sid := (p->>'id')::uuid;
        tk := (p->>'pat')::uuid;
        if (value->>'id')::uuid is distinct from sid then return null; end if;
        moment := clock_timestamp();
        if tk is not null and not exists(
            select from personal_sessions ps join personal_tokens pt on pt.id=ps.token_id
            join personal_authorizations pa on pa.id=pt.authorization_id
            where ps.session_id=sid and ps.token_id=tk and pt.verifier=p->>'verifier'
              and pa.environment=app and pa.resource=audience and pa.policy=p->>'policy'
              and least(pt.expires,pa.expires)>moment and not pa.interrupted
        ) then return null; end if;
        if op='transport_open' then
            select x.binding,least(x.expires,moment+interval '8 hours') into binding_session,deadline
                from sessions x where x.id=sid and least(x.expires,x.idle_until)>moment for update;
            if not found then return null; end if;
            delete from transport_links where session_id=sid and least(expires,idle_until)<=moment;
            if (select count(*) from transport_links l join sessions x on x.id=l.session_id
                where x.binding=binding_session and least(l.expires,l.idle_until,x.expires,x.idle_until)>moment)>=64
                or (select count(*) from transport_links where session_id=sid)>=16 then
                return to_jsonb('limit'::text);
            end if;
            insert into transport_links(handle,session_id,token_id,context_hash,protocol,idle_until,expires)
                values(p->>'handle',sid,tk,p->>'binding',p->>'version',moment+interval '30 minutes',deadline);
            return p->'version';
        end if;
        select * into link from transport_links where handle=p->>'handle' and session_id=sid
            and token_id is not distinct from tk and context_hash=p->>'binding' for update;
        if not found or least(link.expires,link.idle_until)<=clock_timestamp() then return null; end if;
        if link.protocol<>p->>'version' or (op in ('transport_get','transport_check') and not link.initialized)
            then return to_jsonb('invalid'::text); end if;
        if op='transport_drop' then
            delete from transport_links where handle=link.handle;
        elsif op<>'transport_check' then
            update transport_links set initialized=true,idle_until=moment+interval '30 minutes' where handle=link.handle;
        end if;
        return to_jsonb(link.protocol);
    end if;
    if not starts_with(op,'pat_') and not coalesce(starts_with(who,'pat:'),false) then
        return dispatch_identity(op,p);
    end if;
    if op='pat_lookup' then
        return (select jsonb_build_object('verifier',verifier,'keyId',key_id,'principal',x.principal)
            from personal_tokens y join personal_authorizations z on z.id=y.authorization_id
            join bindings x on x.id=z.binding_id
            where y.id=(p->>'pat')::uuid and z.environment=app and z.resource=audience
                and y.expires>clock_timestamp() and z.expires>clock_timestamp() and not z.interrupted);
    end if;
    if subject is null or subject !~ '^[0-9a-f]{64}$' then return null; end if;
    -- One short transaction at a time per subject. No external I/O inside a lease transaction.
    perform pg_advisory_xact_lock(hashtextextended(subject,24));
    select pat_enabled into locked from guard_policy where required for share;
    if not found or (not locked and op not in ('pat_revoke','pat_revoke_all','pat_list','pat_abort'))
        or exists(select from principal_access where principal=subject and blocked)
        or exists(select from read_revocations where principal=subject) then return null; end if;
    moment := clock_timestamp();
    select * into b from bindings where principal=subject and not suspended;
    if not found then return null; end if;

    if op in ('pat_begin','pat_finish','pat_consent','pat_mint','pat_replace','pat_revoke','pat_revoke_all','pat_list') then
        if who is null or starts_with(who,'pat:') then return null; end if;
        if op not in ('pat_revoke','pat_revoke_all','pat_list') then
            select id into binding_session from sessions where binding=b.id and login=who and
                id=(p->>'session')::uuid and least(expires,idle_until)>moment for update;
            if not found then return null; end if;
        end if;
        if op='pat_begin' then
            delete from personal_challenges where session_id=binding_session;
            insert into personal_challenges values(p->>'digest',binding_session,p->>'sealed',moment+interval '3 minutes');
            return 'true';
        elsif op='pat_finish' then
            delete from personal_challenges where digest=p->>'digest' and session_id=binding_session and expires>moment
                returning to_jsonb(sealed) into value;
            return value;
        elsif op='pat_consent' then
            if app is null or p->>'policy' is null or jsonb_typeof(p->'permitted') is distinct from 'array'
                or jsonb_array_length(p->'permitted')=0 then return null; end if;
            if dispatch_identity('authorize',p) is distinct from 'true'::jsonb then return null; end if;
            update personal_authorizations set environment=app,policy=p->>'policy',permitted=p->'permitted'
                where id=(p->>'id')::uuid and binding_id=b.id returning * into strict a;
            insert into personal_refresh(authorization_id,provider) values(a.id,'supabase');
            if a.keycloak_sealed is not null then
                insert into personal_refresh(authorization_id,provider) values(a.id,'keycloak');
            end if;
            insert into personal_events(principal,authorization_id,action) values(subject,a.id,'consent');
            return 'true';
        end if;
        select * into a from personal_authorizations
            where binding_id=b.id and resource=audience and environment=app for update;
        if not found then
            if op='pat_list' then return '[]'; end if;
            if op in ('pat_revoke','pat_revoke_all') then return 'true'; end if;
            return null;
        end if;
        if op='pat_list' then
            return (select coalesce(jsonb_agg(jsonb_build_object('id',id,'name',label,'version',version,
                'tools',rights,'expiresAt',expires,'lastUsed',last_used,'interrupted',a.interrupted)
                order by created),'[]') from personal_tokens where authorization_id=a.id and expires>moment);
        elsif op='pat_revoke_all' then
            insert into personal_events(principal,authorization_id,action) values(subject,a.id,'revoke_all');
            delete from personal_authorizations where id=a.id;
            return 'true';
        elsif op='pat_revoke' then
            delete from personal_tokens where id=(p->>'pat')::uuid and authorization_id=a.id returning id into tk;
            if found then insert into personal_events(principal,authorization_id,token_id,action)
                values(subject,a.id,tk,'revoke'); end if;
            return 'true';
        end if;
        if a.interrupted or a.expires<=moment or a.policy is distinct from p->>'policy'
            or p->>'request' is null then return null; end if;
        select token_id into tk from personal_events where principal=subject and request_id=(p->>'request')::uuid;
        if found then return to_jsonb(tk); end if;
        if op='pat_replace' then
            delete from personal_tokens where id=(p->>'previous')::uuid and version=(p->>'version')::int
                and authorization_id=a.id and expires>moment returning * into t;
            if not found then return null; end if;
            old_id := t.id;
            gen := t.version+1;
            deadline := t.expires;
        else
            if (select count(*) from personal_tokens where authorization_id=a.id and expires>moment)>=5
                or not (a.permitted @> (p->'rights')) then return null; end if;
            deadline := least(a.expires,moment+make_interval(days=>(p->>'days')::int));
            if deadline<=moment or deadline>moment+interval '30 days' then return null; end if;
        end if;
        tk := (p->>'pat')::uuid;
        insert into personal_tokens(id,authorization_id,label,key_id,verifier,rights,version,expires)
            values(tk,a.id,coalesce(t.label,p->>'name'),p->>'keyId',p->>'verifier',coalesce(t.rights,p->'rights'),gen,deadline);
        insert into personal_events(principal,authorization_id,token_id,action,request_id)
            values(subject,a.id,tk,op,(p->>'request')::uuid);
        if old_id is not null then
            insert into personal_events(principal,authorization_id,token_id,action) values(subject,a.id,old_id,'retire');
        end if;
        return to_jsonb(tk);
    end if;

    tk := (p->>'pat')::uuid;
    if tk is null or who is distinct from 'pat:'||tk::text then return null; end if;
    select * into t from personal_tokens where id=tk and expires>moment;
    if not found then return null; end if;
    select * into a from personal_authorizations where id=t.authorization_id and binding_id=b.id
        and expires>moment and not interrupted;
    if not found then return null; end if;
    if op in ('issue','consume','live','authorized_session') then
        if not exists(select from personal_sessions where token_id=tk) or
            exists(select from personal_refresh where authorization_id=a.id and lease is not null) then return null; end if;
        return dispatch_identity(op,p);
    end if;
    if a.environment is distinct from app or a.resource is distinct from audience
        or a.policy is distinct from p->>'policy' or t.verifier is distinct from p->>'verifier' then return null; end if;
    if op='pat_suspend' then
        update personal_authorizations set interrupted=true where id=a.id;
        delete from sessions where binding=b.id and starts_with(login,'pat:');
        insert into personal_events(principal,authorization_id,token_id,action) values(subject,a.id,tk,'tenant_change');
        return 'true';
    end if;
    if op='pat_read' then
        if exists(select from personal_refresh where authorization_id=a.id and started<moment-interval '30 seconds') then
            update personal_authorizations set interrupted=true where id=a.id;
            delete from sessions where binding=b.id and starts_with(login,'pat:');
            insert into personal_events(principal,authorization_id,action) values(subject,a.id,'abandoned');
            return null;
        end if;
        return (select jsonb_build_object('authorization',a.id,'actor',b.actor,'rights',t.rights,
            'until',floor(extract(epoch from a.expires))::bigint,
            'expires',floor(extract(epoch from t.expires))::bigint,
            'keycloak',a.keycloak_sealed,'supabase',a.supabase_sealed,
            'sessionId',(select session_id from personal_sessions where token_id=tk),
            'kcGeneration',coalesce(kc.generation,0),'sbGeneration',sb.generation,
            'busy',kc.lease is not null or sb.lease is not null)
            from personal_refresh sb left join personal_refresh kc
                on kc.authorization_id=sb.authorization_id and kc.provider='keycloak'
            where sb.authorization_id=a.id and sb.provider='supabase'
                and (a.keycloak_sealed is null)=(kc.provider is null));
    end if;
    if op in ('pat_claim','pat_commit','pat_abort') then
        select * into r from personal_refresh where authorization_id=a.id and provider=p->>'provider' for update;
        if not found or (p->>'generation')::bigint is distinct from r.generation
            or p->>'lease' is null then return null; end if;
        if op='pat_claim' then
            if exists(select from personal_refresh where authorization_id=a.id and lease is not null) then return null; end if;
            update personal_refresh set lease=(p->>'lease')::uuid, started=moment
                where authorization_id=a.id and provider=r.provider;
            return 'true';
        end if;
        if r.lease is distinct from (p->>'lease')::uuid then return null; end if;
        if op='pat_commit' and r.started>moment-interval '30 seconds' then
            update personal_authorizations set
                keycloak_sealed=case when r.provider='keycloak' then p->>'sealed' else keycloak_sealed end,
                supabase_sealed=case when r.provider='supabase' then p->>'sealed' else supabase_sealed end
                where id=a.id;
            update personal_refresh set generation=generation+1,lease=null,started=null
                where authorization_id=a.id and provider=r.provider;
        else
            update personal_authorizations set interrupted=true where id=a.id;
            op := 'pat_abort';
        end if;
        -- A successful refresh invalidates all outstanding grants and the old sealed
        -- credentials. Keep the original session (and its absolute deadline). It cannot
        -- authorize anything until pat_open supplies the newly verified generation.
        if op='pat_commit' then
            delete from grants where session_id in (select s.session_id from personal_sessions s
                join personal_tokens x on x.id=s.token_id where x.authorization_id=a.id);
            delete from credentials where session_id in (select s.session_id from personal_sessions s
                join personal_tokens x on x.id=s.token_id where x.authorization_id=a.id);
        else
            delete from sessions where id in (select session_id from personal_sessions s
                join personal_tokens x on x.id=s.token_id where x.authorization_id=a.id);
        end if;
        insert into personal_events(principal,authorization_id,token_id,action)
            values(subject,a.id,tk,op||'_'||r.provider);
        return to_jsonb(op='pat_commit');
    end if;
    if op='pat_open' then
        if (a.keycloak_sealed is not null and not exists(select from personal_refresh where authorization_id=a.id and provider='keycloak'
            and generation=(p->>'kcGeneration')::bigint and lease is null))
            or not exists(select from personal_refresh where authorization_id=a.id and provider='supabase'
            and generation=(p->>'sbGeneration')::bigint and lease is null) then return null; end if;
        delete from sessions where binding=b.id and least(expires,idle_until)<=moment;
        select session_id into sid from personal_sessions where token_id=tk;
        if not found then
            if p->>'existingSession' is not null or (select count(*) from sessions where binding=b.id)>=16
                then return null; end if;
            sid := (p->>'id')::uuid;
            insert into sessions(id,binding,login,expires,idle_until,idle_seconds)
                values(sid,b.id,who,least(t.expires,a.expires,moment+interval '8 hours'),moment+interval '30 minutes',1800);
            insert into personal_sessions values(tk,sid);
        elsif sid is distinct from (p->>'id')::uuid then
            return null;
        end if;
        insert into credentials(session_id,sealed,generation)
            values(sid,p->>'sealed',(p->>'kcGeneration')::bigint+(p->>'sbGeneration')::bigint)
            on conflict (session_id) do nothing;
        update personal_tokens set last_used=moment where id=tk;
        return dispatch_identity('authorized_session',p);
    end if;
    return null;
end $$;
revoke all on function mcp_identity.dispatch_personal(text,jsonb) from public,anon,authenticated;
create function mcp_identity.expire_tokens() returns void language plpgsql security definer
set search_path=pg_catalog,mcp_identity,pg_temp as $$
begin
    perform expire_access();
    delete from personal_challenges where digest in
        (select digest from personal_challenges where expires<=now() limit 500 for update skip locked);
    delete from transport_links where handle in
        (select handle from transport_links where least(idle_until,expires)<=now() limit 500 for update skip locked);
    delete from personal_tokens where id in
        (select id from personal_tokens where expires<=now() limit 500 for update skip locked);
end $$;
revoke all on function mcp_identity.expire_tokens() from public,anon,authenticated;
commit;
