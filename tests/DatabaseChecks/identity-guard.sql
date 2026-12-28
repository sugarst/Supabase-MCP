-- Synthetic data, independent of the installed workload and of the catalog state.
begin;
select verify(not has_function_privilege('mcp_delegation_runtime','mcp_identity.dispatch_catalog(text,jsonb)','execute')
  and not has_function_privilege('mcp_delegation_runtime','mcp_identity.set_principal_block(text,boolean,bigint)','execute')
  and not has_function_privilege('authenticated','mcp_identity.apply_guarded(text,jsonb)','execute')
  and not has_function_privilege('mcp_identity_operator','mcp_identity.apply_guarded(text,jsonb)','execute')
  and not has_table_privilege('mcp_delegation_runtime','mcp_identity.personal_authorizations','select')
  and not has_table_privilege('mcp_delegation_runtime','mcp_identity.guard_policy','update')
  and not has_table_privilege('mcp_identity_operator','mcp_identity.principal_access','update'),
  'least privilege');
create function pg_temp.owner_payload() returns jsonb language sql stable as $$
    select jsonb_build_object('principal',repeat('a',64),'login','test-owner','account','test-acct',
       'actor','test-actor','id','11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
       'session','11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa','sealed','current.box','generation',0,
       'authTime',floor(extract(epoch from now()))::bigint-10,'idle',900,'digest','guard-ticket',
       'lease',gen_random_uuid(),'until',floor(extract(epoch from now()))::bigint+600,
       'keycloak','other.sealed','supabase','current.sealed','resource','https://example.invalid/mcp')
$$;
create table auth.users(id uuid primary key, banned_until timestamptz, deleted_at timestamptz);
insert into auth.users(id) values ('22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb');
create table auth.sessions(id uuid primary key, user_id uuid, created_at timestamptz, not_after timestamptz);
insert into auth.sessions values
    ('11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa','22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb',now(),null);
select verify(not has_table_privilege('mcp_delegation_runtime','auth.sessions','select'),'no session table grants');
set role mcp_delegation_runtime;
select verify(mcp_identity.apply_guarded('native_ready','{}')='true','native session guard is narrowly scoped');
select verify(mcp_identity.apply_guarded('native_session',
    '{"session":"11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa","subject":"22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}')
    =to_jsonb(floor(extract(epoch from now()))::bigint),'native session authentication time');
select verify(mcp_identity.apply_guarded('native_session',
    '{"session":"11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa","subject":"33333333-cccc-cccc-cccc-cccccccccccc"}')
    is null,'no other account');
reset role;
update auth.users set banned_until=now()+interval '1 hour';
set role mcp_delegation_runtime;
select verify(mcp_identity.apply_guarded('native_session',
    '{"session":"11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa","subject":"22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}')
    is null,'banned account');
reset role;
update auth.users set banned_until=null;
update auth.sessions set not_after=now();
set role mcp_delegation_runtime;
select verify(mcp_identity.apply_guarded('native_session',
    '{"session":"11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa","subject":"22222222-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}')
    is null,'expired native session');
select verify(mcp_identity.apply_guarded('link',pg_temp.owner_payload())='true','guarded OAuth');
do $$
declare
    p jsonb := pg_temp.owner_payload();
    event_ms bigint := (p->>'authTime')::bigint*1000 + 900;
    changed jsonb := p || jsonb_build_object('eventMs',event_ms);
    ids jsonb;
begin
    select jsonb_build_object('ids',jsonb_build_array('current','sealed-fixture','fixture')) into ids;
    perform verify(to_regprocedure('mcp_identity.apply(text,jsonb)') is null,'no alternate ingress');
    perform verify(mcp_identity.apply_guarded('keys',ids)='true','guarded readiness');
    perform verify(mcp_identity.apply_guarded('authorize',p)='true','create');
    perform verify(mcp_identity.apply_guarded('authorize',p)='false','duplicate');
    perform verify(mcp_identity.apply_guarded('authorization',p)->>'keycloak'='other.sealed','read');
    perform verify(mcp_identity.apply_guarded('authorization',p||'{"actor":"other"}') is null and
                   mcp_identity.apply_guarded('authorization',p||'{"resource":"other"}') is null,'wrong owner or resource');
    perform verify(mcp_identity.apply_guarded('keys',ids)='false','missing key');
    perform verify(mcp_identity.apply_guarded('revoke_authorization',p)='true','revoke');
    perform verify(mcp_identity.apply_guarded('authorization',p) is null,'dead consent');
    perform verify(mcp_identity.apply_guarded('authorize',p||'{"until":1}') is null,'expiry');
    perform verify(mcp_identity.apply_guarded('authorize',p)='true','new consent');
    p := p || jsonb_build_object('environment','fixture','policy',repeat('3',64),'epoch',6);
    if mcp_identity.apply_guarded('issue',p) is distinct from 'true'::jsonb then
        raise exception 'issue failed';
    end if;
    perform verify(mcp_identity.apply_guarded('claim',p)='true','in-flight refresh');
    perform verify(mcp_identity.apply_guarded('observe',changed) is null,'same second is stale');
    perform verify(mcp_identity.apply_guarded('observe',changed) is null,'duplicate');
    perform verify(mcp_identity.apply_guarded('observe',p||jsonb_build_object('eventMs',event_ms-500)) is null,'out of order');
    perform verify(mcp_identity.apply_guarded('rotate',p) is null and
        mcp_identity.apply_guarded('consume',p) is null and mcp_identity.apply_guarded('live',p) is null,
        'no late refresh or redemption');
    perform verify(mcp_identity.apply_guarded('link',p||'{"reverify":true}') is null,'old proof');
    p := p || jsonb_build_object('authTime',event_ms/1000+1);
    perform verify(mcp_identity.apply_guarded('observe',p||'{"eventMs":0}') is null,'missing provider history');
    perform verify(mcp_identity.apply_guarded('observe',p||jsonb_build_object('eventMs',event_ms-500)) is null,
                   'truncated provider history');
    perform verify(mcp_identity.apply_guarded('observe',p||jsonb_build_object('eventMs',event_ms))='1','fresh login');
    perform verify(mcp_identity.apply_guarded('link',p) is null,'proof required');
    perform verify(mcp_identity.apply_guarded('link',p||'{"reverify":true}')='true','reverified');
    perform verify(mcp_identity.apply_guarded('observe',p||jsonb_build_object('eventMs',event_ms))='1',
                   'replayed event cannot kill new login');
    perform verify(mcp_identity.apply_guarded('authorized_session',p) is not null,'fresh session');
end $$;
reset role;
select verify(not exists(select from mcp_identity.personal_authorizations) and
    not exists(select from mcp_identity.grants where digest='guard-ticket') and
    (select count(*)=1 from mcp_identity.access_events where principal=repeat('a',64)),'atomic cleanup');
set role mcp_identity_operator;
select verify(mcp_identity.set_principal_block(repeat('a',64),true,1)=2,'operator block');
do $$ begin
    perform mcp_identity.set_principal_block(repeat('a',64),false,1);
    raise exception 'stale unblock succeeded';
exception when raise_exception then if sqlerrm<>'Stale identity revision' then raise; end if; end $$;
reset role;
set role mcp_delegation_runtime;
select verify(mcp_identity.apply_guarded('observe',pg_temp.owner_payload()) is null,'block persists');
reset role;
set role mcp_identity_operator;
select verify(mcp_identity.set_principal_block(repeat('a',64),false,2)=3,'release');
reset role;
select verify(not exists(select from mcp_identity.sessions where login='test-owner') and
    not exists(select from mcp_identity.credentials where session_id='11111111-aaaa-aaaa-aaaa-aaaaaaaaaaaa') and
    (select suspended from mcp_identity.bindings where principal=repeat('a',64)),'release cannot restore');
rollback;
