// Appended to the client transport in each namespace-local test process.
await rpc(input,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'parity',version:'1'}});
const results={};
for(const name of ['list_tables','list_views','describe_table','list_orders','count_orders','get_orders','export_orders_csv']){
    const args=name==='describe_table'?{tableName:'orders'}:name==='get_orders'?{id:input.order}:{};
    const r=await rpc(input,'tools/call',{name:input.prefix+name,arguments:args});
    assert(!r.isError,name+' failed');
    results[name]=name==='export_orders_csv'?r.content[0].text:JSON.parse(r.content[0].text);
}
assert.deepEqual(results.list_views,['lab_allowed_view']);
assert.equal(results.list_orders.length,1);
assert.deepEqual(results.list_orders[0],results.get_orders);
assert.equal(results.get_orders.id,input.order);
assert.equal(results.count_orders.count,1);
assert(results.export_orders_csv.includes(input.order));
assert.deepEqual(Object.fromEntries(results.describe_table.Columns.map(c=>[c.Name,c.DataType])),{
    id:'uuid',user_id:'uuid',tenant_id:'text',status:'text',amount:'numeric',created_at:'timestamp with time zone'
});
assert.deepEqual(results.describe_table.Columns.filter(c=>c.IsPrimaryKey).map(c=>c.Name),['id']);
const subset=await tool(input,input.prefix+'describe_table',{tableName:'lab_profile'});
assert.deepEqual(subset.Columns.map(c=>c.Name),['id']);
assert(!JSON.stringify(subset).includes('private_note'));
console.log(JSON.stringify(results));
