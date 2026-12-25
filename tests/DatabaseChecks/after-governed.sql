-- Database with an active release, history, subject block and unused grant before 024.
select verify((select epoch=6 and release_id='candidate-r3' from mcp_private.catalog_heads),
    'guard migration preserves catalog epoch');
select verify(mcp_private.catalog_state('fixture',repeat('3',64),repeat('a',64),repeat('c',64))
    @> '{"epoch":6,"denied":["subject"]}'::jsonb,'governance block retained');
update mcp_identity.guard_policy set required=true;
set role mcp_delegation_runtime;
select verify(mcp_identity.apply('issue',pg_temp.payload('bad',6,3)) is null,'stale replica');
select verify(mcp_identity.apply_guarded('consume',pg_temp.payload('old',6,3)) is null,'no relabel');
select verify(mcp_identity.apply_guarded('issue',pg_temp.payload('guard',6,3))='true','guarded issue');
select verify(mcp_identity.apply_guarded('consume',pg_temp.payload('guard',6,3))='true','guarded redemption');
select verify(mcp_identity.apply_guarded('consume',pg_temp.payload('guard',6,3)) is null,'one use');
reset role;
