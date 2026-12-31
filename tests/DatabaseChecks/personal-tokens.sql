-- All rows and the activation switch roll back at the end of this fixture.
begin;
select verify(not has_function_privilege('mcp_delegation_runtime','mcp_identity.dispatch_identity(text,jsonb)','execute')
    and not has_function_privilege('mcp_delegation_runtime','mcp_identity.dispatch_personal(text,jsonb)','execute')
    and not has_table_privilege('mcp_delegation_runtime','mcp_identity.read_reservations','update')
    and not has_table_privilege('mcp_delegation_runtime','mcp_identity.personal_tokens','select')
    and not has_table_privilege('mcp_delegation_runtime','mcp_identity.personal_refresh','update')
    and not has_table_privilege('authenticated','mcp_identity.transport_links','select')
    and not has_table_privilege('mcp_identity_operator','mcp_identity.personal_challenges','select')
    and not has_table_privilege('mcp_delegation_runtime','mcp_identity.personal_events','delete'),
    'PAT runtime and operator separation');
update mcp_identity.guard_policy set required=true,pat_enabled=true;
select set_config('m2.governed',exists(select from mcp_private.catalog_heads where environment='fixture')::text,true);
set role mcp_delegation_runtime;
do $$
declare
    subj text := repeat('d',64);
    consent uuid := gen_random_uuid();
    desktop uuid := gen_random_uuid();
    tk uuid := gen_random_uuid();
    sid uuid := gen_random_uuid();
    rights jsonb := '[{"name":"generic__count_items","resources":["public.items"]}]';
    p jsonb := jsonb_build_object('principal',subj,'login','test-pat-owner','actor','test-pat-tenant',
        'account','test-pat-account','session',desktop,'id',desktop,'sealed','current.desktop',
        'resource','https://example.invalid/mcp','policy',repeat('3',64),'patEnvironment','lab',
        'until',floor(extract(epoch from now()))::bigint+3600,'idle',1800);
    q jsonb := p||jsonb_build_object('pat',tk,'id',sid,'login','pat:'||tk::text,
        'verifier',repeat('1',64),'kcGeneration',0,'sbGeneration',0,'digest','pending-pat','generation',0);
    r jsonb := q||jsonb_build_object('lease',gen_random_uuid(),'provider','keycloak');
    link jsonb := jsonb_build_object('handle',repeat('a',64),'binding',repeat('b',64),'version','2025-11-25');
    hold jsonb := p||jsonb_build_object('reservation',gen_random_uuid(),'generation',0,'lease',gen_random_uuid());
    issue jsonb := p||jsonb_build_object('pat',tk,'name','read','rights',rights,'days',1,
        'request',gen_random_uuid(),'keyId',repeat('2',64),'verifier',repeat('1',64));
begin
    perform verify(mcp_identity.apply_guarded('link',p)='true','link');
    perform verify(mcp_identity.apply_guarded('reserve',hold||'{"generation":1}')='false','stale snapshot');
    perform verify(mcp_identity.apply_guarded('reserve',hold)='true','reserve desktop');
    perform verify(mcp_identity.apply_guarded('claim',hold) is null,'desktop rotation waits');
    perform verify(mcp_identity.apply_guarded('finish',hold||jsonb_build_object('id',sid))='false','wrong session');
    perform verify(mcp_identity.apply_guarded('finish',hold)='true','finish desktop');
    perform verify(mcp_identity.apply_guarded('pat_consent',p||jsonb_build_object('id',consent,
        'keycloak','current.offline','supabase','current.separate','permitted',rights))='true','consent');
    perform verify(mcp_identity.apply_guarded('pat_mint',issue||'{"rights":[{"name":"other"}]}') is null,
                   'cannot widen consent');
    perform verify(mcp_identity.apply_guarded('pat_mint',issue) = to_jsonb(tk),'create');
    perform verify(mcp_identity.apply_guarded('pat_mint',issue||jsonb_build_object('pat',gen_random_uuid()))
        = to_jsonb(tk),'idempotent');
    perform verify(mcp_identity.apply_guarded('pat_keys','{"ids":[]}')='false','missing verifier key');
    perform verify(mcp_identity.apply_guarded('pat_read',q||'{"policy":"other"}') is null and
        mcp_identity.apply_guarded('pat_read',q||'{"verifier":"wrong"}') is null and
        mcp_identity.apply_guarded('pat_read',q||'{"patEnvironment":"other"}') is null,'snapshot mismatch');
    q := q||jsonb_build_object('reservation',gen_random_uuid());
    perform verify(mcp_identity.apply_guarded('pat_open',q)->>'id'=sid::text,'open');
    perform verify(mcp_identity.apply_guarded('transport_open',p||link)='"2025-11-25"','ordinary transport');
    perform verify(mcp_identity.apply_guarded('transport_get',p||link)='"invalid"','not initialized');
    perform verify(mcp_identity.apply_guarded('transport_initialize',p||link||'{"version":"2025-06-18"}')='"invalid"','protocol mismatch');
    perform verify(mcp_identity.apply_guarded('transport_initialize',p||link)='"2025-11-25"','initialize');
    perform verify(mcp_identity.apply_guarded('transport_get',p||link)='"2025-11-25"','ordinary request');
    perform verify(mcp_identity.apply_guarded('transport_get',q||link) is null,'no cross-login lookup');
    perform verify(mcp_identity.apply_guarded('transport_drop',p||link)='"2025-11-25"','close only transport');
    perform verify(mcp_identity.apply_guarded('transport_get',p||link) is null,'closed');
    for i in 1..16 loop
        perform verify(mcp_identity.apply_guarded('transport_open',p||link||jsonb_build_object('handle',lpad(i::text,64,'0')))
            ='"2025-11-25"','bounded parallel sessions');
    end loop;
    perform verify(mcp_identity.apply_guarded('transport_open',p||link)='"limit"','no seventeenth handle');
    reset role;
    update mcp_identity.transport_links set idle_until=clock_timestamp()-interval '1 second' where session_id=desktop;
    set local role mcp_delegation_runtime;
    perform verify(mcp_identity.apply_guarded('transport_initialize',p||link||jsonb_build_object('handle',lpad('1',64,'0')))
        is null,'idle handle cannot be revived');
    perform verify(mcp_identity.apply_guarded('transport_open',p||link)='"2025-11-25"','expired slots reclaimed');
    perform verify(mcp_identity.apply_guarded('transport_drop',p||link)='"2025-11-25"','release desktop slot');
    perform verify(mcp_identity.apply_guarded('transport_open',q||link)='"2025-11-25"','PAT transport');
    perform verify(mcp_identity.apply_guarded('transport_initialize',q||link)='"2025-11-25"','PAT initialized');
    perform verify(mcp_identity.apply_guarded('transport_check',q||link||'{"binding":"other"}') is null,'context mismatch');
    perform verify(mcp_identity.apply_guarded('transport_get',q||link||'{"verifier":"bad"}') is null,'wrong verifier');
    perform verify(mcp_identity.apply_guarded('transport_get',q||link)='"2025-11-25"','PAT request');
    perform verify(to_regprocedure('mcp_identity.apply(text,jsonb)') is null and
        mcp_identity.apply_guarded('authorized_session',q-'pat') is null,'no legacy sessions');
    if current_setting('m2.governed')::boolean then
        perform verify(mcp_identity.apply_guarded('issue',q) is null,'no unversioned PAT grant');
        q := q||'{"environment":"fixture","epoch":6}'::jsonb;
        perform verify(mcp_identity.apply_guarded('issue',q||'{"epoch":5}'::jsonb) is null,'old PAT epoch');
    end if;
    perform verify(mcp_identity.apply_guarded('pat_claim',r) is null,'PAT rotation waits');
    perform verify(mcp_identity.apply_guarded('issue',q||'{"generation":1}') is null,'wrong generation');
    perform verify(mcp_identity.apply_guarded('issue',q)='true','issue');
    perform verify(mcp_identity.apply_guarded('finish',q)='true','finish PAT');
    perform verify(mcp_identity.apply_guarded('issue',q||'{"digest":"finished"}') is null,'expired reservation');
    perform verify(mcp_identity.apply_guarded('pat_claim',r)='true','claim refresh');
    perform verify(mcp_identity.apply_guarded('pat_claim',r) is null and
        mcp_identity.apply_guarded('consume',q) is null,'no competing refresh or redeem');
    perform verify(mcp_identity.apply_guarded('pat_commit',r||jsonb_build_object('lease',gen_random_uuid()))
        is null,'foreign lease');
    perform verify(mcp_identity.apply_guarded('pat_commit',r||'{"sealed":"current.next"}')='true','commit');
    perform verify(mcp_identity.apply_guarded('pat_open',q) is null and
        mcp_identity.apply_guarded('consume',q) is null,'old generation and ticket denied');
    perform verify(mcp_identity.apply_guarded('pat_read',q) @>
        '{"kcGeneration":1,"sbGeneration":0,"supabase":"current.separate"}','other provider unchanged');
    perform verify(mcp_identity.apply_guarded('transport_check',q||link) is null,'refresh requires revalidation');
    perform verify(mcp_identity.apply_guarded('pat_read',q)->>'sessionId'=sid::text,'same parent after refresh');
    perform verify(mcp_identity.apply_guarded('pat_open',(q-'reservation')||'{"kcGeneration":1}')->>'generation'='1',
        'rebind refreshed credentials');
    perform verify(mcp_identity.apply_guarded('transport_get',q||link)='"2025-11-25"','PAT transport survives refresh');
    r := r||'{"provider":"supabase"}';
    perform verify(mcp_identity.apply_guarded('pat_claim',r)='true','second provider');
    perform verify(mcp_identity.apply_guarded('pat_abort',r)='false','lost response');
    perform verify(mcp_identity.apply_guarded('pat_read',q) is null and
        mcp_identity.apply_guarded('pat_commit',r) is null and
        mcp_identity.apply_guarded('pat_claim',r) is null,'no retry or late write');
    perform verify(mcp_identity.portal('portal_current',p)=to_jsonb(consent),'bound consent');
    p := p||jsonb_build_object('id',consent,'permitted',rights,'keycloak','current.reauth','supabase','current.new');
    perform verify(mcp_identity.portal('portal_renew',p) is null,'do not replace an unexpired provider lease');
    -- Simulate the end of the 30-second uncertainty window, then use the restricted role again.
    reset role;
    update mcp_identity.personal_refresh set started=clock_timestamp()-interval '31 seconds'
        where authorization_id=consent and provider='supabase' and lease is not null;
    set local role mcp_delegation_runtime;
    perform verify(mcp_identity.portal('portal_renew',p||'{"actor":"other"}') is null
        and mcp_identity.portal('portal_renew',p||'{"permitted":[{"name":"other"}]}') is null,
        'no different actor or insufficient permission');
    perform verify(mcp_identity.portal('portal_renew',p)='true','restore original token');
    perform verify(mcp_identity.apply_guarded('pat_read',q) @>
        '{"kcGeneration":0,"sbGeneration":0,"keycloak":"current.reauth","supabase":"current.new"}',
        'fresh credentials');
    perform verify(mcp_identity.apply_guarded('pat_commit',r||'{"sealed":"late"}') is null,
        'a provider result from before reauthorization must be discarded');
    perform verify(mcp_identity.apply_guarded('pat_revoke_all',p)='true','retire');
    perform verify(mcp_identity.portal('portal_renew',p) is null,'late reauthorization cannot undo revocation');
    perform verify(mcp_identity.apply_guarded('authorized_session',p) is not null,'desktop retained');
    -- Native consent has exactly one credential and one refresh lease.
    p := (p-'keycloak')||jsonb_build_object('id',gen_random_uuid(),'native',true);
    tk := gen_random_uuid();
    issue := issue||jsonb_build_object('pat',tk,'request',gen_random_uuid());
    q := q||jsonb_build_object('pat',tk,'login','pat:'||tk::text,'id',gen_random_uuid(),'reservation',gen_random_uuid());
    perform verify(mcp_identity.apply_guarded('pat_consent',p)='true','native consent');
    perform verify(mcp_identity.apply_guarded('pat_mint',issue)=to_jsonb(tk),'native token');
    perform verify(mcp_identity.apply_guarded('pat_read',q) @>
        '{"keycloak":null,"supabase":"current.new","sbGeneration":0}','native single credential');
    perform verify(mcp_identity.apply_guarded('pat_claim',q||'{"provider":"keycloak"}') is null,
        'no enterprise refresh in native mode');
    perform verify(mcp_identity.apply_guarded('pat_open',q)->>'id'=q->>'id','native open');
    perform verify(mcp_identity.apply_guarded('pat_revoke_all',p)='true','native retire');
end $$;
reset role;
select verify(not exists(select from mcp_identity.personal_tokens) and
    not exists(select from mcp_identity.transport_links) and
    not exists(select from mcp_identity.personal_refresh) and
    exists(select from mcp_identity.personal_events where action='pat_abort_supabase'),'cleanup retains audit');
rollback;
