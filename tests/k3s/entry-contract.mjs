// HTTP client only. The local Kestrel tests and the isolated deployment use the same cases.
export async function verifyEntry(assert, request, credentials, cases) {
    const init={jsonrpc:'2.0',method:'initialize',id:1,params:{protocolVersion:'2025-11-25',
        capabilities:{},clientInfo:{name:'compat',version:'1'}}};
    let linked=false;
    assert(cases.length>0);
    try {
        for (const c of cases) {
            let body=init;
            if (c.method==='DELETE') body=null;
            else if (c.body==='credentials') body=credentials;
            else if (c.body==='badProof') body={email:credentials.email,password:'invalid',reverify:true};
            else if (c.body==='empty') body={};
            else if (c.body==='oversize') body={...init,pad:'a'.repeat(65536)};
            else if (c.tool) body={jsonrpc:'2.0',id:2,method:'tools/call',params:{name:c.tool,arguments:{}}};
            const actual=await request(c.path,body,{method:c.method,raw:c.raw,anonymous:c.token==='anonymous',
                other:c.token==='other',invalidToken:c.token==='invalid',stream:c.body==='stream',
                headers:c.type?{'content-type':c.type}:c.headers});
            if (c.path==='/link' && actual===204) linked=c.method!=='DELETE';
            assert.equal(actual,c.status,'entry '+c.path+' HTTP '+actual);
            if (c.body!=='stream') continue;
            const cancelled=new AbortController();
            const inFlight=request('/mcp',init,{signal:cancelled.signal});
            setTimeout(()=>cancelled.abort(),5);
            await assert.rejects(inFlight,{name:'AbortError'});
            assert.equal(await request('/mcp',init),200);
            await assert.rejects(request('/mcp',init,{signal:AbortSignal.timeout(1)}),{name:'TimeoutError'});
            assert.equal(await request('/mcp',init),200);
        }
    } finally {
        if (linked) assert.equal(await request('/link',null,{method:'DELETE'}),204);
    }
}
