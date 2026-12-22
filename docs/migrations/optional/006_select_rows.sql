-- Optional after 005. The registry stays inaccessible to authenticated.
begin;
create schema if not exists mcp_private;
revoke all on schema mcp_private from public, anon, authenticated;
grant usage on schema mcp_private to authenticated;

create or replace function mcp_private.exposed(p_table text, p_write boolean)
returns boolean language sql stable security definer set search_path = pg_catalog as $$
    select exists (
        select from public.mcp_exposed_tables e
        join pg_namespace n on n.nspname = e.schema_name
        join pg_class c on c.relnamespace = n.oid and c.relname = e.table_name
        where e.schema_name = 'public' and e.table_name = p_table
          and e.table_name <> 'mcp_exposed_tables' and e.exposed
          and (not p_write or e.allow_write)
          and c.relkind in ('r','p') and c.relrowsecurity
    )
$$;
revoke all on function mcp_private.exposed(text,boolean) from public, anon;
grant execute on function mcp_private.exposed(text,boolean) to authenticated;

-- PostgREST hoists statement_timeout to the transaction before executing the RPC.
-- Only identifiers resolved against the catalog and fixed operators become SQL syntax.
create or replace function public.mcp_select_rows(p_spec jsonb)
returns jsonb language plpgsql stable security invoker
set search_path = pg_catalog set statement_timeout = '5s' as $$
declare
    tab text := p_spec->>'table';
    max_rows integer := (p_spec->>'limit')::integer;
    allowed text[];
    col text;
    op text;
    item jsonb;
    projection text;
    predicates text := '';
    ordering text;
    result jsonb;
begin
    if current_user <> 'authenticated' or not mcp_private.exposed(tab, false)
       or max_rows is null or max_rows not between 1 and 10000
       or octet_length(p_spec::text) > 65536
       or jsonb_array_length(p_spec->'filters') > 16 or jsonb_array_length(p_spec->'order') > 8 then
        raise exception 'invalid table or query limits' using errcode = '42501';
    end if;
    select array_agg(a.attname::text) into allowed
      from pg_attribute a
      where a.attrelid = format('public.%I', tab)::regclass and a.attnum > 0 and not a.attisdropped
        and has_column_privilege(a.attrelid, a.attnum, 'SELECT');
    if allowed is null then raise exception 'no selectable columns'; end if;
    for col in select jsonb_array_elements_text(p_spec->'columns') loop
        if col is null or not col = any(allowed) then raise exception 'invalid selection'; end if;
        projection := concat_ws(', ', projection, format('t.%I', col));
    end loop;
    if projection is null then raise exception 'empty projection'; end if;
    if p_spec->'count' = 'true'::jsonb then projection := 'count(*) as count'; end if;
    for item in select jsonb_array_elements(p_spec->'filters') loop
        col := item->>'column';
        op := item->>'op';
        if col is null or not col = any(allowed) or op is null or op not in ('=', '<>', '!=', '<', '<=', '>', '>=')
           or item->>'value' is null then raise exception 'invalid comparison'; end if;
        predicates := predicates || format(' and t.%I %s %L', col, op, item->>'value');
    end loop;
    for item in select jsonb_array_elements(p_spec->'order') loop
        col := item->>'column';
        if col is null or not col = any(allowed) then raise exception 'invalid ordering'; end if;
        ordering := concat_ws(', ', ordering, format('t.%I %s', col,
            case when item->'desc' = 'true'::jsonb then 'desc' else 'asc' end));
    end loop;
    execute format(
        'select coalesce(jsonb_agg(q), ''[]''::jsonb) from (select %s from public.%I t where true %s %s limit $1) q',
        projection, tab, predicates, case when ordering is null then '' else 'order by ' || ordering end
    ) into result using max_rows;
    return result;
end $$;
revoke all on function public.mcp_select_rows(jsonb) from public, anon;
grant execute on function public.mcp_select_rows(jsonb) to authenticated;
notify pgrst, 'reload schema';
commit;
