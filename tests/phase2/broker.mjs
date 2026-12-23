// Only for the disposable network. No signing keys or database access.
// Pair independent, expiring reference grants with synthetic GoTrue sessions.
import {createServer} from 'node:http';
const users = JSON.parse(process.env.SESSIONS);
const publicKeys = process.env.PUBLIC_KEYS;
const read = new Set(['list_tables','list_views','describe_table','get_orders','list_orders','count_orders','export_orders_csv']);
createServer(async (req,res)=>{
    const fail = code => { res.writeHead(code); res.end(); };
    try {
        if(req.url==='/jwks') {
            res.setHeader('content-type','application/json');
            return res.end(publicKeys);
        }
        if(req.method!=='POST' || !['/generic','/mcp'].includes(req.url)) return fail(405);
        const nested = req.url==='/mcp';
        const u = users.find(user=>user.exp*1000>Date.now() && (nested
            ? user.grant===req.headers['x-order-grant'] && user.sub===req.headers['x-order-subject']
            : user.generic===req.headers['x-generic-grant']));
        if(!u || req.headers.authorization || req.headers['x-order-token']) return fail(403);
        let data='';
        for await (const chunk of req) {
            data+=chunk;
            if(data.length>65536) return fail(413);
        }
        const {method,params}=JSON.parse(data);
        if(method==='tools/call') {
            if(nested ? params.name!=='get_orders' || Object.keys(params.arguments).join()!=='id'
                : !read.has(params.name)) return fail(403);
        } else if(!['server/discover','initialize','notifications/initialized','ping'].includes(method) &&
            !(method==='tools/list' && !nested)) return fail(403);
        const headers={'content-type':'application/json',accept:'application/json, text/event-stream',
            authorization:'Bearer '+u.data};
        for(const name of ['traceparent','mcp-protocol-version','mcp-method','mcp-name']) if(req.headers[name]) headers[name]=req.headers[name];
        const r=await fetch('http://generic:8080/mcp',{method:'POST',headers,body:data,signal:AbortSignal.timeout(6000)});
        res.writeHead(r.status,{'content-type':r.headers.get('content-type')??'application/json'});
        res.end(await r.text());
    } catch {fail(502);}
}).listen(8080);
