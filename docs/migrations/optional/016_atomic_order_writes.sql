-- Optional after 009 and 010. Application writes remain disabled until separately approved.
-- The signed, one-use confirmation identifies one operation. Do not auto-reissue on timeout.
begin;
create table mcp_private.order_operations (
    operation_id text primary key check (operation_id ~ '^[0-9A-F]{64}$'),
    actor uuid not null,
    issuer text not null,
    tenant text,
    tool text not null check (tool in ('insert_orders','update_orders','delete_orders')),
    arguments_hash bytea not null,
    order_id uuid not null,
    committed_at timestamptz not null default clock_timestamp()
);
revoke all on mcp_private.order_operations from public,anon,authenticated,mcp_gateway,mcp_readonly;
alter table mcp_private.order_operations enable row level security;
grant insert on mcp_private.order_operations to authenticated;
create policy operation_actor on mcp_private.order_operations for insert to authenticated
    with check (session_user='mcp_gateway' and actor=auth.uid() and issuer=auth.jwt()->>'iss'
        and tenant is not distinct from nullif(auth.jwt()->>'tenant_id',''));

-- Only used as a short-lived concurrency token during an MRTR confirmation.
create function public.mcp_order_revision(p_id uuid) returns jsonb
language sql stable security invoker set search_path=pg_catalog as $$
    select jsonb_build_object('revision',xmin::text)
    from public.orders where id=p_id and session_user='mcp_gateway'
        and mcp_private.permitted(array['writer'])
$$;
revoke all on function public.mcp_order_revision(uuid) from public,anon;
grant execute on function public.mcp_order_revision(uuid) to authenticated;

-- INVOKER preserves RLS, tool_roles, row ownership and the live allowlist for all three verbs.
create function public.mcp_apply_order(p_nonce text,p_tool text,p_args text,p_revision text)
returns jsonb language plpgsql volatile security invoker set search_path = pg_catalog as $$
declare
    a jsonb := jsonb_strip_nulls(p_args::jsonb);
    subject uuid := auth.uid();
    tenant text := nullif(auth.jwt()->>'tenant_id','');
    op text := upper(encode(sha256(convert_to(p_nonce,'UTF8')),'hex'));
    target uuid := (a->>'id')::uuid;
    changed public.orders%rowtype;
    result text;
begin
    if session_user <> 'mcp_gateway' or subject is null or jsonb_typeof(a) is distinct from 'object'
        or a - array['id','status','amount','user_id','tenant_id','created_at'] <> '{}'::jsonb
        or (a ? 'user_id' and (a->>'user_id')::uuid is distinct from subject)
        or (a ? 'tenant_id' and (a->>'tenant_id') is distinct from tenant)
        or not mcp_private.permitted(array['writer']) then
        raise exception 'invalid operation context' using errcode='42501';
    end if;
    if not public.mcp_consume_confirmation(p_nonce) then
        raise exception 'confirmation already consumed';
    end if;
    case p_tool
    when 'insert_orders' then
        insert into public.orders(id,user_id,tenant_id,status,amount,created_at)
        values(coalesce(target,gen_random_uuid()),subject,tenant,coalesce(a->>'status','created'),
               coalesce((a->>'amount')::numeric,0),coalesce((a->>'created_at')::timestamptz,now()))
        returning * into strict changed;
        result := 'inserted';
    when 'update_orders' then
        update public.orders set status=coalesce(a->>'status',status),
            amount=coalesce((a->>'amount')::numeric,amount),
            created_at=coalesce((a->>'created_at')::timestamptz,created_at)
        where id=target and xmin::text=p_revision returning * into strict changed;
        result := 'updated';
    when 'delete_orders' then
        delete from public.orders where id=target and xmin::text=p_revision returning * into strict changed;
        result := 'deleted';
    else raise exception 'unsupported operation';
    end case;
    insert into mcp_private.order_operations(operation_id,actor,issuer,tenant,tool,arguments_hash,order_id)
      values(op,subject,auth.jwt()->>'iss',tenant,p_tool,sha256(convert_to(a::text,'UTF8')),changed.id);
    return jsonb_build_object('operationId',op,result,jsonb_build_array(jsonb_build_object(
        'id',changed.id,'user_id',changed.user_id,'tenant_id',changed.tenant_id,
        'status',changed.status,'amount',changed.amount,'created_at',changed.created_at))) ||
        case when result='deleted' then '{"deletedCount":1}'::jsonb else '{}'::jsonb end;
end $$;
revoke all on function public.mcp_apply_order(text,text,text,text) from public,anon;
grant execute on function public.mcp_apply_order(text,text,text,text) to authenticated;
notify pgrst, 'reload schema';
commit;
