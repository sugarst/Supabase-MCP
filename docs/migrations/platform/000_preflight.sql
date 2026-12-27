-- Provider-managed auth and extensions may exist. Never adopt a previous application schema.
do $preflight$
begin
    if not pg_has_role(current_user::regrole::oid,(select datdba from pg_database where datname=current_database()),'MEMBER') then
        raise exception 'Installation requires database owner';
    end if;
    if to_regnamespace('mcp_private') is not null or to_regnamespace('mcp_identity') is not null
       or exists(select from pg_roles where rolname ~ '^mcp_')
       or exists(select from pg_class c join pg_namespace n on n.oid=c.relnamespace
           where n.nspname='public' and c.relkind in ('r','v','m','S','p','f')
             and not exists(select from pg_depend d where d.classid='pg_class'::regclass
                 and d.objid=c.oid and d.deptype='e'))
       or exists(select from pg_proc where pronamespace='public'::regnamespace and proname ~ '^mcp_') then
        raise exception 'Expected an empty application database' using errcode='P0001';
    end if;
end $preflight$;
