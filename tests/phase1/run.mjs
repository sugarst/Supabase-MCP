// Run from the repository root after publishing the Host to artifacts/phase1-host.
// No external ports, volumes shared with other deployments, or existing credentials.
import { spawnSync } from 'node:child_process';
import { generateKeyPairSync, randomBytes, createHmac } from 'node:crypto';
import { readFileSync, existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
import assert from 'node:assert/strict';

const json = JSON.stringify;
const id = 'mcp-test-' + randomBytes(5).toString('hex');
const containers = [];
const password = randomBytes(24).toString('hex');
const secret = randomBytes(32).toString('hex');
const signing = generateKeyPairSync('ec', {namedCurve:'P-256'});
const key = {kid:crypto.randomUUID(), alg:'ES256', use:'sig'};
const ec = {...key,...signing.privateKey.export({format:'jwk'}),key_ops:['sign','verify']};
const sym = {kty:'oct',alg:'HS256',k:Buffer.from(secret).toString('base64url'),use:'sig',key_ops:['verify']};
function legacy(role) {
    const input = [{alg:'HS256',typ:'JWT'}, {role,exp:Math.floor(Date.now()/1000)+1800}]
        .map(x=>Buffer.from(json(x)).toString('base64url')).join('.');
    return input+'.'+createHmac('sha256',secret).update(input).digest('base64url');
}
const anon = legacy('anon'), admin = legacy('service_role');
const redact = s => s.replaceAll(password,'***').replaceAll(secret,'***').replaceAll(ec.d,'***')
    .replaceAll(sym.k,'***').replace(/eyJ[\w.-]+/g,'***');
function docker(args, input, env = {}) {
    const r = spawnSync('docker', args, {input, env:{...process.env, ...env}, encoding:'utf8', timeout:90000});
    if (r.status !== 0) throw Error(redact((r.stderr || r.error?.message || 'docker failed').slice(-1200)));
    return (r.stdout + (args[0]==='logs' ? r.stderr : '')).trim();
}
const flags = env => Object.keys(env).flatMap(name=>['-e',name]);
const name = alias => id+'-'+alias;
function start(alias, image, env={}, args=[], cmd=[]) {
    const cid = docker(['run','-d','--name', name(alias),'--network',id,'--network-alias',alias,
        ...flags(env),...args,image,...cmd],undefined,env);
    containers.push(cid);
}
const exec = (alias,cmd,input,env={}) => docker(['exec','-i',...flags(env),name(alias),...cmd],input,env);
const sql = input => exec('db',['psql','-X','-v','ON_ERROR_STOP=1','-U','postgres','-qAt'],input);
const file = path => readFileSync(path,'utf8');
const client = (source, env={}) => exec('client',['node','--input-type=module'],source,env);
const request = (url, opts={}) => client(
    'const r=await fetch(process.env.URL,JSON.parse(process.env.OPTS)); if(!r.ok)throw Error("HTTP "+r.status+" "+(await r.text()).slice(0,180)); console.log(await r.text())',
    {URL:url,OPTS:json(opts)});
const form = body => ({method:'POST',body:new URLSearchParams(body).toString(),
    headers:{'Content-Type':'application/x-www-form-urlencoded'}});
const post = (body, token) => ({method:'POST',body:json(body),headers:{'Content-Type':'application/json',
    ...(token ? {Authorization:'Bearer '+token} : {})}});
async function ready(label, check) {
    for(let i=0;;i++) {
        try { if(check()) return; } catch(e) { if(i===60) throw e; }
        const stopped=docker(['ps','-a','--filter','network='+id,'--filter','status=exited','--format','{{.Names}}']);
        if (stopped) throw Error('Stopped: '+stopped);
        if(i===60) throw Error('timeout: '+label);
        await new Promise(resolve=>setTimeout(resolve,700));
    }
}
function tokens() {
    const kc = 'http://kc:8080';
    const token = '/protocol/openid-connect/token';
    const master = JSON.parse(request(kc+'/realms/master'+token,
        form({client_id:'admin-cli',grant_type:'password',username:'admin',password}))).access_token;
    const users = ['alice','bob'];
    request(kc+'/admin/realms', post({realm:'mcp',enabled:true,sslRequired:'none',
        clients:[{clientId:'mcp',publicClient:true,directAccessGrantsEnabled:true,protocol:'openid-connect',
            protocolMappers:[
                {name:'aud',protocol:'openid-connect',protocolMapper:'oidc-audience-mapper',
                    config:{'included.custom.audience':'authenticated','access.token.claim':'true'}},
                {name:'role',protocol:'openid-connect',protocolMapper:'oidc-hardcoded-claim-mapper',
                    config:{'claim.name':'role','claim.value':'authenticated','jsonType.label':'String','access.token.claim':'true'}}
            ]},
            {clientId:'directory',secret:password,serviceAccountsEnabled:true,protocol:'openid-connect'}],
        users:users.map(username=>({username,enabled:true,email:username+'@example.com',firstName:username,
            lastName:'Tester',emailVerified:true,credentials:[{type:'password',value:password,temporary:false}]}))
    },master));
    const realm = kc+'/admin/realms/mcp';
    const get = path=>JSON.parse(request(realm+path,{headers:{Authorization:'Bearer '+master}}));
    const directory = get('/clients?clientId=directory')[0].id;
    const account = get('/clients/'+directory+'/service-account-user').id;
    const management = get('/clients?clientId=realm-management')[0].id;
    request(realm+'/users/'+account+'/role-mappings/clients/'+management,
        post([get('/clients/'+management+'/roles/view-users')],master));
    const kcTokens = users.map(username=>JSON.parse(request(kc+'/realms/mcp'+token,
        form({client_id:'mcp',grant_type:'password',username,password}))).access_token);
    const sbTokens = users.map(user=>JSON.parse(request('http://auth:9999/signup',
        post({email:user+'@example.com',password}))).access_token);
    return [sbTokens,kcTokens];
}

const host = resolve(process.env.MCP_TEST_PUBLISH ?? 'artifacts/phase1-host');
assert(existsSync(host+'/GenericMcp.Host.dll'),'publish GenericMcp.Host first');
const generator = resolve('artifacts/phase1-generator');
assert(existsSync(generator+'/GenericMcp.Generator.dll'),'publish GenericMcp.Generator first');
const metadata = 'Host=db;Database=postgres;Username=mcp_readonly;Password='+password+';SSL Mode=Disable';
const mounts = (path,to) => ['-v',resolve(path)+':'+to+':ro'];
const authUrl = 'https://api/auth/v1';
const authority = 'https://api/realms/mcp';
const db = 'postgres://postgres:'+password+'@db:5432/postgres';
const inspector = 'ghcr.io/modelcontextprotocol/inspector@sha256:d4fda7b69cb8ae4cd9d3ac5b24bea59defc0555b59f90c9b5197c92968f65af1';
docker(['network','create','--internal',id]);
try {
    start('client',inspector,{},['--entrypoint','node'],['-e','setInterval(()=>{},60000)']);
    start('kc','quay.io/keycloak/keycloak:26.8.1',{KC_BOOTSTRAP_ADMIN_USERNAME:'admin',
        KC_BOOTSTRAP_ADMIN_PASSWORD:password,KC_HOSTNAME:'https://api',KC_HTTP_ENABLED:'true'},[],['start-dev']);
    start('db','postgres:17-alpine',{POSTGRES_PASSWORD:password});
    // The bootstrap server also accepts local socket queries, then exits.
    // Only the final server accepts TCP connections.
    await ready('postgres',()=>exec('db',['psql','-h','127.0.0.1','-U','postgres','-XAtq','-c','select 1'],
        undefined,{PGPASSWORD:password})==='1');
    const migrate = path=>sql(file('docs/migrations/'+path+'.sql'));
    for (const migration of ['000_local_seed','001_exposed_tables','002_readonly_role','003_rls_policies',
        '004_run_sql_function','005_read_only_launch']) migrate(migration);
    sql(file('tests/GenericMcp.Tests/read_only_migration_regression.sql'));
    migrate('optional/006_select_rows');
    migrate('optional/007_order_writes');
    sql(file('tests/phase1/regression.sql'));
    sql("create role mcp_gateway login noinherit password '"+password+"'; grant authenticated,anon to mcp_gateway;"+
        "alter role mcp_readonly password '"+password+"'; create role service_role nologin bypassrls;"+
        "create schema storage; grant usage on schema storage to authenticated,anon,service_role;"+
        "update public.mcp_exposed_tables set allow_write=true where table_name='orders';");
    migrate('009_tool_rbac');
    migrate('010_audit_events');
    migrate('optional/016_atomic_order_writes');
    migrate('optional/019_order_receipt');
    sql("create role mcp_audit_login login inherit password '"+password+"'; grant mcp_audit_writer to mcp_audit_login;");
    sql(file('tests/phase1/rbac.sql'));
    console.log('PASS PostgreSQL 17 migrations, RLS, tool RBAC, gateway isolation, nonce replay');
    start('auth','supabase/gotrue:v2.200.0',{GOTRUE_API_HOST:'0.0.0.0',GOTRUE_API_PORT:'9999',
        API_EXTERNAL_URL:authUrl,GOTRUE_SITE_URL:'https://api',GOTRUE_DB_DRIVER:'postgres',GOTRUE_DB_DATABASE_URL:db+'?search_path=auth',
        GOTRUE_JWT_SECRET:secret,GOTRUE_JWT_KEYS:json([ec,sym]),GOTRUE_JWT_ISSUER:authUrl,
        GOTRUE_JWT_AUD:'authenticated',GOTRUE_JWT_DEFAULT_GROUP_NAME:'authenticated',GOTRUE_JWT_ADMIN_ROLES:'service_role',
        GOTRUE_EXTERNAL_EMAIL_ENABLED:'true',GOTRUE_MAILER_AUTOCONFIRM:'true'});
    start('edge','supabase/edge-runtime:v1.82.0',{},mounts('tests/phase1/edge','/home/deno/functions/main'),
        ['start','--main-service','/home/deno/functions/main']);
    const generated = docker(['run','--rm','--network',id,'-e','MCP_SCHEMA_CONNECTION_STRING',
        ...mounts(generator,'/generator'),...mounts('samples/OrderExtension/Host/Generated','/expected'),
        'mcr.microsoft.com/dotnet/aspnet:10.0.16','sh','-ec',
        'dotnet /generator/GenericMcp.Generator.dll --output /tmp/out; '+
        'for f in OrdersTools.cs Models/OrdersRow.cs; do cmp /tmp/out/$f /expected/$f; done'],
        undefined,{MCP_SCHEMA_CONNECTION_STRING:metadata});
    assert(generated.includes('orders'));
    console.log('PASS regenerated orders model and tools');
    await ready('auth',()=>request('http://auth:9999/health'));
    await ready('keycloak',()=>request('http://kc:8080/realms/master'));
    const pairs = tokens();
    const payload = (jwt,index)=>JSON.parse(Buffer.from(jwt.split('.')[index],'base64url'));
    const subjects = pairs.map((tokens,i)=>tokens.map(jwt=>{
        assert.equal(payload(jwt,0).alg,i?'RS256':'ES256');
        const claims = payload(jwt,1);
        assert.equal(claims.iss,i?authority:authUrl);
        assert.equal(claims.role,'authenticated');
        assert.match(claims.sub,/^[0-9a-f-]{36}$/);
        return claims.sub;
    }));
    assert.equal(new Set(subjects.flat()).size,4);
    console.log('PASS Supabase Auth ES256 and Keycloak RS256, four distinct users');
    const keys = ['http://auth:9999/.well-known/jwks.json','http://kc:8080/realms/mcp/protocol/openid-connect/certs']
        .flatMap(url=>JSON.parse(request(url)).keys.filter(k=>k.use==='sig' && ['ES256','RS256'].includes(k.alg)));
    const jwks = json({keys});
    start('rest','public.ecr.aws/supabase/postgrest:v16.8',{
        PGRST_DB_URI:db.replace('//postgres:', '//mcp_gateway:'),
        PGRST_JWT_SECRET:jwks,PGRST_JWT_AUD:'authenticated',PGRST_DB_ANON_ROLE:'anon',PGRST_DB_SCHEMAS:'public'});
    start('storage','supabase/storage-api:v1.112.8',{DATABASE_URL:db,ANON_KEY:anon,SERVICE_KEY:admin,
        PGRST_JWT_SECRET:secret,JWT_JWKS:json({keys:[...keys,sym]}),POSTGREST_URL:'http://rest:3000',
        STORAGE_BACKEND:'file',FILE_STORAGE_BACKEND_PATH:'/tmp/files',TENANT_ID:'mcp',REGION:'local',
        GLOBAL_S3_BUCKET:'local',FILE_SIZE_LIMIT:'1000000'});
    // Storage creates objects early, then keeps migrating indexes. Wait for the
    // HTTP service before taking DDL locks to install the acceptance policies.
    await ready('storage',()=>{
        request('http://storage:5000/status');
        return true;
    });
    migrate('optional/008_storage_example');
    sql('grant select on storage.objects,storage.buckets to authenticated;');
    for(const [i,sub] of subjects.flat().entries()){
        const issuer=i<2 ? authUrl : authority;
        for (const role of (i%2===0 ? ['admin'] : ['analyst','integrations'])) {
            sql("insert into mcp_private.tool_roles values ('"+issuer+"','"+sub+"','"+role+"');");
        }
        sql("insert into public.orders(user_id,status,amount) values ('"+sub+"','demo-"+i+"',"+(10+i)+");"+
            "insert into storage.objects(bucket_id,name,owner_id) values ('mcp-demo','demo-"+i+".txt','"+sub+"');");
    }
    docker(['volume','create',id]);
    docker(['run','--rm','--network','none','-v',id+':/tls','mcr.microsoft.com/dotnet/sdk:10.0.405',
        'openssl','req','-x509','-newkey','rsa:2048','-nodes','-subj','/CN=api','-addext','subjectAltName=DNS:api',
        '-days','1','-keyout','/tls/key','-out','/tls/cert']);
    start('api','nginx:1.30.9-alpine',{},['-v',id+':/tls:ro',...mounts('tests/phase1/nginx.conf','/etc/nginx/conf.d/default.conf')]);
    for(const [i,mode] of ['Supabase','Keycloak'].entries()) {
        const env = {DOTNET_ENVIRONMENT:'Development',SSL_CERT_FILE:'/cert',Auth__Mode:mode,
            Auth__Supabase__Issuer:authUrl,Auth__Supabase__JwksUrl:authUrl+'/.well-known/jwks.json',
            Auth__Keycloak__Authority:authority,Auth__Keycloak__JwksUrl:authority+'/protocol/openid-connect/certs',
            Auth__Keycloak__Audience:'authenticated',Supabase__Url:'https://api',Supabase__AnonKey:anon,
            Database__ReadOnlyConnectionString:metadata,
            Features__Extended:'true',Features__RunSql:'true',Features__Crud__Write:'true',
            Features__WriteAdapter:'orders-v1',Features__WritePolicyVersion:'1',
            Audit__ConnectionString:metadata.replace('Username=mcp_readonly;', 'Username=mcp_audit_login;'),
            Audit__CorrelationKey:randomBytes(32).toString('hex'),Audit__Required:'true',
            Features__AdminTools:'true',Features__DirectorySubjects__0:subjects[i][0],
            Features__StorageBuckets__0:'mcp-demo',Features__ReadOnlyFunctions__0:'whoami',
            Confirmation__Secret:randomBytes(32).toString('hex'),
            ...(i?{Auth__Keycloak__Admin__ServerUrl:'https://api',Auth__Keycloak__Admin__Realm:'mcp',
                Auth__Keycloak__Admin__ClientId:'directory',Auth__Keycloak__Admin__ClientSecret:password}
                :{Auth__Supabase__AdminServiceRoleKey:admin})};
        const alias='host'+i;
        for (const instance of [alias,alias+'b']) {
            start(instance,'mcr.microsoft.com/dotnet/aspnet:10.0.16',env,[...mounts(host,'/app'),'-w','/app',
                '--mount','type=volume,src='+id+',dst=/cert,volume-subpath=cert,readonly'],['dotnet','GenericMcp.Host.dll']);
        }
        const url='http://'+alias+':8080';
        const replica='http://'+alias+'b:8080';
        await ready(alias,()=>request(url+'/healthz'));
        await ready(alias+'b',()=>request(replica+'/healthz'));
        const result = client(file('tests/phase1/client.mjs'),{URL:url+'/mcp',REPLICA:replica+'/mcp',PAIR:json(pairs[i]),OTHER:pairs[1-i][0],MODE:mode,
            OFFSET:String(2*i)});
        console.log(result);
        const dir='artifacts/phase1';
        mkdirSync(dir,{recursive:true});
        writeFileSync(dir+'/'+mode+'.txt',result+'\n');
        const logs=docker(['logs',name(alias)])+docker(['logs',name(alias+'b')]);
        assert.match(logs,/tool=delete_orders .*ok=True .*confirmed=True/i);
        assert.match(logs,/tool=run_sql .*ok=True/i);
        assert.match(logs,/tool=run_sql .*ok=False/i);

        // Capture only sanitized output, never CLI arguments containing the short-lived Bearer token.
        const startTime = performance.now();
        const cast = [json({version:2,width:110,height:24,title:mode+' | MCP Inspector CLI'})];
        function record(text) {
            cast.push(json([Math.round(performance.now()-startTime)/1000,'o',text.replace(/\r?\n/g,'\r\n')+'\r\n']));
        }
        function inspect(tool) {
            record('MCP Inspector CLI > '+tool);
            const output = client(`
                process.argv=['node','/app/cli/build/index.js',process.env.URL,'--transport','http',
                    '--method','tools/call','--tool-name',process.env.TOOL,'--header','Authorization: Bearer '+process.env.USER_TOKEN];
                await import('/app/cli/build/index.js');
            `, {URL:url+'/mcp',TOOL:tool,USER_TOKEN:pairs[i][1]});
            const text = JSON.parse(output).content[0].text;
            assert(!text.includes('eyJ'));
            record((tool==='export_orders_csv'?text:json(JSON.parse(text))).replace(/[0-9a-f-]{36}/gi,'[uuid]'));
            return text;
        }
        assert.match(inspect('list_tables'),/orders/);
        const status=JSON.parse(inspect('list_orders'))[0].status;
        assert.equal(status,'demo-'+(i*2+1));
        assert(inspect('export_orders_csv').includes(status));
        writeFileSync(dir+'/'+mode+'.cast',cast.join('\n')+'\n');
        console.log('PASS MCP Inspector CLI, '+mode+'.cast');
    }
    // A real lock wait checks that PostgREST hoists the 5 s function setting.
    docker(['exec','-d',name('db'),'psql','-U','postgres','-c',
        'begin; lock table public.orders in access exclusive mode; select pg_sleep(9); rollback;']);
    await ready('lock',()=>sql("select exists(select from pg_locks where relation='public.orders'::regclass and mode='AccessExclusiveLock' and granted)")==='t');
    const startTime=performance.now();
    const timeout=client(`
        const r=await fetch('http://rest:3000/rpc/mcp_select_rows',{
            method:'POST',headers:{Authorization:'Bearer '+process.env.USER_TOKEN,'Content-Type':'application/json'},
            body:JSON.stringify({p_spec:{table:'orders',columns:['id'],limit:1}})});
        console.log((await r.json()).code);
    `, {USER_TOKEN:pairs[0][0]});
    assert.equal(timeout,'57014');
    console.log('PASS PostgREST statement_timeout, SQLSTATE 57014, '+Math.round(performance.now()-startTime)+' ms');
    await import('./replay.mjs');
} catch(error) {
    console.error(redact(error.message));
    for(const alias of ['db','kc','auth','storage','api','rest','edge','host0','host1']) {
        try {
            const logs=docker(['logs','--tail','80',name(alias)]);
            console.error(alias,redact(logs).split('\n').filter(l=>/error|fail|fatal|exception|denied|invalid|whoami|\/functions\/|\/admin\/|status=/i.test(l)).slice(-9).join('\n').slice(-1250));
        } catch {}
    }
    process.exitCode=1;
} finally {
    for(const cid of containers.reverse()) docker(['rm','-fv',cid]);
    docker(['network','rm',id]);
    try {docker(['volume','rm',id]);} catch {}
}
