// Loaded by m0.run_client with the M0 PKCE, MCP and RLS helpers. Only
// the synthetic controller sees the state transitions, never the bearer values.
import https from 'node:https';
import {randomUUID} from 'node:crypto';

let replica = 0;
function onReplica(path, options) {
    // Address different Pods explicitly. Never disable hostname or CA checks.
    const target = input.pods[replica++ % 2];
    return new Promise((resolve,reject) => {
        const r = https.request({host:target, servername:'delegation', port:8081, path, agent:false,
            method:options.method, headers:{...options.headers, host:'delegation:8081'}, signal:options.signal}, res => {
            const parts = [];
            res.on('data', x => parts.push(x));
            res.on('error',reject);
            res.on('end', () => {
                const raw = Buffer.concat(parts).toString();
                resolve({status:res.statusCode, ok:res.statusCode >= 200 && res.statusCode < 300,
                    headers:new Headers(res.headers), text:async()=>raw, json:async()=>JSON.parse(raw)});
            });
        });
        r.on('error',reject);
        r.end(options.body);
    });
}

const api = (owner,path,body,method='POST',key) =>
    send(owner,'/console/api/'+path,body,method,key ? {'idempotency-key':key} : {});
async function success(r, expected, stage) {
    requireOk(r.status === expected, stage+'-'+r.status);
    requireOk(r.headers.get('cache-control') === 'no-store', 'cache');
    return expected === 204 ? null : r.json();
}

async function consent(owner, expectedTools=8) {
    const {url} = await success(await api(owner,'authorization/start',{}),200,'start');
    const uri = new URL(url);
    requireOk(uri.origin === 'https://api' && uri.pathname.endsWith('/openid-connect/auth') &&
        uri.searchParams.get('client_id') === agent && uri.searchParams.get('code_challenge_method') === 'S256','url');
    const page = await request(url);
    const form = (await page.text()).match(/<form[^>]*action="([^"]+)"/i);
    requireOk(page.ok && form, 'login');
    const target = new URL(form[1].replaceAll('&amp;', '&'));
    requireOk(target.origin === uri.origin && target.pathname.startsWith('/realms/mcp/login-actions/'), 'origin');
    const cookie = page.headers.getSetCookie().map(v => v.split(';')[0]).join('; ');
    const login = await request(target,{method:'POST',headers:{cookie},
        body:new URLSearchParams({username:'employee-a',password:input.password})});
    requireOk(login.status === 302,'callback-'+login.status);
    const result = new URL(login.headers.get('location'));
    const code = result.searchParams.get('code');
    const state = result.searchParams.get('state');
    requireOk(result.origin+result.pathname === uri.searchParams.get('redirect_uri') &&
        state === uri.searchParams.get('state') && code && result.searchParams.get('iss') === issuer,'pkce');
    const args = {code,state,...userA};
    const grant = await success(await api(owner,'authorization/complete',args),201,'consent');
    requireOk(grant.tools.length === expectedTools,'consent-scope-'+grant.tools.length);
    return (await api(owner,'authorization/complete',args)).status;
}

async function open(pat) {
    await rpc(pat,'initialize',initArgs);
    requireOk(/^mcp_s1_[a-f0-9]{64}$/.test(pat.session),'session');
    const init = await send(pat,'/mcp',{jsonrpc:'2.0',method:'notifications/initialized'},'POST',headers(pat));
    requireOk(init.ok,'notify-'+init.status);
    return (await rpc(pat,'tools/list')).tools.map(t=>t.name).sort();
}

async function execute() {
    const m = {};
    const owner = {token:(await login(desktop,'employee-a','order.check')).access_token};
    await start(owner, userA);
    m.replay = await consent(owner);
    const beginning = now();
    const {tools,releaseDigest} = await success(await api(owner,'capabilities',undefined,'GET'),200,'capabilities');
    requireOk(tools.length === 8,'tools');
    const mint = async (name,selected) => {
        const key = randomUUID();
        const args = {name,tools:selected,releaseDigest,ttlDays:7};
        const pat = await success(await api(owner,'tokens',args,'POST',key),201,'mint-'+name);
        requireOk(/^mcp_pat_v1_[a-f0-9]{32}\.[a-f0-9]{64}$/.test(pat.token),'token');
        const replay = await success(await api(owner,'tokens',args,'POST',key),200,'idempotent');
        requireOk(replay.replay && replay.id === pat.id && !replay.token,'secret-repeated');
        return pat;
    };
    m.wrongScope = (await api(owner,'tokens',{name:'invalid',tools:[{name:'generic__count_orders',
        resources:['public.private']}],releaseDigest},'POST',randomUUID())).status;
    const all = await mint('full',tools);
    const one = await mint('business',tools.filter(r=>r.name === checkName));
    const count = await mint('count',tools.filter(r=>r.name === 'generic__count_orders'));
    const schema = await mint('schema',tools.filter(r=>/__(list_tables|list_views|describe_table)$/.test(r.name)));
    const noCsv = await mint('no-csv',tools.filter(r=>r.name !== 'generic__export_orders_csv'));
    m.tokenLimit = (await api(owner,'tokens',{name:'six',tools,releaseDigest},'POST',randomUUID())).status;
    const list = await success(await api(owner,'tokens',undefined,'GET'),200,'list');
    requireOk(list.length===5 && !JSON.stringify(list).includes('mcp_pat_'),'redaction');
    requireOk((await api(all,'tokens',undefined,'GET')).status === 401,'pat-management');
    // A second authenticated owner must not be able to see or revoke another user's PAT.
    const other = {token:(await login(desktop,'employee-b','')).access_token};
    requireOk((await send(other,'/link',userB)).status === 204,'other-link');
    requireOk((await success(await api(other,'tokens',undefined,'GET'),200,'other-list')).length===0,'foreign-list');
    await success(await api(other,'tokens/'+all.id,undefined,'DELETE'),204,'foreign-revoke');
    requireOk((await api(other,'tokens/'+all.id+'/rotate',{version:1},'POST',randomUUID())).status===409,'foreign-rotate');
    requireOk((await send(other,'/link',undefined,'DELETE')).status===204,'other-unlink');
    await step('issued');
    m.catalog = (await open(all)).length;
    requireOk((await tool(all,'generic__count_orders',{})).count===1,'count');
    m.crossPat = (await rawCall({...one,session:all.session})).status;
    m.crossOAuth = (await rawCall({...owner,session:all.session})).status;
    requireOk((await rawCall({...all,session:owner.session})).status === 404,'oauth-session');
    requireOk((await open(one)).join()===checkName,'business-scope');
    m.direct = (await rawCall(one,'generic__get_orders',{id:own})).status;
    const checked = await tool(one,checkName,{orderId:own,expectedAmount:'10.00'});
    requireOk(checked.result==='match','nested');
    traces.push(checked.traceId);
    requireOk((await open(count)).join()==='generic__count_orders','only-count');
    requireOk((await rawCall(count)).status===403,'no-list');
    requireOk((await tool(count,'generic__count_orders',{})).count===1,'count-only');
    await step('expire');
    requireOk((await tool(all,'generic__count_orders',{})).count===1,'short-session-rebuilt');
    await step('sample');
    const visible = await tool(all,'generic__list_orders',{limit:1000});
    const total = visible.reduce((sum,x)=>sum+Math.round(Number(x.amount)*100),0);
    const csv = await rpc(all,'tools/call',{name:'generic__export_orders_csv',arguments:{limit:1000}});
    const lines = csv.content[0].text.trim().split(/\r?\n/).map(line=>line.split(',').map(x=>x.replace(/^"|"$/g,'')));
    const columns = lines.shift();
    requireOk(visible.length===36 && (await tool(all,'generic__count_orders',{})).count===36 &&
        total===3507217 && columns.length===6 && lines.length===36,'sample-count');
    const byId = new Map(visible.map(row=>[row.id,row]));
    const seen = new Set();
    for (const line of lines) {
        const order = byId.get(line[columns.indexOf('id')]);
        requireOk(order && order.status===line[columns.indexOf('status')] &&
            Number(order.amount)===Number(line[columns.indexOf('amount')]),'sample-csv');
        seen.add(order.id);
    }
    requireOk(seen.size===36,'sample-duplicate');
    const wrong = await tool(one,checkName,{orderId:visible[0].id,expectedAmount:'0.00'});
    requireOk(wrong.result==='mismatch' && wrong.differences.join()==='amount','sample-mismatch');
    traces.push(wrong.traceId);
    m.rows = seen.size;
    await step('scoped');
    input.pods = await step('restart');
    requireOk(new Set(input.pods).size===2,'replicas');
    // Both upstream logins have genuinely expired. Force two Pods to compete
    // for the refresh. No automatic POST retries and no simulated clocks.
    const wait = beginning + 90 - now();
    if (wait > 0) await delay(wait * 1000);
    const same = all.session;
    const values = await Promise.all([tool(all,'generic__count_orders',{}), tool(all,'generic__count_orders',{})]);
    requireOk(values.every(x=>x.count===1) && same===all.session,'after-expiry');
    m.renewals = values.length;
    await step('renewed');
    await reads(all,own,[foreign,otherTenant,noTenant],true);
    const fullTable = await tool(all,'generic__describe_table',{tableName:'orders'});
    requireOk(fullTable.Permissions.CanRead===true && !fullTable.Permissions.CanInsert,'full-columns');
    requireOk((await open(schema)).length===3,'metadata-only');
    requireOk((await tool(schema,'generic__list_tables',{})).length===1,'tables');
    requireOk((await tool(schema,'generic__list_views',{})).length===0,'views');
    const table = await tool(schema,'generic__describe_table',{tableName:'orders'});
    requireOk(table.Columns.length===6 && table.Permissions.CanRead===false &&
        ['CanInsert','CanUpdate','CanDelete'].every(k=>table.Permissions[k]===false),'columns');
    requireOk((await rawCall(schema)).status===403,'metadata-no-read');
    requireOk((await open(noCsv)).length===7,'no-csv');
    requireOk((await rawCall(noCsv,'generic__export_orders_csv',{})).status===403,'export');
    const key = randomUUID();
    const path = 'tokens/'+count.id+'/rotate';
    const candidate = await success(await api(owner,path,{version:1},'POST',key),201,'rotate');
    requireOk(candidate.version===2 && candidate.token!==count.token,'generation');
    const replay = await success(await api(owner,path,{version:1},'POST',key),200,'replay');
    requireOk(replay.id===candidate.id && !replay.token,'rotate-twice');
    requireOk((await api(owner,path,{version:1},'POST',randomUUID())).status===409,'stale-rotate');
    m.rotated = (await rawCall(count)).status;
    requireOk((await open(candidate)).join()==='generic__count_orders','rotate-rights');
    requireOk((await send(candidate,'/mcp',undefined,'DELETE',headers(candidate))).status===204,'end');
    requireOk((await rawCall(candidate)).status===404,'old-handle');
    delete candidate.session;
    await open(candidate);
    for (let i=0;i<2;i++) await success(await api(owner,'tokens/'+candidate.id,undefined,'DELETE'),204,'revoke');
    m.revoked = (await rawCall(candidate)).status;
    await step('disable',traces);
    m.disabled = (await rawCall(all)).status;
    requireOk((await tool(owner,'generic__count_orders',{})).count===1,'desktop');
    await step('enable');
    m.recovered = (await tool(all,'generic__count_orders',{})).count;
    await success(await api(owner,'authorization',undefined,'DELETE'),204,'revoke-all');
    m.revokedAll = (await rawCall(all)).status;
    requireOk((await rawCall(one)).status===401,'also-revoked');
    await step('clean');
    return m;
}
