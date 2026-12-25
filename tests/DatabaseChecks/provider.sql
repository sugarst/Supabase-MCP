-- Only in the isolated test server. Production uses the provider's identity functions.
create role anon nologin;
create role authenticated nologin;
create schema auth;
create function auth.jwt() returns jsonb language sql stable as $$
    select coalesce(nullif(current_setting('request.jwt.claims', true),'')::jsonb,'{}'::jsonb)
$$;
create function auth.uid() returns uuid language sql stable as $$
    select (auth.jwt()->>'sub')::uuid
$$;
grant usage on schema auth to authenticated;
create function public.verify(ok boolean, label text) returns void language plpgsql as $$
begin
    if ok is not true then raise exception 'check failed: %', label; end if;
end $$;
