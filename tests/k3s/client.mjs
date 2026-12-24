// Executed via stdin inside the synthetic test client. Never print responses or credentials.
import assert from 'node:assert/strict';
const base = 'https://delegation:8081';
const json = {'content-type':'application/json'};
async function send(user, path, body, method='POST', extra={}) {
    return fetch(base+path, {method, headers:{...json,authorization:'Bearer '+user.token,
        accept:'application/json, text/event-stream', ...extra},body:body && JSON.stringify(body),
        redirect:'error',signal:AbortSignal.timeout(22000)});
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
    const names=(await rpc(u,'tools/list')).tools.map(t=>t.name);
    assert.equal(names.length,u.pilot?8:7);
    assert.equal(names.includes('order__check_order'),u.pilot);
    console.log('PASS catalog', names.length);
    const list=await tool(u,'generic__list_orders',{});
    assert(list.length===1 && list[0].id===u.order,'RLS mismatch');
    console.log('PASS isolated list');
    const args={orderId:u.order,expectedStatus:'paid'};
    if(u.pilot) {
        assert.equal((await tool(u,'order__check_order',args)).result,'match');
        assert.equal((await tool(u,'order__check_order',{...args,expectedStatus:'cancelled'})).result,'mismatch');
        console.log('PASS order match and mismatch');
    }
    for(const name of ['generic__insert_orders', ...(!u.pilot?['order__check_order']:[])]) {
        const r=await send(u,'/mcp',{jsonrpc:'2.0',id:++id,method:'tools/call',params:{name,arguments:args}});
        assert.equal(r.status,403);
    }
    assert.equal((await send(u,'/link',null,'DELETE')).status,204);
    assert.equal((await send(u,'/mcp',{method:'tools/list'})).status,403);
    console.log('PASS deny and revoke');
}
