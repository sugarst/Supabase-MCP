// Test-only credential injection. Clients cannot choose a backend credential.
// Agent Router still verifies signature, audience, scopes and CEL for every request.
import { createServer, request } from 'node:http';

const issued=JSON.parse(process.env.ISSUED);
const allowed=['authorization','accept','content-type','mcp-session-id','mcp-protocol-version',
    'mcp-method','mcp-name','traceparent','last-event-id'];
createServer((req,res)=>{
    if(req.url!=='/mcp'){res.writeHead(404).end();return;}
    if(Object.keys(req.headers).some(k=>k.startsWith('x-'))){res.writeHead(400).end();return;}
    const headers=Object.fromEntries(allowed.filter(k=>req.headers[k]).map(k=>[k,req.headers[k]]));
    const actor=issued.find(a=>a.tokens.some(t=>headers.authorization==='Bearer '+t));
    if(actor){
        headers['x-generic-grant']=actor.generic;
        headers['x-order-token']='Bearer '+actor.orderToken;
    }
    const upstream=request('http://gateway:1975/mcp',{method:req.method,headers},r=>{
        res.writeHead(r.statusCode,r.headers);
        r.pipe(res);
    });
    upstream.on('error',()=>{if(!res.headersSent)res.writeHead(502);res.end();});
    res.on('close',()=>upstream.destroy());
    req.pipe(upstream);
}).listen(8080);
