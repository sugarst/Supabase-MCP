-- After 015. Only a trusted runtime can attest to fresh proof of both accounts.
begin;
alter table mcp_identity.bindings add column suspended boolean not null default false;
alter table mcp_identity.sessions add column refresh_started timestamptz;
create table mcp_identity.binding_events (
    id bigint generated always as identity primary key,
    binding uuid not null, event text not null check(event in ('suspended','reverified','unlink','refresh_abandoned')),
    at_time timestamptz not null default clock_timestamp()
);
revoke all on mcp_identity.binding_events from public,anon,authenticated;
grant select on mcp_identity.binding_events to mcp_audit_reader;
alter function mcp_identity.apply(text,jsonb) rename to apply_v1;
revoke all on function mcp_identity.apply_v1(text,jsonb) from mcp_delegation_runtime;
create function mcp_identity.apply(op text, p jsonb) returns jsonb
language plpgsql security definer set search_path=pg_catalog,mcp_identity,pg_temp as $$
declare
    b bindings%rowtype;
    result jsonb;
begin
    if op='keys' then
        return to_jsonb(not exists (
            select from credentials c join sessions s on c.session_id=s.id
            where least(s.expires,s.idle_until)>clock_timestamp()
              and not ((p->'ids') ? split_part(c.sealed,'.',1))
        ));
    end if;
    if op='link' then
        select * into b from bindings where principal=p->>'principal' for update;
        if found and (b.suspended or b.actor<>p->>'actor') then
            if b.account<>p->>'account' or p->'reverify' is distinct from 'true'::jsonb then
                return null;
            end if;
            -- Never transfer an account to another principal. Replace the immutable binding version.
            delete from bindings where id=b.id;
            insert into binding_events(binding,event) values(b.id,'reverified');
            result:=apply_v1(op,p);
            if result is distinct from 'true'::jsonb then raise exception 'reverification conflict'; end if;
            return result;
        end if;
    elsif op in ('suspend','unlink','abandon') then
        select x.* into b from bindings x join sessions s on s.binding=x.id
          where x.principal=p->>'principal' and s.login=p->>'login' for update of x;
        if not found then return null; end if;
        if op='suspend' then
            if not exists(select from sessions where binding=b.id and id=(p->>'id')::uuid
                and login=p->>'login') then return null; end if;
            update bindings set suspended=true where id=b.id;
            delete from sessions where binding=b.id;
            insert into binding_events(binding,event) values(b.id,'suspended');
            return 'true';
        elsif op='abandon' then
            delete from sessions where binding=b.id and id=(p->>'id')::uuid and login=p->>'login'
                and refreshing is not null and refresh_started<clock_timestamp()-interval '30 seconds';
            if not found then return null; end if;
            insert into binding_events(binding,event) values(b.id,'refresh_abandoned');
            return 'true';
        end if;
    end if;
    result:=apply_v1(op,p);
    if result='true'::jsonb then
        if op='unlink' then insert into binding_events(binding,event) values(b.id,'unlink');
        elsif op='claim' then update sessions set refresh_started=clock_timestamp() where id=(p->>'id')::uuid;
        elsif op='rotate' then update sessions set refresh_started=null where id=(p->>'id')::uuid;
        end if;
    end if;
    return result;
end $$;
revoke all on function mcp_identity.apply(text,jsonb) from public,anon,authenticated;
grant execute on function mcp_identity.apply(text,jsonb) to mcp_delegation_runtime;
commit;
