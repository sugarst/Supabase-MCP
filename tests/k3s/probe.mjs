// Black-box dependency probe. The receiver is private to the temporary namespace.
import {request} from 'node:https';
const resp=await send(input,'/mcp',{jsonrpc:'2.0',method:'initialize',id:1,params:{
    protocolVersion:'2025-11-25',clientInfo:{name:'availability',version:'1'},capabilities:{}}});
const responseBody=await resp.text();
if(resp.status===503)assert(!responseBody.length);
else assert(resp.status===200 && responseBody.includes('protocolVersion'),'unexpected HTTP '+resp.status);
const event=resp.status===503?'firing':'resolved';
await new Promise((resolve,reject)=>{
    const req=request('https://alert-sink:8443/events',{method:'POST',ca:input.ca,
        headers:{'content-type':'application/json'},signal:AbortSignal.timeout(3500)},r=>{
        r.resume();
        if(r.statusCode!==204)reject(new Error('receiver rejected event'));
        else resolve();
    });
    req.on('error',reject);
    req.end(JSON.stringify({event,test:input.test}));
});
console.log(event);
