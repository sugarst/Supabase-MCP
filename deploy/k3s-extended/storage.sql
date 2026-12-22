\set ON_ERROR_STOP on
-- Run in the Supabase project database, only after provisioning a NEW private bucket.
begin;
do $$ begin
    if current_database() <> 'postgres' or not exists (
        select from storage.buckets where id='mcp-extended' and name=id and not public
    ) then raise exception 'Expected a dedicated private bucket in the Supabase project'; end if;
end $$;
create policy mcp_extended_bucket on storage.buckets for select to authenticated
    using (id='mcp-extended' and auth.uid() is not null);
create policy mcp_extended_files on storage.objects for select to authenticated
    using (bucket_id='mcp-extended' and owner_id=auth.uid()::text);
create policy mcp_extended_file_scope on storage.objects as restrictive for select to authenticated
    using (bucket_id is distinct from 'mcp-extended' or owner_id=auth.uid()::text);
commit;
