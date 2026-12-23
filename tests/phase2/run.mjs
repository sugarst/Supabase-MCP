// Isolated Docker Desktop only. No kubeconfig, host ports or production credentials.
import {spawnSync} from 'node:child_process';
import {generateKeyPairSync,randomBytes,randomUUID,sign,createHmac,createHash} from 'node:crypto';
import {readFileSync} from 'node:fs';
import {resolve} from 'node:path';
import assert from 'node:assert/strict';

const root='artifacts/phase2/';
const file=path=>readFileSync(path,'utf8');
const lab=process.env.MCP_LAB;
if(lab)assert(/^mcp-p0-[a-f0-9]{8}$/.test(lab));
const id='order-test-'+randomBytes(5).toString('hex');
const random=()=>randomBytes(32).toString('hex');
const password=random(), auditPassword=random(), secret=random(), ingress=random();
const runtime='mcr.microsoft.com/dotnet/aspnet:10.0.16';
const inspector='ghcr.io/modelcontextprotocol/inspector@sha256:d4fda7b69cb8ae4cd9d3ac5b24bea59defc0555b59f90c9b5197c92968f65af1';
const json=JSON.stringify, containers=[];
const name=alias=>id+'-'+alias;
const redact=s=>s.replaceAll(password,'***').replaceAll(auditPassword,'***').replaceAll(secret,'***')
    .replace(/session_id="[^"]*"/g,'session_id=***').replace(/eyJ[\w.-]+/g,'***').replace(/[0-9a-f]{64}/gi,'***');
const flags=env=>Object.keys(env).flatMap(k=>['-e',k]);
const mount=(path,to)=>['--mount','type=bind,src='+resolve(path)+',dst='+to+',readonly'];
function docker(args,input,env={}) {
    const p=spawnSync('docker',args,{input,encoding:'utf8',timeout:100000,env:{...process.env,...env}});
    if(p.status!==0) throw Error(redact((p.stderr||p.error?.message||'docker error').slice(-1300)));
    return (p.stdout+(args[0]==='logs'?p.stderr:'')).trim();
}
function start(alias,image,env={},args=[],cmd=[]) {
    containers.push(docker(['run','-d','--name',name(alias),'--network',id,'--network-alias',alias,
        ...flags(env),...args,image,...cmd],undefined,env));
}
const exec=(alias,cmd,input,env={})=>docker(['exec','-i',...flags(env),name(alias),...cmd],input,env);
const sql=body=>exec('db',['psql','-XqAt','-v','ON_ERROR_STOP=1','-U','postgres'],body);
const client=(source,env={})=>exec('client',['node','--input-type=module'],source,env);
const request=(url,options={})=>client(
    'const r=await fetch(process.env.URL,JSON.parse(process.env.OPTIONS));if(!r.ok)throw Error("HTTP "+r.status);console.log(await r.text())',
    {URL:url,OPTIONS:json(options)});
async function ready(check){
    for(let i=0;i<36;i++) {
        try {check();return;} catch(e){if(i===35)throw e;}
        const exited=docker(['ps','-a','--filter','network='+id,'--filter','status=exited','--format','{{.Names}}']);
        if(exited)throw Error('Stopped: '+exited);
        await new Promise(r=>setTimeout(r,500));
    }
}

const {publicKey,privateKey}=generateKeyPairSync('rsa',{modulusLength:2048});
const kid=randomUUID();
const publicKeys=json({keys:[{...publicKey.export({format:'jwk'}),alg:'RS256',use:'sig',kid}]});
const exp=Math.floor(Date.now()/1000)+600;
const encode=o=>Buffer.from(json(o)).toString('base64url');
const jwt=claims=>{
    const input=encode({alg:'RS256',kid,typ:'JWT'})+'.'+encode({iss:'https://api/issuer',exp,...claims});
    return input+'.'+sign('sha256',Buffer.from(input),privateKey).toString('base64url');
};
const anonPayload=encode({alg:'HS256',typ:'JWT'})+'.'+encode({role:'anon',exp});
const anon=anonPayload+'.'+createHmac('sha256',secret).update(anonPayload).digest('base64url');
const url='https://api/auth/v1';
const certificate=['--mount','type=volume,src='+id+',dst=/cert,volume-subpath=cert,readonly'];
const conn=(username,pw)=>'Host=db;Database=postgres;Username='+username+';Password='+pw+';SSL Mode=Disable';
if(!lab)for(const [binary,hash] of Object.entries({
    'aigw-linux-amd64':'280b44c60dde886b34cf8350c0e364e4907669deabdf1c041352a1ee9f967fdd',
    envoy:'1d64506e25c1844f146162ddb2ece7010fa4e784faddb40a079021491f1f03cc'
})) assert.equal(createHash('sha256').update(readFileSync(root+binary)).digest('hex'),hash);
assert.equal(docker(['context','show']),'desktop-linux');
assert(!process.env.DOCKER_HOST,'unset DOCKER_HOST to use local Docker Desktop');
const build=(file,dir)=>docker(['build','-q','--platform','linux/amd64','--network','none','-f',file,root+dir]);
const genericImage=build('deploy/k3s/Runtime.Dockerfile','generic');
const orderImage=build('samples/OrderMcp/Runtime.Dockerfile','order');
if(lab){
    const info=JSON.parse(docker(['inspect',lab]))[0];
    assert.deepEqual(Object.keys(info.NetworkSettings.Networks),[lab]);
    assert(JSON.parse(docker(['network','inspect',lab]))[0].Internal);
}
docker(['network','create','--internal',id]);
try {
    docker(['volume','create',id]);
    const workload=random(), exchange=random();
    if(lab)start('kc','quay.io/keycloak/keycloak:26.8.1',{KC_BOOTSTRAP_ADMIN_USERNAME:'admin',
        KC_BOOTSTRAP_ADMIN_PASSWORD:password,KC_HOSTNAME:'https://api',KC_HTTP_ENABLED:'true'},[],['start-dev']);
    start('client',inspector,{},['--entrypoint','node'],['-e','setInterval(()=>{},60000)']);
    start('db','postgres:17-alpine',{POSTGRES_PASSWORD:password});
    await ready(()=>exec('db',['psql','-h','127.0.0.1','-U','postgres','-XAtq','-c','select 1'],undefined,{PGPASSWORD:password}));
    for(const migration of ['000_local_seed','001_exposed_tables','002_readonly_role','003_rls_policies',
        '005_read_only_launch','optional/006_select_rows','optional/007_order_writes'])sql(file('docs/migrations/'+migration+'.sql'));
    sql("create role mcp_gateway login noinherit password '"+password+"'; grant authenticated to mcp_gateway;"+
        "alter role mcp_readonly password '"+password+"'; create role service_role nologin bypassrls;");
    sql(file('docs/migrations/009_tool_rbac.sql'));
    const migration=file('docs/migrations/010_audit_events.sql');
    assert.match(migration,/commit;\s*$/i);
    sql(migration.replace(/commit;\s*$/i,'rollback;'));
    assert.equal(sql("select to_regclass('mcp_private.audit_events') is null and to_regrole('mcp_audit_writer') is null;"),'t');
    sql(migration);
    sql("create role mcp_audit_login login password '"+auditPassword+"'; grant mcp_audit_writer to mcp_audit_login;"+
        "update public.mcp_exposed_tables set allow_write=true where table_name='orders';");
    assert.equal(sql("select has_table_privilege('mcp_audit_login','mcp_private.audit_events','SELECT,UPDATE,DELETE,TRUNCATE') "+
        "or has_table_privilege('mcp_audit_login','public.orders','SELECT,INSERT,UPDATE,DELETE') "+
        "or has_any_column_privilege('authenticated','mcp_private.audit_events','SELECT,INSERT,UPDATE');"),'f');
    start('auth','supabase/gotrue:v2.200.0',{GOTRUE_API_HOST:'0.0.0.0',GOTRUE_API_PORT:'9999',
        API_EXTERNAL_URL:url,GOTRUE_SITE_URL:'https://api',GOTRUE_DB_DRIVER:'postgres',
        GOTRUE_DB_DATABASE_URL:'postgres://postgres:'+password+'@db:5432/postgres?search_path=auth',
        GOTRUE_JWT_SECRET:secret,GOTRUE_JWT_ISSUER:url,GOTRUE_JWT_AUD:'authenticated',
        GOTRUE_JWT_DEFAULT_GROUP_NAME:'authenticated',GOTRUE_EXTERNAL_EMAIL_ENABLED:'true',GOTRUE_MAILER_AUTOCONFIRM:'true'});
    start('rest','public.ecr.aws/supabase/postgrest:v16.8',{PGRST_DB_URI:'postgres://mcp_gateway:'+password+'@db:5432/postgres',
        PGRST_JWT_SECRET:secret,PGRST_JWT_AUD:'authenticated',PGRST_DB_SCHEMAS:'public'});
    docker(['run','--rm','--network','none','-v',id+':/tls','mcr.microsoft.com/dotnet/sdk:10.0.405',
        'openssl','req','-x509','-newkey','rsa:2048','-nodes','-subj','/CN=api','-addext','subjectAltName=DNS:api',
        '-days','1','-keyout','/tls/key','-out','/tls/cert']);
    await ready(()=>request('http://auth:9999/health'));
    const users=['alice','bob'].map((who,i)=>{
        const data=JSON.parse(request('http://auth:9999/signup',{method:'POST',headers:{'content-type':'application/json'},
            body:json({email:who+'@example.com',password})})).access_token;
        assert.equal(JSON.parse(Buffer.from(data.split('.')[0],'base64url')).alg,'HS256');
        const sub=JSON.parse(Buffer.from(data.split('.')[1],'base64url')).sub;
        assert.match(sub,/^[0-9a-f-]{36}$/);
        const order=randomUUID();
        sql("insert into public.orders(id,user_id,status,amount) values ('"+order+"','"+sub+"','paid',"+(10+i)+");");
        return {data,sub,order,exp,grant:random(),generic:random()};
    });
    const writer=users[0];
    const grant="insert into mcp_private.tool_roles values ('"+url+"','"+writer.sub+"','writer');";
    sql(grant);
    if(lab)start('broker.test',inspector,{ISSUER:'https://api/realms/mcp',RESOURCE:'https://gateway.test/mcp',
        AUTH_URL:url,EXCHANGE_CLIENT:'exchange',WEB_CLIENT:'desktop',EXCHANGE_SECRET:exchange,
        WORKLOAD_KEY:workload,ANON_KEY:anon,GATEWAY:'http://lab:30080/mcp',GENERIC:'http://generic:8080/mcp',
        ISOLATED_LAB:'1',NODE_EXTRA_CA_CERTS:'/cert'},['--entrypoint','node',...certificate,
        ...mount('src/GenericMcp.Delegation/server.mjs','/adapter.mjs')],['/adapter.mjs']);
    else start('broker.test',inspector,{SESSIONS:json(users),PUBLIC_KEYS:publicKeys},
        ['--entrypoint','node',...mount('tests/phase2/broker.mjs','/broker.mjs')],['/broker.mjs']);
    start('api','nginx:1.30.9-alpine',{},['-v',id+':/tls:ro',...mount(lab?'tests/p0/nginx.conf':'tests/phase2/nginx.conf','/etc/nginx/conf.d/default.conf')]);
    const base={SSL_CERT_FILE:'/cert',DOTNET_ENVIRONMENT:'Development',Logging__LogLevel__Default:'Warning',
        Logging__LogLevel__GenericMcp:'Information'};
    start('generic',genericImage,{...base,Auth__Supabase__Issuer:url,Auth__Supabase__TokenValidation:'AuthServer',
        Supabase__Url:'https://api',Supabase__AnonKey:anon,Features__Extended:'true',Features__Crud__Write:'true',
        Database__ReadOnlyConnectionString:conn('mcp_readonly',password),Confirmation__Secret:random(),
        ASPNETCORE_URLS:'http://+:8080;http://+:8082',Audit__OrderIngressKey:ingress,Audit__Required:'true',Audit__ConnectionString:conn('mcp_audit_login',auditPassword),Audit__CorrelationKey:random()},
        certificate);
    start('order.test',orderImage,{...base,Audit__OrderIngressKey:ingress,Delegation__Issuer:'https://api/issuer',Delegation__JwksUrl:'https://api/jwks',
        ...(lab?{Delegation__Issuer:'https://api/realms/mcp',Delegation__JwksUrl:'https://api/realms/mcp/protocol/openid-connect/certs',
            Delegation__WorkloadKey:workload,Delegation__ExchangeClient:'exchange'}:{}),Delegation__Endpoint:'https://api/mcp'},certificate);
    await ready(()=>request('http://generic:8080/healthz'));
    await ready(()=>request('http://order.test:8080/healthz'));
    if(lab){
        // Only the two backends share a network with the cluster node.
        for(const alias of ['broker.test','order.test'])docker(['network','connect',lab,name(alias)]);
        const {verifyLab}=await import('../p0/suite.mjs');
        await verifyLab({lab,users,client,request,ready,docker,name,sql,password,exchange,exec,file});
    }else{
    start('gateway',runtime,{PUBLIC_KEYS:publicKeys,AIGW_MCP_SESSION_ENCRYPTION_SEED:random(),AIGW_FILE_ID_ENCRYPTION_SEED:random()},
        [...mount(root+'aigw-linux-amd64','/bin-aigw'),...mount(root+'envoy','/bin-envoy'),
        ...mount('tests/phase2/route.yaml','/route.yaml'),...mount('tests/phase2/gateway.sh','/gateway.sh')],
        ['sh','/gateway.sh']);
    await ready(()=>client("if((await fetch('http://gateway:1975/mcp',{method:'POST'})).status!==401)throw Error('gateway not ready')"));
    console.log('PASS temporary HS256 logins, migration 010, scoped audit writer, Host and Order ready');
    client(`for(const [port,code] of [[8080,404],[8082,401]]){
        const r=await fetch('http://generic:'+port+'/internal/order-audit',{method:'POST'});
        if(r.status!==code) throw Error('audit port boundary '+r.status);
    }
    if((await fetch('http://generic:8080/mcp',{method:'POST'})).status!==401) throw Error('missing auth guard');`);
    assert.equal(sql("select count(*) from mcp_private.audit_events where tool='auth/access' and outcome='denied';"),'1');
    client(`const {subject,grant}=JSON.parse(process.env.PROBE);
    for (const [sub,tool] of [[subject,'list_orders'],['wrong-subject','get_orders']]) {
        const r=await fetch('http://broker.test:8080/mcp',{method:'POST',
            headers:{'x-order-grant':grant,'x-order-subject':sub},
            body:JSON.stringify({method:'tools/call',params:{name:tool,arguments:{id:subject}}})});
        if(r.status!==403) throw Error('delegation not scoped');
    }`,{PROBE:json({subject:writer.sub,grant:writer.grant})});
    const actors=users.map(({sub,generic,grant,order})=>{
        const claims={sub,aud:'https://gateway.test/mcp',scope:'generic.read order.check',pilot:'enabled'};
        return {generic,order,access:jwt(claims),restricted:jwt({...claims,pilot:'disabled'}),
            wrong:jwt({...claims,aud:'wrong'}),orderToken:jwt({sub,aud:'order-mcp',scope:'order.check',order_grant:grant})};
    });
    const issued=actors.map(({access,restricted,generic,orderToken})=>({tokens:[access,restricted],generic,orderToken}));
    start('edge',inspector,{ISSUED:json(issued)},['--entrypoint','node',...mount('tests/phase2/edge.mjs','/edge.mjs')],['/edge.mjs']);
    await ready(()=>client("if((await fetch('http://edge:8080/mcp',{method:'POST'})).status!==401)throw Error('edge not ready')"));
    const external=actors.map(({access,restricted,wrong,order})=>({access,restricted,wrong,order}));
    const count=()=>Number(sql('select count(*) from orders;'));
    const before=count();
    console.log(client(file('tests/phase2/client.mjs'),{ACTORS:json(external)}));
    assert.equal(sql("select count(*) from mcp_private.audit_events where service='order';"),'6');
    const write=op=>client(file('tests/phase2/write.mjs'),{TOKEN:writer.data,OP:op});
    sql('revoke usage on schema mcp_private from mcp_audit_writer;');
    write('deny');
    assert.equal(count(),before);
    assert.equal(sql("select count(*) from mcp_private.consumed;"),'0');
    sql('grant usage on schema mcp_private to mcp_audit_writer;');
    write('allow');
    assert.equal(count(),before+1);
    assert.equal(sql("select count(*) from orders where status='phase2-audit-marker' and user_id='"+writer.sub+"';"),'1');
    assert.equal(sql("select count(*) from mcp_private.audit_events a join mcp_private.audit_events b using(call_id) "+
        "where a.outcome='intent' and b.outcome='ok' and a.confirmation_ref=b.confirmation_ref and a.tool='insert_orders';"),'1');
    assert.equal(sql("select count(distinct actor_ref) from mcp_private.audit_events where tool='get_orders' and trace_id is not null;"),'2');
    assert.equal(sql("select count(*) from mcp_private.audit_events where tool='get_orders';"),'6');
    assert.equal(sql("select count(distinct a.call_id) from mcp_private.audit_events a join mcp_private.audit_events b using(trace_id) "+
        "where a.service='order' and a.tool='check_order' and a.outcome='ok' and b.service='generic' and b.tool='get_orders';"),'6');
    assert.equal(sql("select count(distinct trace_id) from mcp_private.audit_events where service='order';"),'6');
    console.log('PASS private audit ingress, auth rejection, 6 correlated Order/Generic traces with one lookup each');
    // Simulate loss of the result record after a successful business commit.
    sql("alter table mcp_private.audit_events add constraint test_outage check "+
        "(tool<>'insert_orders' or phase<>'result') not valid;");
    write('result-outage');
    assert.equal(count(),before+2);
    assert.equal(sql("select count(*) from mcp_private.consumed;"),'2');
    assert.equal(sql("select count(*) from mcp_private.audit_events a where phase='intent' and not exists "+
        "(select 1 from mcp_private.audit_events b where b.call_id=a.call_id and b.service=a.service and b.phase='result');"),'1');
    sql('alter table mcp_private.audit_events drop constraint test_outage;');
    console.log('PASS committed write survives result outage, one open intent and no duplicate DML');
    const records=sql('select row_to_json(a) from mcp_private.audit_events a;');
    for(const marker of [...sql('select nonce from mcp_private.consumed;').split(/\r?\n/),'eyJ','phase2-audit-marker',ingress,...users.flatMap(u=>[u.sub,u.order,u.grant,u.generic])])assert(!records.includes(marker));
    console.log('PASS audit outage blocks DML, recovery and write correlation, two distinct actors, no raw identifiers');
    docker(['restart','-t','2',name('gateway')]);
    await ready(()=>client("if((await fetch('http://edge:8080/mcp',{method:'POST'})).status!==401)throw Error('gateway restart')"));
    console.log(client(file('tests/phase2/client.mjs'),{ACTORS:json(external),RECONNECT:'1'}));
    }
} catch(error) {
    console.error(redact(error.message));
    for(const alias of (lab?['broker.test','order.test','generic']:['gateway','broker.test','order.test','generic','auth','rest'])) {
        try {console.error(alias,redact(docker(['logs','--tail','35',name(alias)])).split('\n')
            .filter(l=>/rejected|denied|Exception|ERROR|error|fail|startup|listening|invalid|warn|ready|refused/i.test(l)).slice(-7).join('\n').slice(-850));} catch {}
    }
    process.exitCode=1;
} finally {
    for(const args of [...containers.reverse().map(c=>['rm','-fv',c]),['network','rm',id],['volume','rm',id]]){
        try{docker(args);} catch(e){console.error('Cleanup failed for '+id,redact(e.message));process.exitCode=1;}
    }
}
