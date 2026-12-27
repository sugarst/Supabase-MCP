-- Optional after 016. No direct table grants. A missing receipt does not prove a rollback.
begin;
create function public.mcp_order_receipt(p_operation_id text) returns jsonb
language sql stable security definer set search_path=pg_catalog as $$
    select coalesce((
        select jsonb_build_object('operationId',operation_id,'status','committed',
            'tool',tool,'orderId',order_id,'committedAt',committed_at)
        from mcp_private.order_operations
        where session_user='mcp_gateway' and operation_id=p_operation_id and actor=auth.uid()
          and issuer=auth.jwt()->>'iss' and tenant is not distinct from nullif(auth.jwt()->>'tenant_id','')
          and mcp_private.permitted(array['writer'])
          and exists (select from public.mcp_exposed_tables where schema_name='public'
                      and table_name='orders' and exposed and allow_write)
    ),jsonb_build_object('status','unknown'))
$$;
revoke all on function public.mcp_order_receipt(text) from public,anon;
grant execute on function public.mcp_order_receipt(text) to authenticated;
notify pgrst, 'reload schema';
commit;
