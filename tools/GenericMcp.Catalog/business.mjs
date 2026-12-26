import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import {createHash} from 'node:crypto';
import {readFileSync, mkdirSync, writeFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {parse, stringify} from 'yaml';
import {z} from 'zod';
import {loadSources, output, strictJson} from './sources.mjs';
import {compile, policies, routeAndProxy, shadowOverlay} from './release.mjs';

import {budget,capacity,isUnit,unit} from './isolation.mjs';

const root = resolve(import.meta.dirname,'../..');
const read = name => readFileSync(resolve(root,name),'utf8').replaceAll('\r\n','\n');
const json = obj => JSON.stringify(obj,null,2)+'\n';
const sha = text => createHash('sha256').update(text).digest('hex');
const approved = file => strictJson(read('catalog/business/'+file),file);
const evidence = file => strictJson(readFileSync(resolve(output,file),'utf8'),file);
const distinct = values => assert.equal(new Set(values).size,values.length,'duplicate registration');
const service = z.string().regex(/^[a-z][a-z0-9]{0,23}$/).refine(s =>
  !['generic','gateway','delegation','entry','cleanup','routes','nginx','route','policies','kustomization','postgrest','edge','constructor'].includes(s));
const tool = z.string().regex(/^[a-z][a-z0-9_]{0,63}$/).refine(s => !s.includes('__'));
const contract = z.strictObject({
  service, scope:z.string().regex(/^[a-z][a-z0-9]{0,23}\.[a-z]+$/),
  tools:z.array(z.strictObject({
    name:tool, from:z.string().regex(/^[a-zA-Z][a-zA-Z0-9_]{0,63}$/), target:tool,
    table:z.string().regex(/^[a-z][a-z0-9_]{0,62}$/).optional()
  })).min(1)
});
const identifier = z.string().regex(/^[a-z][a-z0-9_]{0,62}$/);
const scope = z.string().regex(/^[a-z][a-z0-9]{0,23}\.[a-z]+$/);
const dataSchema = z.strictObject({
  profile:z.string().regex(/^[a-z][a-z0-9.-]{0,70}\.json$/),
  resources:z.array(z.strictObject({table:identifier,snapshot:identifier,read:scope,export:scope})).min(1)
});
const scopes = z.array(scope).min(1);
const dataProfile = z.strictObject({
  releaseId:z.string().regex(/^[a-zA-Z0-9][a-zA-Z0-9._-]{0,95}$/),
  tables:z.record(identifier,z.strictObject({
    columns:z.array(identifier).min(1),metadataScopes:scopes,
    operations:z.record(z.enum(['row.get','row.list','row.count','row.export']),scopes)
  })),
  views:z.strictObject({})
});
const plan = z.strictObject({
  data:dataSchema,
  contracts:z.array(contract.extend({isolation:z.enum(['read-v1','tool-v1'])})),
  releases:z.array(z.strictObject({revision:z.int().positive().max(2147483647),services:z.array(service)})).min(1)
});

export function inputs() {
  const src = loadSources();
  const v1 = compile(src); // Keep the frozen profile under its own evidence and compatibility checks.
  const {direct,entryScope} = JSON.parse(v1['delegation.json']);
  const {tables} = JSON.parse(v1['generic.json']);
  return withResources(approved('services.json'),src.registry.tools.filter(t=>t.service==='generic'),
    src.registry.services.generic,src.route.securityPolicy.oauth.audiences,direct,entryScope,tables,src.sdk);
}

// The protected registry, never an uploaded archive, selects names, capabilities and rollout order.
export function partners(load = file => readFileSync(resolve(output,file))) {
  const input = inputs();
  const registry = z.strictObject({
    version:z.literal(1),
    registrations:z.array(contract.extend({snapshotSha256:z.string().regex(/^[a-f0-9]{64}$/)})).min(1),
    releases:plan.shape.releases
  }).parse(approved('partners.v1.json'));
  const profiles = z.record(service,z.enum(['read-v1','tool-v1'])).parse(approved('isolation-services.json'));
  for (const {snapshotSha256,...registration} of registry.registrations) {
    const name = registration.service;
    assert(!input.snapshots.has(name) && Object.hasOwn(profiles,name),'duplicate or unapproved partner');
    const bytes = load(name+'.json');
    assert(bytes.length <= 1024*1024 && sha(bytes)===snapshotSha256,'partner SDK evidence drift');
    const snapshot = strictJson(bytes.toString('utf8'),name);
    bind(input.policy,registration,snapshot);
    input.snapshots.set(name,snapshot);
    input.spec.contracts.push({...registration,isolation:profiles[name]});
  }
  input.spec.releases = registry.releases;
  return input;
}

// Standalone platform: no frozen sample, legacy rules, business keys or reference database required.
export function inventoryOnly() {
  const entryScope = 'generic.read';
  const discovery = evidence('discovery.json');
  assert.deepEqual(discovery,approved('discovery.v1.json'),'discovery contract drift');
  const generic = discovery.map(sdk=>({publicName:'generic__'+sdk.name,service:'generic',sdk}));
  assert.deepEqual(generic.map(t=>t.sdk.name).sort(),['describe_table','list_tables','list_views']);
  const direct = generic.map(t=>({tool:t.publicName,resource:'public',operation:'metadata',scopes:[entryScope]}));
  const base = {path:'/generic',forwardHeaders:[{name:'X-Generic-Grant'}],gatewayScope:entryScope,requiredClaims:{}};
  return withResources(approved('inventory-only.json'),generic,base,['https://mcp.example.invalid/mcp'],direct,entryScope,{},{});
}

function withResources(registration,generic,base,audiences,direct,entryScope,tables,verified) {
  // Keep resource approval separate from the frozen authorization and tool contracts.
  const profiles=z.record(service,z.enum(['read-v1','tool-v1'])).parse(approved('isolation-services.json'));
  const spec = plan.parse({...registration,contracts:registration.contracts.map(entry=>{
    const item=contract.parse(entry);
    assert(Object.hasOwn(profiles,item.service),'B15: unapproved workload');
    return {...item,isolation:profiles[item.service]};
  })});
  const snapshots = new Map();
  for (const {service:name} of spec.contracts) {
    const observed = evidence(name+'.json');
    assert.deepEqual(observed,verified[name]??approved(name+'.v1.json'),name+' SDK or lookup drift');
    snapshots.set(name,observed);
  }
  const file = 'catalog/'+spec.data.profile;
  const configured = strictJson(read(file),file);
  const source = name=>{
    const observed = evidence(name+'.json');
    assert.deepEqual(observed,approved(name+'.v1.json'),name+' projection drift');
    return observed;
  };
  const {releaseId,metadata} = registerReadResources(spec.data,configured,source,{entryScope,generic,tables,direct});
  return {spec,snapshots,generic,base,resource:audiences,
    genericProfile:{releaseId,tables,views:{}},
    policy:{releaseId,entryScope,direct,metadata}};
}

// A profile, a generated SDK snapshot and an explicit permission floor must agree for every table.
export function registerReadResources(data,configured,source,{entryScope,generic,tables,direct}) {
  const {resources} = dataSchema.parse(data);
  const profile = dataProfile.parse(configured);
  distinct(resources.map(r=>r.table));
  distinct(resources.map(r=>r.snapshot));
  assert.deepEqual(resources.map(r=>r.table).sort(),Object.keys(profile.tables).sort(),'incomplete table registration');
  const metadata = {};
  for (const {table,snapshot,read,export:exportScope} of resources) {
    assert(table!=='mcp_exposed_tables' && !(table in tables),'duplicate or reserved table');
    distinct([entryScope,read,exportScope]);
    const resource = profile.tables[table];
    distinct(resource.columns);
    assert(resource.columns.includes('id'),'missing primary key');
    distinct(resource.metadataScopes);
    assert(resource.metadataScopes.includes(entryScope) && resource.metadataScopes.includes(read),'missing metadata permission');
    metadata[table] = resource.metadataScopes;
    tables[table] = {columns:resource.columns,metadataScopes:['role:authenticated'],operations:{}};
    const tools = source(snapshot);
    assert.deepEqual(tools.map(t=>t.operation).sort(),Object.keys(resource.operations).sort(),'unexpected operation set');
    for (const {operation,sdk} of tools) {
      const expected = operation.slice(4)+'_'+table+(operation==='row.export'?'_csv':'');
      assert(sdk.name===expected && sdk.annotations?.readOnlyHint===true,'unexpected read contract');
      tool.parse(sdk.name);
      const required = resource.operations[operation];
      distinct(required);
      assert(resource.metadataScopes.every(s=>required.includes(s)),'read bypasses metadata permission');
      if (operation==='row.export') assert(required.includes(exportScope),'missing export permission');
      if (operation==='row.get') {
        assert.deepEqual(sdk.inputSchema.required,['id']);
        assert.equal(sdk.inputSchema.properties.id.format,'uuid');
      }
      const publicName = 'generic__'+sdk.name;
      generic.push({publicName,service:'generic',sdk});
      direct.push({tool:publicName,operation,resource:'public.'+table,scopes:required,
        ...(operation==='row.get'?{key:'id'}:{})});
      tables[table].operations[operation] = ['role:authenticated'];
    }
  }
  assert(direct.length<=128,'too many direct tools');
  return {releaseId:profile.releaseId,metadata};
}

// One discovery credential per service. Each actual call is bound to exactly one rule.
export function bind(profile, registration, snapshot, fixture=false) {
  const {service:name,scope,tools} = contract.parse(registration);
  assert(scope.startsWith(name+'.'),'foreign scope');
  if (!fixture) assert.deepEqual(snapshot.workload,{service:name,scope},'workload identity drift');
  distinct(tools.map(t=>t.name));
  assert.deepEqual(snapshot.tools.map(t=>t.name).sort(), tools.map(t=>t.name).sort(),'unexpected tool set');
  return tools.map(t=>{
    const sdk = snapshot.tools.find(s=>s.name===t.name);
    const target = profile.direct.find(d=>d.tool==='generic__'+t.target);
    const schema = sdk.inputSchema;
    assert(schema.required.includes(t.from) && schema.properties[t.from]?.type==='string','unbound argument');
    if (t.table) {
      assert(t.target==='describe_table' && target?.operation==='metadata' &&
        Object.hasOwn(profile.metadata,t.table),'unapproved metadata target');
    } else {
      assert(target?.operation==='row.get' && target.key==='id' && t.target==='get_'+target.resource.slice(7),'invalid row target');
    }
    const to = t.table ? 'tableName' : target.key;
    if (!fixture) {
      assert.equal(sdk.annotations?.readOnlyHint,true);
      if (!t.table) assert.equal(schema.properties[t.from].format,'uuid');
      const sample = snapshot.samples[t.name];
      assert(sample.arguments[t.from] && (!t.table || sample.arguments[t.from]===t.table));
      assert.deepEqual(sample.lookup,{name:t.target,arguments:{[to]:sample.arguments[t.from]}},'nested call drift');
    }
    return {service:name,audience:name+'-mcp',tool:name+'__'+t.name,scope,from:t.from,target:t.target,to,
      ...(t.table?{table:t.table}:{}),workloadKeyRef:name.toUpperCase()+'_WORKLOAD_KEY'};
  });
}

export function reviewFixture(policy) {
  const snapshot = JSON.parse(execFileSync(process.execPath,[resolve(root,'tests/k3s/review.mjs'),'--catalog']));
  const lab = structuredClone(policy);
  lab.metadata.lab_inventory = ['generic.read','review.read'];
  lab.rules.push(...bind(lab,approved('review.fixture.json'),snapshot,true));
  return lab;
}

function auditSql(pairs,remove=false) {
  const statements = pairs.map(({service,tool})=>remove
    ? "delete from mcp_private.audit_workloads where service='"+service+"' and tool='"+tool+"';"
    : "insert into mcp_private.audit_workloads(service,tool) values ('"+service+"','"+tool+"') on conflict (service,tool) do nothing;");
  return ['begin;',...statements,'commit;',''].join('\n');
}

export function releases(input, images) {
  const {contracts,releases} = plan.parse(input.spec);
  distinct(contracts.map(c=>c.service));
  for (const c of contracts) {
    assert.equal(c.isolation,isUnit(c.service)?'tool-v1':'read-v1','B15: wrong resource class');
    if (isUnit(c.service)) assert.equal(c.tools.length,1,'one tool per isolated workload');
  }
  const registry = new Map(contracts.map(({isolation,...c})=>[c.service,bind(input.policy,c,input.snapshots.get(c.service))]));
  let previous = [], last = 0;
  return releases.map(({revision,services:selection})=>{
    assert(revision>last,'a rollback also needs a fresh revision');
    last = revision;
    distinct(selection);
    const names = [...selection].sort();
    const services = {generic:input.base};
    const tools = [...input.generic], rules = [], pairs = [], exchangeOnly = [];
    for (const name of names) {
      assert(registry.has(name),'unregistered service');
      const list = registry.get(name);
      const {audience,scope} = list[0];
      const requiredClaims = {pilot:'enabled'};
      exchangeOnly.push({audience,scope,requiredClaims});
      const header = 'X-'+name[0].toUpperCase()+name.slice(1)+'-Token';
      services[name] = {path:'/mcp',gatewayScope:scope,requiredClaims,forwardHeaders:[{name:header,backendHeader:'Authorization'}]};
      rules.push(...list);
      for (const sdk of input.snapshots.get(name).tools) {
        const path = '/internal/'+name+'-audit/'+sdk.name;
        pairs.push({service:name,tool:sdk.name,path});
        tools.push({service:name,sdk,publicName:name+'__'+sdk.name});
      }
    }
    const directory = tools.map(t=>t.publicName).sort();
    distinct(directory);
    const policy = {...input.policy,revision,rules};
    const {entryScope,direct,metadata} = policy;
    const scopes = [...new Set([...direct.flatMap(t=>t.scopes),...Object.values(metadata).flat(),
      ...rules.map(r=>r.scope)])].sort();
    const optionalScopes = scopes.filter(s=>s!==entryScope);
    const releaseId = policy.releaseId+'-r'+revision;
    const retired = previous.filter(old=>!pairs.some(p=>p.path===old.path));
    previous = pairs;
    const files = {
      'delegation.json':json(policy),'generic.json':json(input.genericProfile),
      'contracts.json':json(Object.fromEntries(tools.map(t=>[t.publicName,t.sdk]))),
      'identity-plan.json':json({releaseId,client:'desktop',defaultScopes:[entryScope],optionalScopes,
        resource:input.resource,exchangeOnly,workloads:names.map(name=>({name,certificate:name+'-tls',
          proof:name+'-proof',audit:pairs.filter(p=>p.service===name)})),retired}),
      'workbuddy.json':json({releaseId,scopes:['openid',...optionalScopes],tools:directory,retryOnSession404:directory}),
      'prepare.sql':auditSql(pairs),'after-drain.sql':auditSql(retired,true),
      ...routeAndProxy(services,tools,scopes),'policies.yaml':policies(names)
    };
    files['isolation.json']=json(capacity(names));
    render(files,names,pairs,images);
    // Optional WorkBuddy discovery must work from the standalone release archive.
    for (const script of ['discover.mjs','oauth.mjs'])
      files[script] = read('tools/workbuddy/'+script);
    for (const script of ['relay.mjs','Start-WorkBuddy.ps1']) {
      const source = read('tools/workbuddy/'+script);
      const path = '../../catalog/releases/phase2-readonly-v1/workbuddy.json';
      assert(source.includes(path) && source.includes("'phase2-readonly-v1'"));
      files[script] = source.replace(path,'./workbuddy.json').replace("'phase2-readonly-v1'","'"+releaseId+"'");
    }
    files['manifest.json'] = json({releaseId,sha256:Object.fromEntries(Object.entries(files).map(([k,v])=>[k,sha(v)]))});
    return {revision,policy,files};
  });
}

function render(files,names,pairs,images) {
  const phase = filename => read('deploy/k3s/phase2/'+filename);
  const template = filename => read('deploy/k3s/business/'+filename);
  const sidecar = parse(phase('kustomization.yaml'));
  const overlay = parse(shadowOverlay(files));
  const common = ['delegation.yaml','generic.yaml','gateway.yaml','cleanup.yaml'];
  for (const file of [...common,'nginx.conf']) files[file] = phase(file);
  sidecar.resources = [...common,'policies.yaml',...names.map(n=>n+'.yaml')];
  sidecar.configMapGenerator = sidecar.configMapGenerator.filter(c=>['generic-edge','gateway-edge','routes','delegation-settings'].includes(c.name));
  const settings = sidecar.configMapGenerator.find(c=>c.name==='delegation-settings');
  delete settings.files;
  settings.literals = settings.literals.map(s=>s.startsWith('GENERIC=')?'GENERIC=https://generic:8445/mcp':s);
  sidecar.configMapGenerator.push(...overlay.configMapGenerator.filter(c=>!c.behavior));
  sidecar.patches = overlay.patches.filter(p=>p.patch);
  const secret = (name,service,key) => ({name,valueFrom:{secretKeyRef:{name:service+'-proof',key}}});
  const location = (p,ingress) => [
    ' location = '+p.path+' {',
    ...(ingress?['   if ($ssl_client_s_dn != "CN='+p.service+'") { return 403; }']:[]),
    '   proxy_ssl_name generic;',
    '   proxy_pass https://'+(ingress?'127.0.0.1:8082':'generic_pool')+';',
    ' }'
  ].join('\n');
  files['generic.conf'] = template('generic.conf').replace('__AUDIT_LOCATIONS__',pairs.map(p=>location(p,true)).join('\n'));
  for (const item of sidecar.patches) {
    const patch = parse(item.patch);
    if (patch.kind!=='Deployment') continue;
    const env = patch.spec.template.spec.containers[0].env;
    const environment = {valueFrom:{configMapKeyRef:{name:'catalog-approval',key:'environment'}}};
    if (patch.metadata.name==='generic') {
      env.push({name:'Catalog__Environment',...environment},
        {name:'Catalog__DelegationSha256',value:sha(files['delegation.json'])});
      env.find(e=>e.name==='Catalog__DelegatedOnly').value='true';
      env.find(e=>e.name==='Catalog__ComparisonOnly').value='false';
      for (const p of pairs) env.push(secret('Audit__Workloads__'+p.service+'__Tools__'+p.tool+'__Key',p.service,'audit-'+p.tool));
    } else {
      assert.equal(patch.metadata.name,'delegation');
      env.push({name:'CATALOG_ENVIRONMENT',...environment},
        {name:'CATALOG_GENERIC_SHA256',value:sha(files['generic.json'])});
      env.find(e=>e.name==='CATALOG_MODE').value='enforce';
      env.push({name:'CATALOG_APPROVED_SHA256',valueFrom:{configMapKeyRef:{name:'catalog-approval',key:'delegationSha256'}}});
      for (const name of names) env.push(secret(name.toUpperCase()+'_WORKLOAD_KEY',name,'workload'));
    }
    item.patch = stringify(patch);
  }
  // The governed profile reserves capacity once, independently of business rule releases.
  const identityKeys=['Supabase__AnonKey','Auth__Supabase__Issuer','Supabase__Url',
    'Database__ReadOnlyConnectionString','Audit__ConnectionString','Audit__CorrelationKey'];
  sidecar.patches.push({patch:stringify({apiVersion:'apps/v1',kind:'Deployment',metadata:{name:'generic'},
    spec:{template:{spec:{
      volumes:[{name:'keys',secret:{items:identityKeys.map(key=>({key,path:key}))}}],
      containers:[
      {name:'generic',env:[{name:'RateLimit__Enabled',value:'true'},
        {name:'RateLimit__PermitsPerMinute',value:String(budget.genericPerMinute)}]},
      {name:'postgrest',env:[{name:'PGRST_DB_POOL',value:String(budget.pool)}]}
    ]}}}})});
  for (const name of names) {
    const local = pairs.filter(p=>p.service===name);
    files[name+'.conf'] = template('service.conf').replaceAll('__SERVICE__',name)
      .replace('__AUDIT_LOCATIONS__',local.map(p=>location(p,false)).join('\n'));
    files[name+'.yaml'] = template('service.yaml').replaceAll('__SERVICE__',name);
    if (isUnit(name)) {
      const [service,deployment] = files[name+'.yaml'].split('---\n').map(doc=>parse(doc));
      deployment.spec.strategy={type:unit.strategy};
      const app=deployment.spec.template.spec.containers[0];
      app.resources.limits={cpu:unit.cpu,memory:unit.memory};
      app.env.find(e=>e.name==='RateLimit__PermitsPerMinute').value=String(unit.permitsPerMinute);
      files[name+'.yaml']=stringify(service)+'---\n'+stringify(deployment);
    }
    sidecar.configMapGenerator.push({name:name+'-edge',files:['nginx.conf','locations.conf='+name+'.conf']});
    const env = [secret('Delegation__WorkloadKey',name,'workload'),
      ...local.map(p=>secret('Audit__Tools__'+p.tool+'__Key',name,'audit-'+p.tool))];
    sidecar.patches.push({patch:stringify({apiVersion:'apps/v1',kind:'Deployment',metadata:{name},
      spec:{template:{spec:{containers:[{name,env}]}}}})});
  }
  if (images) {
    // Exactly one lock for the whole release sequence, including rollback.
    sidecar.images = ['generic','delegation','gateway','edge','postgrest',...names].map(name=>{
      const digest = images[name];
      assert(typeof digest==='string' && /^sha256:[a-f0-9]{64}$/.test(digest),'missing image digest: '+name);
      return {name:'registry.example.invalid/mcp/'+name,digest};
    });
  }
  files['kustomization.yaml'] = stringify(sidecar,{lineWidth:0});
}

export function writeBundle(dir, files) {
  mkdirSync(dir,{recursive:true});
  for (const [name,data] of Object.entries(files)) writeFileSync(resolve(dir,name),data,{flag:'wx'});
}

if (import.meta.main) {
  const profile = process.argv[2];
  assert(process.argv.length===2 || process.argv.length===3 && ['--inventory-only','--partners'].includes(profile),
    'unsupported profile');
  const input = profile==='--partners' ? partners() : profile ? inventoryOnly() : inputs();
  const lock = process.env.MCP_CATALOG_IMAGES;
  const result = releases(input,lock ? strictJson(readFileSync(lock,'utf8'),lock) : undefined);
  const dir = resolve(output,(profile?profile.slice(2):'business')+(lock?'-pinned':''));
  for (const {revision,files} of result) writeBundle(resolve(dir,'r'+revision),files);
  console.log('Unapproved offline candidates: '+dir);
}
