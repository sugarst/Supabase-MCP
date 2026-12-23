// Direct control path only. The aggregated pilot deliberately has no write tools.
import assert from 'node:assert/strict';
const {TOKEN,OP}=process.env;
async function call(requestState){
    const params={name:'insert_orders',arguments:{status:'phase2-audit-marker',amount:5},_meta:{
        'io.modelcontextprotocol/protocolVersion':'2026-07-28',
        'io.modelcontextprotocol/clientCapabilities':{elicitation:{form:{}}},
        'io.modelcontextprotocol/clientInfo':{name:'phase2',version:'1'}}};
    if(requestState)Object.assign(params,{requestState,inputResponses:{confirm:{action:'accept',content:{confirm:true}}}});
    const r=await fetch('http://generic:8080/mcp',{method:'POST',headers:{Authorization:'Bearer '+TOKEN,
        'content-type':'application/json',accept:'application/json, text/event-stream'},
        body:JSON.stringify({jsonrpc:'2.0',id:1,method:'tools/call',params})});
    const text=await r.text();
    return JSON.parse(text.split('\n').find(s=>s.startsWith('data:'))?.slice(5)??text).result;
}
const first=await call();
assert.equal(first.resultType,'input_required');
const done=await call(first.requestState);
assert.equal(!!done.isError,OP==='deny','audit intent enforcement');
