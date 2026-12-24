// Single-replica delegation adapter. TLS terminates at the private ingress.
// Keep login, exchange, and downstream redemption off the MCP tool surface.
import {createServer, request as httpRequest} from 'node:http';
import {request as httpsRequest} from 'node:https';
import {randomBytes, createHash, timingSafeEqual} from 'node:crypto';

import {isDeepStrictEqual} from 'node:util';
import {readFileSync} from 'node:fs';

const required=k=>{
    if(process.env.SECRETS_DIRECTORY && ['EXCHANGE_SECRET','WORKLOAD_KEY','ANON_KEY'].includes(k)){
        const v=readFileSync(process.env.SECRETS_DIRECTORY+'/'+k,'utf8').trim();
        if(!v)throw Error('Empty '+k);
        return v;
    }
    if(!process.env[k])throw Error('Missing '+k);
    return process.env[k];
};
const tls=process.env.CERTIFICATE_DIRECTORY;
const credentials=tls?{cert:readFileSync(tls+'/tls.crt'),key:readFileSync(tls+'/tls.key')}:{};
if(process.env.ISOLATED_LAB!=='1' && (!tls || !process.env.SECRETS_DIRECTORY))throw Error('Mounted credentials required');
const writes=new Set(['insert_orders','update_orders','delete_orders']);
const canWrite=c=>process.env.ENABLE_MRTR==='true' && c.pilot==='enabled' &&
    c.writer==='enabled' && c.scope?.split(' ').includes('generic.write');
const issuer=required('ISSUER'), resource=required('RESOURCE'), auth=required('AUTH_URL');
const client=required('EXCHANGE_CLIENT'), web=required('WEB_CLIENT');
let secret=required('EXCHANGE_SECRET');
const key=required('WORKLOAD_KEY'), anon=required('ANON_KEY');
const gateway=new URL(required('GATEWAY')), generic=new URL(required('GENERIC'));
for(const url of [issuer,resource,auth]) if(new URL(url).protocol!=='https:')throw Error('HTTPS required');
if(process.env.ISOLATED_LAB!=='1' && [gateway,generic].some(u=>u.protocol!=='https:'))throw Error('HTTPS required');
if(!/^[a-f0-9]{64}$/.test(key)||key===secret)throw Error('Invalid workload secret');
if(process.env.SECRETS_DIRECTORY)process.on('SIGHUP',()=>{
    try{
        const candidate=required('EXCHANGE_SECRET');
        if(candidate===key)throw Error();
        secret=candidate;
    }catch{console.warn('Rejected exchange credential reload');}
});
const reads=new Set(['list_tables','list_views','describe_table','get_orders','list_orders','count_orders','export_orders_csv']);
const writeFields=({arguments:args,requestState,inputResponses})=>({args,requestState,inputResponses});
const sessions=new Map(), grants=new Map();
const hash=value=>createHash('sha256').update(value).digest('hex');
const now=()=>Math.floor(Date.now()/1000);
function check(ok,status=403){if(!ok)throw Object.assign(Error('Rejected'),{status});}
const expires=()=>{for(const map of [sessions,grants])for(const [k,v] of map)if(v.exp<=now())map.delete(k);};
setInterval(expires,5000).unref();
const wire=['content-type','accept','mcp-method','mcp-name','mcp-protocol-version','traceparent'];
const select=(req,names)=>Object.fromEntries(names.filter(n=>req.headers[n]).map(n=>[n,req.headers[n]]));
async function json(url,options){
    const r=await fetch(url,{...options,redirect:'error',signal:AbortSignal.timeout(4000)});
    check(r.ok,r.status>=500?503:403);
    return r.json();
}
function oauth(path,params){
    return json(issuer+'/protocol/openid-connect/'+path,{method:'POST',
        body:new URLSearchParams({...params,client_id:client,client_secret:secret})});
}
async function identity(token){
    check(token && token.length<16384,401);
    const live=await oauth('token/introspect',{token});
    check(live.active && live.iss===issuer && (live.azp??live.client_id)===web && live.exp>now() && live.sub && live.sid);
    const aud=[live.aud].flat();
    check(aud.includes(resource) && aud.includes(client) && !aud.includes('order-mcp'));
    check(live.scope?.split(' ').includes('generic.read'));
    return live;
}
async function account(data){
    const user=await json(auth+'/user',{headers:{apikey:anon,authorization:'Bearer '+data}});
    check(user.id && user.role==='authenticated');
    return JSON.stringify([auth,user.id,user.app_metadata?.tenant_id??null]);
}
async function body(req){
    let size=0;const parts=[];
    for await(const part of req){size+=part.length;check(size<=65536,413);parts.push(part);}
    return Buffer.concat(parts);
}
function parse(data){try{return JSON.parse(data);}catch{check(false,400);}}
async function link(req,res,claims,id){
    if(req.method==='DELETE'){
        sessions.delete(id);
        for(const [ref,g] of grants)if(g.id===id)grants.delete(ref);
        return res.writeHead(204).end();
    }
    check(req.method==='POST' && req.headers['content-type']==='application/json',400);
    check(!sessions.has(id),409);
    const {email,password}=parse(await body(req));
    check(typeof email==='string' && typeof password==='string',400);
    const login=await json(auth+'/token?grant_type=password',{method:'POST',headers:{apikey:anon,'content-type':'application/json'},
        body:JSON.stringify({email,password})});
    const data=login.access_token;
    const actor=await account(data);
    check(!sessions.has(id) && ![...sessions.values()].some(s=>
        (s.actor===actor && s.sub!==claims.sub) || (s.sub===claims.sub && s.actor!==actor)),409);
    check(sessions.size<1024,429);
    const exp=Math.min(claims.exp,login.expires_at,now()+300);
    check(Number.isFinite(exp) && exp>now());
    sessions.set(id,{data,actor,sub:claims.sub,sid:claims.sid,exp});
    res.writeHead(204).end();
}
function forward(req,res,target,headers,data){
    const send=target.protocol==='https:'?httpsRequest:httpRequest;
    const upstream=send(target,{...(send===httpsRequest?credentials:{}),method:req.method,headers,timeout:12000},r=>{
        res.writeHead(r.statusCode,r.headers);
        r.pipe(res);
    });
    upstream.on('timeout',()=>upstream.destroy());
    upstream.on('error',()=>{if(!res.headersSent)res.writeHead(502);res.end();});
    res.on('close',()=>upstream.destroy());
    upstream.end(data);
}
async function entry(req,res){
    check(['/link','/mcp'].includes(req.url),404);
    check(!Object.keys(req.headers).some(k=>k.startsWith('x-')),400);
    check(req.headers.authorization?.startsWith('Bearer '),401);
    const token=req.headers.authorization.slice(7),id=hash(token);
    const claims=await identity(token);
    if(req.url==='/link')return link(req,res,claims,id);
    const s=sessions.get(id);
    check(s && s.sub===claims.sub && s.sid===claims.sid && s.exp>now());
    check(await account(s.data)===s.actor);
    const headers=select(req,[...wire,'authorization','mcp-session-id','last-event-id']);
    const data=await body(req);
    if(req.method==='POST'){
        const call=parse(data);
        const name=call.method==='tools/call'?call.params?.name:null;
        check(name===null || typeof name==='string',400);
        const write=name?.startsWith('generic__') && writes.has(name.slice(9));
        if(write){
            check(canWrite(claims));
            check(req.headers['mcp-protocol-version']==='2026-07-28' && req.headers['mcp-method']==='tools/call'
                && req.headers['mcp-name']===name && call.params._meta?.['io.modelcontextprotocol/protocolVersion']==='2026-07-28',400);
        }
        check(grants.size<4096,429);
        const base={id,token,s,exp:Math.min(s.exp,now()+60)};
        const orderId=call.params?.arguments?.orderId;
        const ref=randomBytes(32).toString('hex');
        grants.set(ref,{...base,nested:false,tool:name,write:write?writeFields(call.params):null});
        headers['x-generic-grant']=ref;
        if(claims.scope.split(' ').includes('order.check') && claims.pilot==='enabled'){
            const exchanged=await oauth('token',{grant_type:'urn:ietf:params:oauth:grant-type:token-exchange',
                subject_token:token,subject_token_type:'urn:ietf:params:oauth:token-type:access_token',
                audience:'order-mcp',scope:'order.check'});
            const jwt=exchanged.access_token;
            // This token came from the configured TLS token endpoint. Order verifies it independently via JWKS.
            const order=parse(Buffer.from(jwt.split('.')[1],'base64url'));
            check(order.iss===issuer && order.sub===s.sub && order.azp===client &&
                order.jti && [order.aud].flat().join(',')==='order-mcp' && order.exp>now() && order.exp<=now()+60 && order.exp<=claims.exp &&
                order.scope?.split(' ').includes('order.check'));
            const orderRef=hash(order.jti);
            check(!grants.has(orderRef));
            grants.set(orderRef,{...base,nested:true,tool:name,orderId,exp:Math.min(order.exp,base.exp)});
            headers['x-order-token']='Bearer '+jwt;
        }
        check(sessions.get(id)===s && base.exp>now());
    }
    forward(req,res,gateway,headers,data);
}
async function redeem(req,res){
    check(req.method==='POST' && ['/generic','/mcp'].includes(req.url),405);
    check(!req.headers.authorization && !req.headers['x-order-token']);
    const nested=req.url==='/mcp';
    const ref=req.headers[nested?'x-order-grant':'x-generic-grant'];
    const g=grants.get(ref);
    check(g && g.nested===nested && g.exp>now() && sessions.get(g.id)===g.s);
    if(nested){
        const cred=Buffer.from(req.headers['x-order-workload']??'');
        check(cred.length===key.length && timingSafeEqual(cred,Buffer.from(key)) &&
            req.headers['x-order-subject']===g.s.sub);
    }
    const input=await body(req);
    const {method,params}=parse(input);
    if(method==='tools/call'){
        if(nested)check(g.tool==='order__check_order' && params.name==='get_orders' &&
            Object.keys(params.arguments??{}).join()==='id' && typeof g.orderId==='string' &&
            params.arguments.id===g.orderId.toLowerCase());
        else check(g.tool==='generic__'+params.name && (reads.has(params.name) ||
            (g.write && writes.has(params.name) && isDeepStrictEqual(g.write,writeFields(params)))));
        // Consume synchronously before awaiting any external dependency.
        check(grants.delete(ref));
    }else check(['server/discover','initialize','notifications/initialized','ping'].includes(method) ||
        (method==='tools/list' && !nested));
    const live=await identity(g.token);
    if(method==='tools/call' && writes.has(params.name))check(canWrite(live));
    check(live.sub===g.s.sub && live.sid===g.s.sid && await account(g.s.data)===g.s.actor);
    check(g.exp>now() && sessions.get(g.id)===g.s);
    forward(req,res,generic,{...select(req,wire),authorization:'Bearer '+g.s.data},input);
}
for(const [port,handler] of [[8080,redeem],[8081,entry]]){
    createServer({requestTimeout:15000},(req,res)=>{
        expires();
        handler(req,res).catch(e=>{
            console.warn('delegation rejected',port,e.status??503);
            if(!res.headersSent)res.writeHead(e.status??503);
            res.end();
        });
    }).listen(port, process.env.LOOPBACK_ONLY === 'true' ? '127.0.0.1' : undefined);
}
