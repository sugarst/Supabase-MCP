-- Requires Supabase Storage. Only use this new private bucket in the acceptance project.
begin;
insert into storage.buckets(id,name,public) values ('mcp-demo','mcp-demo',false)
on conflict (id) do nothing;
do $$ begin
    if exists (select from storage.buckets where id='mcp-demo' and (public or name <> 'mcp-demo')) then
        raise exception 'mcp-demo must be a private bucket';
    end if;
end $$;
drop policy if exists mcp_demo_bucket on storage.buckets;
create policy mcp_demo_bucket on storage.buckets for select to authenticated
    using (id = 'mcp-demo' and auth.uid() is not null);
drop policy if exists mcp_demo_files on storage.objects;
create policy mcp_demo_files on storage.objects for select to authenticated
    using (bucket_id = 'mcp-demo' and owner_id = auth.uid()::text);
drop policy if exists mcp_demo_file_scope on storage.objects;
create policy mcp_demo_file_scope on storage.objects as restrictive for select to authenticated
    using (bucket_id <> 'mcp-demo' or owner_id = auth.uid()::text);
commit;
