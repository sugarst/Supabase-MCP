// Executed via stdin inside the synthetic test client. Never print responses or credentials.
import assert from 'node:assert/strict';
const base = 'https://delegation:8081';
const json = {'content-type':'application/json'};
async function send(user, path, body, method='POST', extra={},signal=AbortSignal.timeout(22000),raw) {
    return fetch(base+path, {method, headers:{...json,authorization:'Bearer '+user.token,
        accept:'application/json, text/event-stream', ...extra},body:raw??(body && JSON.stringify(body)),
        redirect:'error',signal});
}
let id=0;
async function rpc(u,method,params={}) {
    const headers = u.session ? {'mcp-session-id':u.session,'mcp-protocol-version':'2025-11-25'}:{};
    const r=await send(u,'/mcp',{jsonrpc:'2.0',id:++id,method,params},'POST',headers);
    assert.equal(r.status,200,method+' HTTP '+r.status);
    u.session=r.headers.get('mcp-session-id')||u.session;
    const raw=await r.text();
    const result=JSON.parse(raw.startsWith('{')?raw:raw.split('\n').find(l=>l.startsWith('data:')).slice(5));
    assert(!result.error,method+' RPC '+result.error?.code);
    return result.result;
}
async function tool(u,name,args) {
    const result=await rpc(u,'tools/call',{name,arguments:args});
    assert(!result.isError,name+' rejected');
    return JSON.parse(result.content[0].text);
}
for (const u of input.users) {
    const link = () => send(u,'/link',{email:u.email,password:input.password});
    const l=await link();
    assert.equal(l.status,204,'link HTTP '+l.status);
    assert.equal((await send(u,'/mcp',{method:'tools/list'},'POST',{'x-generic-grant':'forged'})).status,400);
    await rpc(u,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'isolation-check',version:'1'}});
    const init=await send(u,'/mcp',{jsonrpc:'2.0',method:'notifications/initialized'},'POST',
      u.session?{'mcp-session-id':u.session,'mcp-protocol-version':'2025-11-25'}:{});
    assert(init.ok,'notification '+init.status);
    const catalog=(await rpc(u,'tools/list')).tools;
    assert(catalog.every(t=>t.annotations?.readOnlyHint===true),'missing read-only annotation');
    const names=catalog.map(t=>t.name);
    const wanted=['list_tables','list_views','describe_table','list_orders','count_orders','get_orders','export_orders_csv']
        .map(n=>'generic__'+n);
    if(u.pilot)wanted.push('order__check_order');
    assert.deepEqual(names.sort(),wanted.sort());
    console.log('PASS catalog', names.length);
    const list=await tool(u,'generic__list_orders',{});
    assert(list.length===1 && list[0].id===u.order,'RLS mismatch');
    const tables=await tool(u,'generic__list_tables',{});
    assert(tables.some(t=>(t.Name??t.name)==='orders'));
    assert(Array.isArray(await tool(u,'generic__list_views',{})));
    const table=await tool(u,'generic__describe_table',{tableName:'orders'});
    assert((table.Name??table.name)==='orders');
    assert(!('AllowWrite' in table));
    assert.equal(table.Permissions.CanRead,true);
    for(const key of ['CanInsert','CanUpdate','CanDelete']) assert.equal(table.Permissions[key],false);
    assert.equal((await tool(u,'generic__count_orders',{})).count,1);
    assert.deepEqual(await tool(u,'generic__get_orders',{id:u.order}),list[0]);
    const other=input.users.find(v=>v.order!==u.order);
    assert.equal(await tool(u,'generic__get_orders',{id:other.order}),null);
    const exported=await rpc(u,'tools/call',{name:'generic__export_orders_csv',arguments:{limit:10}});
    const csv=exported.content[0].text.trim().split(/\r?\n/);
    assert(!exported.isError && csv.length===2 && csv[1].includes(u.order) && !csv[1].includes(other.order),'CSV isolation');
    console.log('PASS exact catalog and all seven reads');
    const args={orderId:u.order,expectedStatus:'paid'};
    if(u.pilot) {
        const traces=await verifyOrders(assert,p=>tool(u,'order__check_order',p),u.order,other.order);
        for(const trace of traces)console.log('TRACE '+trace);
        console.log('PASS independent amount and status matrix');
    }
    for(const name of ['generic__insert_orders','generic__update_orders','generic__delete_orders',
        'generic__get_order_operation','generic__run_sql','generic__list_files','generic__invoke_function',
        'generic__auth_list_users','review__visible','review__schema',...(!u.pilot?['order__check_order']:[])]) {
        const r=await send(u,'/mcp',{jsonrpc:'2.0',id:++id,method:'tools/call',params:{name,arguments:args}});
        assert.equal(r.status,403);
    }
    assert.equal((await send(u,'/link',null,'DELETE')).status,204);
    assert.equal((await send(u,'/mcp',{method:'tools/list'})).status,403);
    console.log('PASS deny and revoke');
}
