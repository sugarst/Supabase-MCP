-- Run after the fresh installation. No deployment credentials or user data.
select verify(not has_function_privilege('mcp_delegation_runtime','mcp_identity.dispatch_revocation(text,jsonb)','execute')
    and not has_function_privilege('mcp_readonly','mcp_private.publish_catalog(jsonb)','execute')
    and not has_function_privilege('mcp_catalog_publisher','mcp_private.set_catalog_block(text,text,text,boolean,text,bigint)','execute')
    and not has_table_privilege('mcp_delegation_runtime','mcp_private.catalog_heads','select')
    and not has_table_privilege('mcp_catalog_operator','mcp_private.catalog_blocks','delete'),
    'separate release, deny, and runtime rights');
create function pg_temp.release(rev int,prior text) returns jsonb language sql as $$
    select jsonb_build_object('environment','fixture','revision',rev,'releaseId','candidate-r'||rev,
        'previousId',prior,'previousManifestSha256',case when prior is not null then repeat(right(prior,1),64) end,
        'planSha256',repeat('d',64),'manifestSha256',repeat(rev::text,64),'policySha256',repeat(rev::text,64),
        'genericSha256',repeat('a',64),'sourceCommit',repeat('b',40),
        'businessApproval','B-11','dataApproval','D-21','visibility','{}'::jsonb)
$$;
set role mcp_catalog_publisher;
select verify(mcp_private.publish_catalog(pg_temp.release(1,null))=1,'first activation');
do $$ begin
    perform mcp_private.publish_catalog(pg_temp.release(2,null));
    raise exception 'stale publisher succeeded';
exception when raise_exception then if sqlerrm<>'Stale catalog release' then raise; end if; end $$;
do $$ begin
    perform mcp_private.publish_catalog(pg_temp.release(2,'candidate-r1')||'{"visibility":{"missing":true}}'::jsonb);
    raise exception 'unexpected table activated';
exception when raise_exception then if sqlerrm<>'Unexpected resource state' then raise; end if; end $$;
select verify((select epoch=1 and release_id='candidate-r1' from mcp_private.catalog_heads),
    'failed precondition did not change active version');
reset role;
insert into mcp_identity.bindings(principal,account,actor) values ('governed','acct','tenant');
insert into mcp_identity.sessions(id,binding,login,expires,idle_until,idle_seconds)
select '22222222-aaaa-aaaa-aaaa-aaaaaaaaaaaa',id,'bound',now()+interval '1 hour',now()+interval '15 minutes',900
from mcp_identity.bindings where principal='governed';
insert into mcp_identity.credentials(session_id,sealed,generation) values
    ('22222222-aaaa-aaaa-aaaa-aaaaaaaaaaaa','fixture',1);
create function pg_temp.payload(n text,gen int,rev int) returns jsonb language sql as $$
    select jsonb_build_object('environment','fixture','policy',repeat(rev::text,64),'epoch',gen,
        'id','22222222-aaaa-aaaa-aaaa-aaaaaaaaaaaa','principal','governed','login','bound',
        'digest',n,'until',floor(extract(epoch from now()))::bigint+60,'sealed','fixture',
        'generation',1,'call',true)
$$;
set role mcp_delegation_runtime;
select verify(mcp_identity.apply_guarded('issue',pg_temp.payload('legacy',1,1)-'environment') is null,'no legacy issuer');
select verify(mcp_identity.apply_guarded('issue',pg_temp.payload('old',1,1))='true','issued before block');
select verify(mcp_identity.apply_guarded('issue',pg_temp.payload('flight',1,1))='true','issued before consume');
select verify(mcp_identity.apply_guarded('consume',pg_temp.payload('flight',1,1))='true','single consume');
select verify(mcp_identity.apply_guarded('consume',pg_temp.payload('flight',1,1)) is null,'duplicate denied');
select verify(mcp_identity.apply_guarded('live',pg_temp.payload('flight',1,1))='true','live before block');
reset role;
set role mcp_catalog_operator;
select verify(mcp_private.set_catalog_block('fixture','service','inventory',true,'EM-1',1)=2,'block');
do $$ begin
    perform mcp_private.set_catalog_block('fixture','service','inventory',false,'STALE',1);
    raise exception 'stale operator succeeded';
exception when raise_exception then if sqlerrm<>'Stale catalog generation' then raise; end if; end $$;
reset role;
set role mcp_delegation_runtime;
select verify(mcp_identity.apply_guarded('live',pg_temp.payload('flight',1,1)) is null,'blocked after consume');
select verify(mcp_identity.apply_guarded('consume',pg_temp.payload('old',1,1)) is null,'blocked before consume');
reset role;
set role mcp_catalog_operator;
select verify(mcp_private.set_catalog_block('fixture','subject',repeat('c',64),true,'EM-2',2)=3,'subject blocked');
reset role;
set role mcp_catalog_publisher;
select verify(mcp_private.publish_catalog(pg_temp.release(2,'candidate-r1'))=4,'new candidate');
do $$ begin
    perform mcp_private.publish_catalog(pg_temp.release(3,'candidate-r2')||jsonb_build_object('policySha256',repeat('1',64)));
    raise exception 'reused policy';
exception when unique_violation then null; end $$;
select verify(mcp_private.publish_catalog(pg_temp.release(3,'candidate-r2'))=5,'rollback with fresh revision');
select verify((select count(*)=1 from mcp_private.catalog_releases where retired_at is null),'single active');
reset role;
set role mcp_readonly;
select verify(mcp_private.catalog_state('fixture',repeat('2',64),repeat('a',64),repeat('c',64)) is null,'old replica');
select verify(mcp_private.catalog_state('fixture',repeat('3',64),repeat('b',64),repeat('c',64)) is null,'wrong projection');
select verify(mcp_private.catalog_state('fixture',repeat('3',64),repeat('a',64),repeat('c',64))
    @> '{"epoch":5,"denied":["service:inventory","subject"]}'::jsonb,'rollback retains revocations');
select verify(mcp_private.catalog_state('fixture',repeat('3',64),repeat('a',64),repeat('d',64))->'denied'
    ='["service:inventory"]'::jsonb,'other subjects are private');
reset role;
set role mcp_catalog_operator;
select verify(mcp_private.set_catalog_block('fixture','service','inventory',false,'RESTORE-1',5)=6,'unblock');
reset role;
set role mcp_delegation_runtime;
select verify(mcp_identity.apply_guarded('consume',pg_temp.payload('old',6,3)) is null,'old grant cannot be relabeled');
select verify(mcp_identity.apply_guarded('issue',pg_temp.payload('new',6,3))='true','fresh issuance');
select verify(mcp_identity.apply_guarded('consume',pg_temp.payload('new',6,3))='true','fresh grant after rollback');
reset role;
select verify((select consumed_at is null from mcp_identity.grants where digest='old'),'denied grant untouched');
select verify((select count(*)=3 from mcp_private.catalog_blocks),'block history retained');
