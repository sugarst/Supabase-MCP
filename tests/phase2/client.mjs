import assert from 'node:assert/strict';
import {Client} from '@modelcontextprotocol/sdk/client/index.js';
import {StreamableHTTPClientTransport} from '@modelcontextprotocol/sdk/client/streamableHttp.js';

const actors=JSON.parse(process.env.ACTORS);
const endpoint=process.env.PILOT??'http://edge:8080/mcp';
const headers=(actor,access=actor.access)=>({Authorization:'Bearer '+access});
async function status(url,headers){
    return (await fetch(url,{method:'POST',headers:{...headers,'content-type':'application/json',
        accept:'application/json, text/event-stream'},body:JSON.stringify({jsonrpc:'2.0',id:2,method:'tools/list'})})).status;
}
assert.equal(await status(endpoint,{}),401);
assert.equal(await status(endpoint,{...headers(actors[0]),'X-Generic-Grant':'forged'}),400);
assert.equal(await status(endpoint,headers(actors[0],actors[0].wrong)),403);
assert.equal(await status('http://order.test:8080/mcp',{Authorization:'Bearer '+actors[0].access}),401);
const expected=['count_orders','list_orders','get_orders','export_orders_csv','list_tables','list_views','describe_table']
    .map(s=>'generic__'+s);
async function denied(client,name,args){
    let failure;
    try{failure=(await client.callTool({name,arguments:args})).isError;}catch(e){
        failure=/403|denied|permission|not found|unauthorized|not allowed|unexpected comparison field|invalid params|invalid tool name|unknown tool|forbidden|insufficient/i.test(e.message);
    }
    assert(failure,'missing denial for '+name);
}
for(const [i,actor] of (process.env.RECONNECT?[]:actors).entries()){
    const c=new Client({name:'phase2',version:'1'});
    const transport=new StreamableHTTPClientTransport(new URL(endpoint),{requestInit:{headers:headers(actor)}});
    await c.connect(transport);
    const names=(await c.listTools()).tools.map(t=>t.name);
    assert.deepEqual(names.sort(),[...expected,'order__check_order'].sort());
    const list=JSON.parse((await c.callTool({name:'generic__list_orders',arguments:{}})).content[0].text);
    assert.equal(list.length,1);
    assert(list[0].id===actor.order);
    const check=async(args)=>{
        const r=await c.callTool({name:'order__check_order',arguments:args});
        assert(!r.isError,'comparison error: '+r.content[0]?.text?.slice(0,180));
        return JSON.parse(r.content[0].text);
    };
    const args={orderId:actor.order,expectedAmount:(10+i)+'.00',expectedStatus:'paid'};
    const match=await check(args);
    assert.equal(match.result,'match');
    assert.match(match.traceId,/^[a-f0-9]{32}$/);
    assert.deepEqual(Object.keys(match).sort(),['checked','differences','result','traceId']);
    assert.deepEqual((await check({...args,expectedAmount:'0.00'})).differences,['amount']);
    assert.equal((await check({...args,orderId:actors[1-i].order})).result,'not_found_or_not_visible');
    await denied(c,'order__check_order',{...args,userId:'unexpected'});
    if(process.env.PILOT){
        const deniedWrite=await fetch(endpoint,{method:'POST',headers:{...headers(actor),
            'Mcp-Session-Id':transport.sessionId,'content-type':'application/json',accept:'application/json, text/event-stream'},
            body:JSON.stringify({jsonrpc:'2.0',id:15,method:'tools/call',params:{name:'generic__insert_orders',arguments:{status:'forbidden'}}})});
        assert.equal(deniedWrite.status,403);
    }else await denied(c,'generic__insert_orders',{status:'forbidden'});
    assert(transport.sessionId);
    const statusCode=await status(endpoint,{...headers(actors[1-i]),'Mcp-Session-Id':transport.sessionId});
    assert([400,401,403,404].includes(statusCode),'session reuse returned '+statusCode);
    await c.close();
    console.log('PASS actor '+i+': 8 prefixed tools, own order, mismatch, cross-owner isolation, hidden write denied');
}
const actor=actors[1];
const restricted=new Client({name:'phase2',version:'1'});
await restricted.connect(new StreamableHTTPClientTransport(new URL(endpoint),{requestInit:{headers:headers(actor,actor.restricted)}}));
assert.deepEqual((await restricted.listTools()).tools.map(t=>t.name).sort(),expected.sort());
await denied(restricted,'order__check_order',{orderId:actor.order,expectedStatus:'paid'});
await restricted.close();
console.log('PASS audience, CEL denial on discovery and call, filtered 7-tool catalog');
