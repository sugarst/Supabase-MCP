-- No table privileges for the runtime. Binding / session UUIDs are immutable versions.
begin;
create or replace function mcp_identity.apply(op text, p jsonb) returns jsonb
language plpgsql security definer set search_path = pg_catalog, mcp_identity, pg_temp as $$
declare
    b bindings%rowtype;
    s sessions%rowtype;
    g grants%rowtype;
    now_at timestamptz;
    boundary bigint;
    -- Reads use a single MVCC snapshot. Mutations serialize on the binding first.
begin
    if op = 'link' then
        insert into bindings(principal,account,actor)
            values(p->>'principal',p->>'account',p->>'actor') on conflict do nothing;
        select * into b from bindings where principal=p->>'principal' and account=p->>'account'
            and actor=p->>'actor' for update;
        if not found then return null; end if;
        now_at := clock_timestamp();
        delete from sessions where binding=b.id and least(expires,idle_until)<=now_at;
        if (select count(*) from sessions where binding=b.id)>=16 then return null; end if;
        insert into sessions(id,binding,login,expires,idle_until,idle_seconds)
            values((p->>'id')::uuid,b.id,p->>'login',
                least(now_at+interval '8 hours',to_timestamp((p->>'until')::bigint)),
                now_at+make_interval(secs=>(p->>'idle')::int),(p->>'idle')::int)
            on conflict do nothing;
        if not found then return null; end if;
        insert into credentials(session_id,sealed) values((p->>'id')::uuid,p->>'sealed');
        return 'true';
    end if;
    if op='quota' then
        boundary := floor(extract(epoch from clock_timestamp())/60);
        insert into quotas(actor,minute,hits) values(p->>'actor',boundary,1)
        on conflict(actor) do update set minute=boundary,
           hits=case when quotas.minute=boundary then quotas.hits+1 else 1 end
           where quotas.minute<>boundary or quotas.hits<(p->>'limit')::int;
        return to_jsonb(found);
    end if;
    if op='peek' then
        select * into g from grants where digest=p->>'digest' and consumed_at is null and expires>clock_timestamp();
        if not found then return null; end if;
        return jsonb_build_object('sealed',g.sealed,'id',g.session_id);
    end if;
    if op='session' then
        return (select jsonb_build_object('id',y.id,'actor',x.actor,'sealed',z.sealed,
            'generation',z.generation,'busy',y.refreshing is not null,
            'until',floor(extract(epoch from y.expires))::bigint)
            from bindings x join sessions y on x.id=y.binding join credentials z on z.session_id=y.id
            where y.login=p->>'login' and x.principal=p->>'principal'
              and least(y.expires,y.idle_until)>clock_timestamp());
    end if;
    if op='live' then
        return to_jsonb(exists(select from bindings x join sessions y on x.id=y.binding
            join credentials z on z.session_id=y.id and z.generation=(p->>'generation')::bigint
            join grants a on a.session_id=y.id where x.principal=p->>'principal'
            and y.login=p->>'login' and y.id=(p->>'id')::uuid and y.refreshing is null
            and a.digest=p->>'digest' and (a.consumed_at is not null)=(p->>'call')::boolean
            and least(a.expires,y.expires,y.idle_until)>clock_timestamp()));
    end if;
    -- Always lock the binding before its session. Unlink cascades to every grant.
    select x.* into b from bindings x join sessions y on x.id=y.binding
        where y.login=p->>'login' and x.principal=p->>'principal' for update of x;
    if not found then return null; end if;
    if op='unlink' then
        if not exists(select from sessions where binding=b.id and login=p->>'login'
                and least(expires,idle_until)>clock_timestamp()) then return null; end if;
        delete from bindings where id=b.id;
        return 'true';
    end if;
    select * into s from sessions where login=p->>'login' and binding=b.id for update;
    now_at := clock_timestamp();
    if not found or least(s.expires,s.idle_until)<=now_at
        or s.id is distinct from (p->>'id')::uuid then return null; end if;
    if op='logout' then
        delete from sessions where id=s.id;
    elsif op='claim' then
        if s.refreshing is not null or not exists(select from credentials where session_id=s.id
            and generation=(p->>'generation')::bigint) then return null; end if;
        -- An ambiguous refresh cannot be retried. Reauthenticate if the owner dies.
        update sessions set refreshing=(p->>'lease')::uuid where id=s.id;
    elsif op='rotate' then
        if s.refreshing is null or s.refreshing is distinct from (p->>'lease')::uuid then return null; end if;
        update credentials set sealed=p->>'sealed',generation=generation+1
            where session_id=s.id and generation=(p->>'generation')::bigint;
        if not found then return null; end if;
        update sessions set refreshing=null where id=s.id;
    elsif op='issue' then
        if s.refreshing is not null or (select count(*) from grants where session_id=s.id
             and expires>now_at and consumed_at is null)>=256 then return null; end if;
        insert into grants(digest,session_id,expires,sealed) values(p->>'digest',s.id,
            least(now_at+interval '60 seconds',s.expires,to_timestamp((p->>'until')::bigint)),p->>'sealed')
            on conflict do nothing;
        if not found then return null; end if;
        update sessions set idle_until=now_at+make_interval(secs=>idle_seconds) where id=s.id;
    elsif op='consume' then
        update grants set consumed_at=now_at where digest=p->>'digest' and session_id=s.id
          and consumed_at is null and expires>now_at;
        if not found then return null; end if;
    else
        raise exception 'unsupported operation';
    end if;
    return 'true';
end $$;
revoke all on function mcp_identity.apply(text,jsonb) from public,anon,authenticated;
grant execute on function mcp_identity.apply(text,jsonb) to mcp_delegation_runtime;

create or replace function mcp_identity.cleanup() returns void language plpgsql security definer
set search_path=pg_catalog,mcp_identity,pg_temp as $$
begin
    delete from sessions where id in (select id from sessions where least(expires,idle_until)<=now() limit 500 for update skip locked);
    delete from grants where digest in (select digest from grants where expires<=now() limit 5000 for update skip locked);
    delete from quotas where minute<floor(extract(epoch from now())/60)-2;
end $$;
revoke all on function mcp_identity.cleanup() from public,anon,authenticated;
grant execute on function mcp_identity.cleanup() to mcp_delegation_maintenance;
commit;
