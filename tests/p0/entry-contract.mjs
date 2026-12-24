// Common public HTTP contract. Tokens and account details stay in the caller's process.
export async function verifyEntry(assert, request, credentials) {
    const init={jsonrpc:'2.0',method:'initialize',id:1,params:{protocolVersion:'2025-11-25',
        capabilities:{},clientInfo:{name:'compat',version:'1'}}};
    async function expect(status,path,body,options) {
        const actual=await request(path,body,options);
        assert.equal(actual,status,'entry '+path+' HTTP '+actual);
    }
    await expect(401,'/mcp',init,{anonymous:true});
    await expect(404,'/extended/mcp',init);
    await expect(403,'/mcp',init);
    await expect(403,'/mcp',init,{invalidToken:true});
    await expect(400,'/link',{});
    await expect(400,'/link',credentials,{headers:{'content-type':'text/plain'}});
    await expect(204,'/link',credentials);
    try {
        await expect(409,'/link',credentials);
        await expect(403,'/mcp',init,{other:true});
        await expect(400,'/mcp',init,{raw:'{"method":'});
        await expect(200,'/mcp',init,{stream:true});
        // Abort a real HTTP request, then check that the login is still usable.
        const cancelled=new AbortController();
        const inFlight=request('/mcp',init,{signal:cancelled.signal});
        setTimeout(()=>cancelled.abort(),5);
        await assert.rejects(inFlight,{name:'AbortError'});
        await expect(200,'/mcp',init);
        await assert.rejects(request('/mcp',init,{signal:AbortSignal.timeout(1)}),{name:'TimeoutError'});
        await expect(200,'/mcp',init);
        await expect(400,'/mcp',init,{headers:{'x-generic-grant':'invalid'}});
        await expect(413,'/mcp',{...init,pad:'a'.repeat(65536)});
        for (const name of ['insert_orders','update_orders','delete_orders'])
            await expect(403,'/mcp',{jsonrpc:'2.0',id:2,method:'tools/call',params:{name:'generic__'+name,arguments:{}}});
    } finally {
        await expect(204,'/link',null,{method:'DELETE'});
    }
    await expect(403,'/mcp',init);
    await expect(204,'/link',null,{method:'DELETE'});
    await expect(403,'/mcp',init);
}
