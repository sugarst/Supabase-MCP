import {Client} from '@modelcontextprotocol/sdk/client/index.js';
import {StreamableHTTPClientTransport} from '@modelcontextprotocol/sdk/client/streamableHttp.js';
import assert from 'node:assert/strict';
const {TOKEN,READER,MODE,STATE}=process.env;
const version='2026-07-28';
const sdk=new Client({name:'mrtr',version:'1'},{capabilities:{elicitation:{form:{}}}});
const transport=new StreamableHTTPClientTransport(new URL('https://api/pilot/mcp'),{
    requestInit:{headers:{authorization:'Bearer '+TOKEN}}});
await sdk.connect(transport);
const names=(await sdk.listTools()).tools.map(t=>t.name);
assert.equal(names.length,MODE==='revoked'?8:MODE==='write'?11:10,names.join(','));
assert.equal(names.includes('generic__delete_orders'),MODE==='write');
async function call(tool,args,requestState,confirm=true,token=TOKEN){
    const name='generic__'+tool;
    const params={name,arguments:args,_meta:{
        'io.modelcontextprotocol/protocolVersion':version,
        'io.modelcontextprotocol/clientCapabilities':{elicitation:{form:{}}},
        'io.modelcontextprotocol/clientInfo':{name:'p1',version:'1'}}};
    if(requestState)Object.assign(params,{requestState,inputResponses:{confirm:{action:'accept',content:{confirm}}}});
    const r=await fetch('https://api/pilot/mcp',{method:'POST',headers:{authorization:'Bearer '+token,
        'mcp-session-id':transport.sessionId,'mcp-protocol-version':version,'mcp-method':'tools/call','mcp-name':name,
        'content-type':'application/json',accept:'application/json, text/event-stream'},
        body:JSON.stringify({jsonrpc:'2.0',id:1,method:'tools/call',params})});
    if(token===READER){assert.equal(r.status,403);return;}
    const text=await r.text();
    if(!r.ok)throw Error('MRTR '+tool+' HTTP '+r.status+' '+text.slice(0,100));
    const result=JSON.parse(text.split('\n').find(s=>s.startsWith('data:'))?.slice(5)??text);
    if(result.error && MODE==='revoked' && /denied|forbidden|not allowed|unauthorized/i.test(result.error.message))return {isError:true};
    if(!result.result)throw Error('MRTR '+tool+' RPC '+result.error?.code+' '+result.error?.message?.slice(0,100));
    return result.result;
}
const insert={status:'p1-marker',amount:8};
async function prepare(name,args){
    const first=await call(name,args);
    if(first.resultType!=='input_required'||!first.requestState)throw Error('expected input_required for '+name+' '+first.content?.[0]?.text?.slice(0,120));
    return first.requestState;
}
if(MODE==='prepare'){
    await call('insert_orders',insert,null,true,READER);
    process.stdout.write(JSON.stringify(await prepare('insert_orders',insert)));
}else if(MODE==='revoked'){
    assert((await call('insert_orders',insert,JSON.parse(STATE))).isError);
}else{
    let id;
    for(const tool of ['insert_orders','update_orders','delete_orders']){
        const args=tool==='insert_orders'?insert:tool==='update_orders'?{id,status:'edited'}:{id};
        assert((await call(tool,args,await prepare(tool,args),false)).isError,'cancel');
        if(tool==='insert_orders'){
            const state=await prepare(tool,args);
            assert((await call(tool,{...args,amount:9},state)).isError,'changed amount');
        }
        const state=await prepare(tool,args);
        const done=await call(tool,args,state);
        assert(!done.isError,tool+' commit');
        assert((await call(tool,args,state)).isError,tool+' replay');
        const rows=JSON.parse((await call('list_orders',{})).content[0].text);
        assert.equal(rows.length,tool==='delete_orders'?1:2);
        if(tool!=='delete_orders'){
            const changed=rows.find(r=>r.status===args.status);
            assert.equal(changed.amount,8);
            id=changed.id;
        }
    }
    console.log('PASS gateway MRTR insert/update/delete, cancellation, tampering, replay, scope and role revocation');
}
await sdk.close();
