import {spawnSync} from 'node:child_process';
import assert from 'node:assert/strict';

const kc='http://kc:8080';
const token='/protocol/openid-connect/token';
const realm=kc+'/realms/mcp';
const form=fields=>({method:'POST',body:new URLSearchParams(fields).toString(),
    headers:{'content-type':'application/x-www-form-urlencoded'}});
const post=(value,access)=>({method:'POST',headers:{authorization:'Bearer '+access,
    'content-type':'application/json'},body:JSON.stringify(value)});
const mapper=(name,protocolMapper,config)=>({name,protocol:'openid-connect',protocolMapper,
    config:{'access.token.claim':'true','introspection.token.claim':'true',...config}});
const subject=mapper('sub','oidc-sub-mapper',{});
const audience=(name,custom=false)=>mapper(name,'oidc-audience-mapper',
    {[custom?'included.custom.audience':'included.client.audience']:name});
const scope=name=>({name,protocol:'openid-connect',attributes:{'include.in.token.scope':'true'}});
const base={protocol:'openid-connect',defaultClientScopes:[],optionalClientScopes:[],fullScopeAllowed:false};
export function configuration(password,exchange){
    return {realm:'mcp',enabled:true,sslRequired:'none',accessTokenLifespan:600,
        clientScopes:['generic.read','order.check','generic.write'].map(scope),
        clients:[
            {...base,clientId:'desktop',publicClient:true,directAccessGrantsEnabled:false,
                standardFlowEnabled:true,redirectUris:['https://desktop.test/callback'],
                attributes:{'pkce.code.challenge.method':'S256'},
                defaultClientScopes:['generic.read'],optionalClientScopes:['order.check','generic.write'],
                protocolMappers:[subject,audience('https://gateway.test/mcp',true),audience('exchange'),
                    mapper('writer','oidc-usermodel-attribute-mapper',{'user.attribute':'writer','claim.name':'writer','jsonType.label':'String'}),
                    mapper('pilot','oidc-usermodel-attribute-mapper',{'user.attribute':'pilot','claim.name':'pilot','jsonType.label':'String'})]},
            {...base,clientId:'exchange',secret:exchange,attributes:{'standard.token.exchange.enabled':'true',
                'access.token.lifespan':'55'},optionalClientScopes:['order.check'],
                protocolMappers:[subject,audience('order-mcp')]},
            {...base,clientId:'order-mcp',bearerOnly:true},
            {...base,clientId:'wrong',publicClient:true,directAccessGrantsEnabled:true}],
        users:['employee-a','employee-b'].map(username=>({username,enabled:true,attributes:{pilot:['enabled'],writer:[username==='employee-a'?'enabled':'disabled']},
            email:username+'@example.org',firstName:username,lastName:'Test',emailVerified:true,
            credentials:[{type:'password',value:password,temporary:false}]}))};
}

export async function verifyLab({lab,users,client,request,ready,docker,name,sql,password,exchange,exec,file,tls,writer,grant,workload,publishExchange}){
    await ready(()=>request(kc+'/realms/master'));
    // The master admin token can expire during a cold proxy rollout. Authorize
    // bootstrap, key rotation and logout independently, never extend the lab TTL.
    const getAdmin=()=>JSON.parse(request(kc+'/realms/master'+token,form({grant_type:'password',client_id:'admin-cli',
        username:'admin',password}))).access_token;
    const admin=getAdmin();
    request(kc+'/admin/realms',post(configuration(password,exchange),admin));
    // Publish the next RSA key before increasing its priority. No private key is exported.
    const adminUrl=kc+'/admin/realms/mcp';
    const get=path=>JSON.parse(request(adminUrl+path,{headers:{authorization:'Bearer '+admin}}));
    const component={name:'next-rsa',providerId:'rsa-generated',providerType:'org.keycloak.keys.KeyProvider',
        parentId:get('').id,config:{priority:['1'],enabled:['true'],active:['true'],algorithm:['RS256'],keySize:['2048']}};
    request(adminUrl+'/components',post(component,admin));
    const next=get('/components?type=org.keycloak.keys.KeyProvider').find(c=>c.name===component.name);
    assert(next);
    const keys=JSON.parse(request(realm+'/protocol/openid-connect/certs'));
    const ip=alias=>JSON.parse(docker(['inspect',name(alias)]))[0].NetworkSettings.Networks[lab].IPAddress;
    const probe=action=>{
        const p=spawnSync(process.env.LAB_PYTHON??'python',['tests/p0/routes.py',action],{encoding:'utf8',
            input:JSON.stringify({keys,adapter:ip('broker.test'),backend:ip('api'),tls,writes:process.env.MCP_MRTR==='1'}),timeout:210000});
        if(p.status!==0)throw Error(p.stderr?.slice(-600)??'cluster probe failed');
        console.log(p.stdout.trim());
    };
    probe('setup');
    probe('verify');
    const pem=exec('api',['cat','/tls/ca.crt']);
    exec('client',['sh','-c','cat >/tmp/ca'],pem);
    const login=(username,scope='order.check',client_id='desktop')=>client_id==='desktop'
        ? client(file('tests/p0/login.mjs'),{NODE_EXTRA_CA_CERTS:'/tmp/ca',USER:username,PASSWORD:password,SCOPE:scope})
        : JSON.parse(request(realm+token,
        form({client_id,username,password,grant_type:'password',...(scope?{scope}:{})}))).access_token;
    const actors=users.map((u,i)=>{
        const username=['employee-a','employee-b'][i];
        return {order:u.order,email:['alice','bob'][i]+'@example.com',access:login(username),restricted:login(username,''),
            wrong:login(username,'','wrong')};
    });
    console.log('PASS Keycloak realm, confidential exchange client, two independent logins');
    const run=source=>client(source,{ACTORS:JSON.stringify(actors),PASSWORD:password,NODE_EXTRA_CA_CERTS:'/tmp/ca',
        PILOT:'https://api/pilot/mcp'});
    console.log(run(file('tests/p0/link.mjs')));
    // Bounded cold-start probe only. Never retry business tool calls.
    await ready(()=>run(`import {Client} from '@modelcontextprotocol/sdk/client/index.js';
        import {StreamableHTTPClientTransport} from '@modelcontextprotocol/sdk/client/streamableHttp.js';
        const c=new Client({name:'readiness',version:'1'});
        const headers={authorization:'Bearer '+JSON.parse(process.env.ACTORS)[0].access};
        try {
            await c.connect(new StreamableHTTPClientTransport(new URL(process.env.PILOT),{requestInit:{headers}}));
            if((await c.listTools()).tools.length!==8)throw Error('pilot catalog not ready');
        } finally {await c.close();}`));
    console.log(run(file('tests/phase2/client.mjs')));
    assert.equal(sql("select count(*) from mcp_private.audit_events where tool='get_orders' and outcome='ok';"),'6');
    console.log('PASS gateway data plane, exchanged Order tokens and six user-scoped reads');
    const kid=t=>JSON.parse(Buffer.from(t.split('.')[0],'base64url')).kid;
    next.config.priority=['500'];
    request(adminUrl+'/components/'+next.id,{...post(next,getAdmin()),method:'PUT'});
    const rotated=login('employee-a');
    assert(kid(rotated)!==kid(actors[0].access) && keys.keys.some(k=>k.kid===kid(rotated)));
    actors[0].access=rotated;
    run(`const a=JSON.parse(process.env.ACTORS)[0];
        const r=await fetch('https://api/pilot/link',{method:'POST',headers:{authorization:'Bearer '+a.access,
            'content-type':'application/json'},body:JSON.stringify({email:a.email,password:process.env.PASSWORD})});
        if(r.status!==204)throw Error('link rotated session '+r.status);`);
    console.log(run(file('tests/phase2/client.mjs')));
    assert.equal(sql("select count(*) from mcp_private.audit_events where tool='get_orders' and outcome='ok';"),'12');
    assert.equal(sql("select count(distinct a.trace_id) from mcp_private.audit_events a join mcp_private.audit_events b using(trace_id) "+
        "where a.service='order' and a.outcome='ok' and b.tool='get_orders';"),'12');
    console.log('PASS overlapping RSA rotation, old and new sessions, 12 correlated reads');
    // Rotate the actual confidential client. Reject the retired credential before activation.
    const current=JSON.parse(request(adminUrl+'/clients?clientId=exchange',{headers:{authorization:'Bearer '+getAdmin()}}))[0];
    const nextSecret=JSON.parse(request(adminUrl+'/clients/'+current.id+'/client-secret',post({},getAdmin()))).value;
    assert(nextSecret && nextSecret!==exchange);
    const probeCredential=`const r=await fetch(process.env.PILOT,{method:'POST',
        headers:{authorization:'Bearer '+JSON.parse(process.env.ACTORS)[0].access,'content-type':'application/json',
            accept:'application/json, text/event-stream'},
        body:JSON.stringify({jsonrpc:'2.0',id:1,method:'initialize',params:{protocolVersion:'2025-11-25',
            capabilities:{},clientInfo:{name:'rotation',version:'1'}}})});
        console.log(r.status);`;
    assert.equal(run(probeCredential),'403');
    publishExchange(nextSecret);
    await ready(()=>assert.equal(run(probeCredential),'200'));
    console.log('PASS prior exchange credential rejected and replacement activated');
    const {production}=await import('../p1/suite.mjs');
    await production({actors,run,login,sql,client,request,ready,docker,name,exec,file,writer,grant,password,workload,exchange:nextSecret});
    run(`const a=JSON.parse(process.env.ACTORS)[0];
        const headers={authorization:'Bearer '+a.access};
        if((await fetch('https://api/pilot/link',{method:'DELETE',headers})).status!==204)throw Error('unlink');
        if((await fetch(process.env.PILOT,{method:'POST',headers})).status!==403)throw Error('unlinked access');`);
    const b=JSON.parse(Buffer.from(actors[1].access.split('.')[1],'base64url'));
    request(kc+'/admin/realms/mcp/users/'+b.sub+'/logout',post({},getAdmin()));
    run(`const headers={authorization:'Bearer '+JSON.parse(process.env.ACTORS)[1].access};
        if((await fetch(process.env.PILOT,{method:'POST',headers})).status!==403)throw Error('revoked access');`);
    console.log('PASS unlink and Keycloak session revocation');
    const outage=Date.now();
    docker(['stop','-t','1',name('broker.test')]);
    run(`const r=await fetch(process.env.PILOT,{method:'POST',headers:{
            authorization:'Bearer '+JSON.parse(process.env.ACTORS)[0].restricted}});
        if(![502,503,504].includes(r.status))throw Error('adapter outage '+r.status);`);
    client(file('tests/p1/load.mjs'),{DATA:writer.data,ORDER:writer.order,MODE:'rollback'});
    console.log('PASS legacy read-only fallback with new HS256 session, ms',Date.now()-outage);
    docker(['start',name('broker.test')]);
    await ready(()=>run(`const r=await fetch(process.env.PILOT,{method:'POST',headers:{
            authorization:'Bearer '+JSON.parse(process.env.ACTORS)[0].restricted}});
        if(r.status!==403)throw Error('lost binding '+r.status);`));
    console.log('PASS adapter outage fails closed, volatile bindings invalidated after restart');
}
