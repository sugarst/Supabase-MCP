// Run inside the isolated client. Exclude container startup and session setup.
import assert from 'node:assert/strict';
import {Client} from '@modelcontextprotocol/sdk/client/index.js';
import {StreamableHTTPClientTransport} from '@modelcontextprotocol/sdk/client/streamableHttp.js';
const {TOKEN,DATA,ORDER,MODE,ROUNDS}=process.env;
async function open(direct){
    const client=new Client({name:'load',version:'1'});
    const url=direct?(MODE==='rollback'?'http://fallback:8080/mcp':'http://generic:8080/mcp'):'https://api/pilot/mcp';
    await client.connect(new StreamableHTTPClientTransport(new URL(url),
        {requestInit:{headers:{authorization:'Bearer '+(direct?DATA:TOKEN)}}}));
    return client;
}
async function read(client,path){
    const order=path==='order';
    const name=path==='direct'?'list_orders':order?'order__check_order':'generic__list_orders';
    const r=await client.callTool({name,arguments:order?{orderId:ORDER,expectedStatus:'paid'}:{}});
    if(r.isError)throw Error(path+' tool failed');
    const result=JSON.parse(r.content[0].text);
    if(order)assert.equal(result.result,'match');
    else assert(result.length===1 && result[0].id===ORDER,'owner mismatch');
}
const direct=await open(true);
const gateway=MODE==='rollback'?null:await open(false);
try{
    if(MODE==='rollback')assert(!(await direct.listTools()).tools.some(t=>/^(insert|update|delete)_/.test(t.name)));
    if(MODE==='down'){
        await assert.rejects(read(gateway,'order'),/HTTP 50[0234]|RPC|tool failed|502|503|504|backend|upstream|MCP error/i);
        await read(gateway,'gateway');
    }else if(MODE==='recover')await read(gateway,'order');
    else if(MODE==='probe')await read(gateway,'gateway');
    else if(MODE==='rollback')await read(direct,'direct');
    else{
        const samples=[];
        for(const path of ['direct','gateway','order']){
            const client=path==='direct'?direct:gateway;
            await read(client,path);
            for(const c of [1,4,8]){
                const durations=[];
                const worker=async()=>{
                    for(let i=0;i<Number(ROUNDS);i++){
                        const start=performance.now();
                        await read(client,path);
                        durations.push(performance.now()-start);
                    }
                };
                await Promise.all(Array.from({length:c},worker));
                durations.sort((a,b)=>a-b);
                const p=q=>Math.ceil(durations[Math.ceil(q*durations.length)-1]);
                samples.push({path,c,n:durations.length,p50:p(.5),p95:p(.95),p99:p(.99)});
            }
        }
        console.log(JSON.stringify(samples));
    }
}finally{
    await direct.close();
    await gateway?.close();
}
