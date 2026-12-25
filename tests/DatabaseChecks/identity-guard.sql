-- Synthetic data, independent of the installed workload and of the catalog state.
begin;
select verify(not has_function_privilege('mcp_delegation_runtime','mcp_identity.apply_v4(text,jsonb)','execute')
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
set role mcp_delegation_runtime;
select verify(mcp_identity.apply('link',pg_temp.owner_payload())='true','legacy OAuth');
select verify(mcp_identity.apply('authorize',pg_temp.owner_payload()) is null,'legacy cannot create consents');
reset role;
update mcp_identity.guard_policy set required=true;
set role mcp_delegation_runtime;
do $$
declare
    p jsonb := pg_temp.owner_payload();
    event_ms bigint := (p->>'authTime')::bigint*1000 + 900;
    changed jsonb := p || jsonb_build_object('eventMs',event_ms);
    ids jsonb;
begin
    select jsonb_build_object('ids',jsonb_build_array('current','sealed-fixture','fixture')) into ids;
    perform verify(mcp_identity.apply('keys',ids) is null and mcp_identity.apply('session',p) is null,
                   'old replicas fail closed');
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
    if mcp_identity.apply_guarded('issue',p) is distinct from 'true'::jsonb then
        raise exception 'issue failed';
    end if;
    perform verify(mcp_identity.apply_guarded('claim',p)='true','in-flight refresh');
    perform verify(mcp_identity.apply_guarded('observe',changed) is null,'same second is stale');
    perform verify(mcp_identity.apply_guarded('observe',changed) is null,'duplicate');
    perform verify(mcp_identity.apply_guarded('observe',p||jsonb_build_object('eventMs',event_ms-500)) is null,'out of order');
    perform verify(mcp_identity.apply_guarded('rotate',p) is null and
        mcp_identity.apply_guarded('consume',p) is null and mcp_identity.apply_guarded('live',p)='false',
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
