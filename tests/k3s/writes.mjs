const version='2026-07-28';
const linked=await send(input,'/link',{email:input.email,password:input.password});
assert.equal(linked.status,204);
await rpc(input,'initialize',{protocolVersion:'2025-11-25',capabilities:{elicitation:{form:{}}},
    clientInfo:{name:'atomic',version:'1'}});
const tools=(await rpc(input,'tools/list')).tools;
assert.equal(tools.length,11);
async function write(name,args,requestState,confirm=true,dropResponse=false) {
    const params={name,arguments:args,_meta:{'io.modelcontextprotocol/protocolVersion':version,
        'io.modelcontextprotocol/clientCapabilities':{elicitation:{form:{}}},
        'io.modelcontextprotocol/clientInfo':{name:'atomic',version:'1'}}};
    if(requestState) Object.assign(params,{requestState,inputResponses:{confirm:{action:'accept',content:{confirm}}}});
    const response=await send(input,'/mcp',{jsonrpc:'2.0',method:'tools/call',id:++id,params},'POST',
        {'mcp-session-id':input.session,'mcp-protocol-version':version,'mcp-method':'tools/call','mcp-name':name});
    assert.equal(response.status,200,name+' HTTP '+response.status);
    if(dropResponse) { await response.body.cancel(); return; }
    const raw=await response.text();
    const data=JSON.parse(raw.split('\n').find(s=>s.startsWith('data:'))?.slice(5)??raw);
    assert(data.result,'RPC '+data.error?.code);
    return data.result;
}
const resource=crypto.randomUUID();
try {
    for(const verb of ['insert','update','delete']) {
        const name='generic__'+verb+'_orders';
        const args=verb==='delete'?{id:resource}:{id:resource,status:verb,amount:8};
        const prepare=async()=>{
            const r=await write(name,args);
            assert(r.resultType==='input_required' && r.requestState,'MRTR '+verb);
            return r.requestState;
        };
        assert((await write(name,args,await prepare(),false)).isError,'cancel');
        const stale=verb==='update'?await write(name,{...args,amount:42}):null;
        const state=await prepare();
        if(verb==='insert') assert((await write(name,{...args,amount:25},state)).isError,'changed arguments');
        const done=await write(name,args,state);
        assert(!done.isError,verb+' commit');
        assert(/^[A-F0-9]{64}$/.test(JSON.parse(done.content[0].text).operationId),'missing receipt');
        assert((await write(name,args,state)).isError,'replay accepted');
        if(stale) {
            assert(stale.requestState);
            assert((await write(name,{...args,amount:42},stale.requestState)).isError,'stale revision accepted');
            console.log('PASS obsolete revision rejected');
        }
        const rows=await tool(input,'generic__list_orders',{});
        const changed=rows.find(row=>row.id===resource);
        assert(verb==='delete'?!changed:changed?.status===verb,'committed row mismatch');
        console.log('PASS MRTR '+verb+', cancellation and replay');
    }
} finally {
    await send(input,'/link',null,'DELETE');
}
