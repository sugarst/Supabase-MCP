import test from 'node:test';
import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import {createHash} from 'node:crypto';
import {readFileSync, mkdtempSync, copyFileSync, writeFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {pathToFileURL} from 'node:url';
import {parseAllDocuments} from 'yaml';
import {inputs, inventoryOnly, registerReadResources, releases, reviewFixture, writeBundle} from './business.mjs';
import {output} from './sources.mjs';

const data = inputs();
const builds = releases(data);
const [before,active,retired,rollback] = builds;
const parse = text => parseAllDocuments(text).map(doc=>{
  assert.deepEqual(doc.errors,[]);
  return doc.toJS({maxAliasCount:100});
});
const hash = text => createHash('sha256').update(text).digest('hex');
const business = 'inventory__check_stock';

function twoTables() {
  const profile = JSON.parse(readFileSync(new URL('../../catalog/stock-items.example.json',import.meta.url)));
  profile.tables.parts = JSON.parse(JSON.stringify(profile.tables.stock_items).replaceAll('inventory.','parts.'));
  const stock = JSON.parse(readFileSync(resolve(output,'stock.json')));
  const parts = JSON.parse(JSON.stringify(stock).replaceAll('stock_items','parts'));
  const spec = structuredClone(data.spec.data);
  spec.resources.push({table:'parts',snapshot:'parts',read:'parts.read',export:'parts.export'});
  const target = {entryScope:'generic.read',generic:[],direct:[],tables:{}};
  const register = ()=>registerReadResources(spec,profile,name=>({parts,stock})[name],target);
  return {profile,parts,spec,target,register};
}

test('another table only requires approved registration, projection and SDK evidence',()=>{
  const {register,target} = twoTables();
  const {metadata} = register();
  assert.deepEqual(metadata.parts,['generic.read','parts.read']);
  assert.equal(target.direct.length,8);
  assert.deepEqual(target.direct.find(t=>t.tool==='generic__export_parts_csv').scopes,
    ['generic.read','parts.read','parts.export']);
  assert.equal(target.direct.find(t=>t.tool==='generic__get_parts').resource,'public.parts');
  assert.deepEqual(target.tables.parts.operations['row.get'],['role:authenticated']);
});

test('mismatched table evidence, missing permissions and undeclared resources fail closed',()=>{
  for (const change of [
    x=>x.profile.tables.parts.operations['row.export'].pop(),
    x=>x.profile.tables.parts.metadataScopes.pop(),
    x=>x.profile.tables.parts.columns.shift(),
    x=>x.profile.tables.parts.operations['row.get'].pop(),
    x=>x.spec.resources.pop(),
    x=>x.spec.resources[1].snapshot='../parts',
    x=>x.parts.pop(),
    x=>x.parts[0].sdk.name='list_stock_items',
    x=>x.parts[0].sdk.annotations.readOnlyHint=false
  ]) {
    const fixture = twoTables();
    change(fixture);
    assert.throws(fixture.register,String(change));
  }
});

test('standalone CLI depends only on discovery, stock and inventory snapshots',()=>{
  const dir = mkdtempSync(resolve(output,'only-'));
  for (const file of ['discovery.json','stock.json','inventory.json'])
    copyFileSync(resolve(output,file),resolve(dir,file));
  const env = {...process.env,MCP_CATALOG_OUTPUT:dir};
  delete env.MCP_CATALOG_IMAGES;
  execFileSync(process.execPath,[resolve(import.meta.dirname,'business.mjs'),'--inventory-only'],{env});
  const names = [1,2,3].map(n=>JSON.parse(readFileSync(resolve(dir,'inventory-only','r'+n,'workbuddy.json'),'utf8')).tools);
  assert.deepEqual(names.map(t=>t.length),[7,8,7]);
  assert.deepEqual(names[0],names[2]);
  assert.equal(names[1].at(-1),business);
  const path = resolve(dir,'discovery.json');
  const changed = JSON.parse(readFileSync(path,'utf8'));
  changed[0].annotations.readOnlyHint=false;
  writeFileSync(path,JSON.stringify(changed));
  assert.throws(()=>execFileSync(process.execPath,[resolve(import.meta.dirname,'business.mjs'),'--inventory-only'],
    {env,stdio:'pipe'}),/discovery contract drift/);
});

test('platform can publish inventory alone and remove it without any legacy route, key or registration',()=>{
  const stock = inventoryOnly();
  const all = releases(stock);
  const reads = ['count_stock_items','describe_table','export_stock_items_csv','get_stock_items',
    'list_stock_items','list_tables','list_views'].map(name=>'generic__'+name);
  assert.equal(all.length,3);
  for (const {revision,files} of all) {
    const dir = mkdtempSync(resolve(output,'platform-r'+revision+'-'));
    writeBundle(dir,files);
    const text = execFileSync('kubectl',['kustomize',dir],{encoding:'utf8'});
    const docs = parse(text);
    assert.doesNotMatch(text+Object.values(files).join('\n'),
      /\borders\b|_orders\b|order__|check_order|ORDER_WORKLOAD_KEY|order-mcp|order-(audit|edge|env|tls|proof)|CN=order/);
    const deployed = docs.filter(d=>d.kind==='Deployment').map(d=>d.metadata.name).sort();
    const active = revision===2;
    assert.deepEqual(deployed,['delegation','gateway','generic',...(active?['inventory']:[])]);
    assert.deepEqual(JSON.parse(files['workbuddy.json']).tools,[...reads,...(active?[business]:[])]);
    assert.deepEqual(Object.keys(JSON.parse(files['generic.json']).tables),['stock_items']);
    assert.deepEqual(JSON.parse(files['delegation.json']).rules.map(t=>t.tool),active?[business]:[]);
    assert.equal(files['after-drain.sql'].includes('delete from'),revision===3);
  }
});

test('one immutable image lock covers onboarding, removal and rollback',()=>{
  const components = ['generic','delegation','gateway','edge','postgrest','inventory','order'];
  const lock = process.env.MCP_CATALOG_IMAGES;
  const images = lock ? JSON.parse(readFileSync(lock,'utf8')) :
    Object.fromEntries(components.map(name=>[name,'sha256:'+hash(name)]));
  assert.throws(()=>releases(data,{...images,gateway:'latest'}));
  assert.throws(()=>releases(data,{...images,inventory:undefined}));
  for (const {revision,files} of releases(data,images)) {
    const dir = mkdtempSync(resolve(output,'lock-r'+revision+'-'));
    writeBundle(dir,files);
    const docs = parse(execFileSync('kubectl',['kustomize',dir],{encoding:'utf8'}));
    const containers = docs.filter(d=>d.kind==='Deployment').flatMap(d=>d.spec.template.spec.containers);
    const expected = components.filter(c=>c!=='inventory' || [2,4].includes(revision));
    assert.deepEqual([...new Set(containers.map(c=>c.name))].sort(),expected.sort());
    for (const c of containers) assert.equal(c.image,'registry.example.invalid/mcp/'+c.name+'@'+images[c.name]);
  }
});

test('frozen lookup and response match the approved inventory contract',()=>{
  const inventory = data.snapshots.get('inventory');
  const {arguments:args,lookup,text} = inventory.samples.check_stock;
  assert.deepEqual(lookup,{name:'get_stock_items',arguments:{id:args.itemId}});
  const schema = JSON.parse(readFileSync(new URL('../../catalog/business/check_stock.result.v1.json',import.meta.url)));
  const body = JSON.parse(text);
  assert.deepEqual(Object.keys(body).sort(),schema.required);
  assert.equal(schema.additionalProperties,false);
  assert.deepEqual(schema.properties.result.enum,['sufficient','insufficient','not_visible']);
  assert(schema.properties.result.enum.includes(body.result));
  assert.equal(body.traceId,'<traceId>');
});

test('the .NET HTTP fixture is exactly the release plus the two real review tool descriptors',()=>{
  const fixture = JSON.parse(readFileSync(new URL('../../tests/GenericMcp.Delegation.Tests/business-policy.json',import.meta.url)));
  assert.deepEqual(reviewFixture(active.policy),fixture);
  assert.deepEqual(fixture.rules.filter(r=>r.service==='review').map(r=>[r.tool,r.target,r.table]),
    [['review__visible','get_orders',undefined],['review__schema','describe_table','lab_inventory']]);
});

test('revisions change delegation authorization without changing the Generic data profile',()=>{
  assert.deepEqual(releases(data),builds);
  assert.equal(new Set(builds.map(b=>b.files['generic.json'])).size,1);
  assert.equal(new Set(builds.map(b=>hash(b.files['delegation.json']))).size,4);
  assert.equal(before.files['route.yaml'],retired.files['route.yaml']);
  assert.equal(active.files['route.yaml'],rollback.files['route.yaml']);
  assert.deepEqual(retired.policy.rules,before.policy.rules);
  assert.deepEqual(active.policy.rules,rollback.policy.rules);
  assert.equal(retired.files['after-drain.sql'],
    "begin;\ndelete from mcp_private.audit_workloads where service='inventory' and tool='check_stock';\ncommit;\n");
  assert(!retired.files['prepare.sql'].includes('inventory'));
  assert(!retired.files['policies.yaml'].includes('inventory'));
  assert(!retired.files['generic.conf'].includes('inventory'));
  assert(!retired.files['kustomization.yaml'].includes('inventory'));
  assert(!Object.hasOwn(retired.files,'inventory.yaml'));
  assert(!Object.hasOwn(retired.files,'inventory.conf'));
  assert(active.files['prepare.sql'].includes("('inventory','check_stock')"));
  assert(!active.files['after-drain.sql'].includes('delete'));
});

test('reject unregistered tools, duplicate names, broad targets, arbitrary keys or stale rollback',()=>{
  const invalid = [
    x=>x.spec.releases[1].services.push('unknown'),
    x=>x.spec.releases[1].services.push('inventory'),
    x=>x.spec.releases[3].revision=2,
    x=>x.spec.contracts.push(x.spec.contracts[0]),
    x=>x.spec.contracts[1].scope='order.check',
    x=>x.spec.contracts[1].scope='inventory.other',
    x=>x.spec.contracts[1].service='nginx',
    x=>x.spec.contracts[1].tools[0].target='list_stock_items',
    x=>x.spec.contracts[1].tools[0].target='get_orders',
    x=>x.spec.contracts[1].tools[0].from='quantity',
    x=>x.spec.contracts[1].tools[0].name='write',
    x=>x.spec.contracts[1].tools[0].key='another-service',
    x=>x.snapshots.get('inventory').samples.check_stock.lookup.arguments.quantity=1,
    x=>x.snapshots.get('inventory').tools[0].annotations.readOnlyHint=false
  ];
  for (const change of invalid) {
    const candidate = structuredClone(data);
    change(candidate);
    assert.throws(()=>releases(candidate),String(change));
  }
});

test('a different approved workload only needs a descriptor, evidence and registration',()=>{
  const x = structuredClone(data);
  const cfg = x.spec.contracts[1];
  cfg.service='warehouse';
  cfg.scope='warehouse.check';
  x.snapshots.set('warehouse',{...x.snapshots.get('inventory'),workload:{service:cfg.service,scope:cfg.scope}});
  x.spec.releases = [{revision:5,services:['warehouse']}];
  const [{files,policy}] = releases(x);
  assert.equal(policy.rules[0].tool,'warehouse__check_stock');
  assert.match(files['generic.conf'],/CN=warehouse/);
  assert.doesNotMatch(files['generic.conf'],/CN=order/);
  assert.match(files['kustomization.yaml'],/WAREHOUSE_WORKLOAD_KEY/);
  assert(!Object.hasOwn(files,'order.yaml'));
});

test('two tools share one route and workload proof but require separate audit keys',()=>{
  const x = structuredClone(data);
  const workload = {service:'warehouse',scope:'warehouse.read'};
  const [a,b] = ['order','inventory'].map(name=>x.snapshots.get(name));
  x.snapshots.set(workload.service,{workload,tools:[...a.tools,...b.tools],samples:{...a.samples,...b.samples}});
  x.spec.contracts = [{...workload,isolation:'read-v1',tools:x.spec.contracts.flatMap(c=>c.tools)}];
  x.spec.releases = [{revision:5,services:['warehouse']}];
  const [{files,policy}] = releases(x);
  assert.equal(policy.rules.length,2);
  assert.deepEqual([...new Set(policy.rules.map(r=>r.workloadKeyRef))],['WAREHOUSE_WORKLOAD_KEY']);
  const route = parse(files['route.yaml']).find(d=>d.kind==='MCPRoute').spec;
  const backends = route.backendRefs.filter(b=>b.name==='warehouse');
  assert.equal(backends.length,1);
  assert.deepEqual(backends[0].toolSelector.include,['check_order','check_stock']);
  for (const name of ['check_order','check_stock']) {
    const path = '/internal/warehouse-audit/'+name;
    assert(files['generic.conf'].includes('location = '+path+' {'));
    assert(files['warehouse.conf'].includes('location = '+path+' {'));
    assert.equal(files['kustomization.yaml'].split('key: audit-'+name).length-1,2);
    assert(files['prepare.sql'].includes("('warehouse','"+name+"')"));
  }
});

for (const {revision,files,policy} of builds) {
  test('offline kustomize, WorkBuddy, identity and network boundaries r'+revision,async()=>{
    const dir = mkdtempSync(resolve(output,'render-r'+revision+'-'));
    writeBundle(dir,files);
    const manifest = JSON.parse(files['manifest.json']);
    for (const [filename,digest] of Object.entries(manifest.sha256))
      assert.equal(hash(readFileSync(resolve(dir,filename))),digest);
    const docs = parse(execFileSync('kubectl',['kustomize',dir],{encoding:'utf8'}));
    const one = (kind,name)=>{
      const matches = docs.filter(d=>d.kind===kind && d.metadata.name===name);
      assert.equal(matches.length,1,kind+'/'+name);
      return matches[0];
    };
    const pod = name=>one('Deployment',name).spec.template.spec;
    const env = name=>Object.fromEntries(pod(name).containers.find(c=>c.name===name).env.map(e=>[e.name,e.value??e.valueFrom]));
    const mounted = (name,volume,file)=>one('ConfigMap',pod(name).volumes.find(v=>v.name===volume).configMap.name).data[file];
    const client = (await import(pathToFileURL(resolve(dir,'relay.mjs')))).clientPolicy();
    assert(files['Start-WorkBuddy.ps1'].includes("'discover.mjs'"));
    for (const script of ['discover.mjs','oauth.mjs','relay.mjs']) {
      assert(manifest.sha256[script]);
      for (const [,dependency] of files[script].matchAll(/from ['"]\.\/([^'"]+)['"]/g))
        assert(manifest.sha256[dependency], 'missing standalone client dependency '+dependency);
    }
    assert.equal(typeof (await import(pathToFileURL(resolve(dir,'oauth.mjs')))).discover,'function');
    const included = revision===2 || revision===4;
    assert.equal(client.tools.includes(business),included);
    assert(client.tools.includes('generic__get_stock_items'));
    assert.equal(client.scopes.includes('inventory.check'),included);
    assert(client.scopes.includes('inventory.read') && client.scopes.includes('inventory.export'));
    assert.equal(client.tools.length,included?13:12);
    assert.deepEqual(client.tools,[...policy.direct,...policy.rules].map(t=>t.tool).sort());
    const route = parse(mounted('gateway','routes','route.yaml')).find(d=>d.kind==='MCPRoute').spec;
    assert.deepEqual(route.backendRefs.flatMap(b=>b.toolSelector.include.map(n=>b.name+'__'+n)).sort(),client.tools);
    const auth = route.securityPolicy.authorization;
    assert.equal(auth.defaultAction,'Deny');
    const delegation = env('delegation'), generic = env('generic');
    assert.equal(generic.Catalog__DelegatedOnly,'true');
    assert.equal(delegation.CATALOG_MODE,'enforce');
    assert.equal(delegation.CATALOG_GENERIC_SHA256,generic.Catalog__Sha256);
    assert.equal(generic.Catalog__DelegationSha256,delegation.CATALOG_SHA256);
    assert.deepEqual(generic.Catalog__Environment,delegation.CATALOG_ENVIRONMENT);
    assert.equal(delegation.CATALOG_ENVIRONMENT.configMapKeyRef.key,'environment');
    assert.equal(delegation.CATALOG_APPROVED_SHA256.configMapKeyRef.name,'catalog-approval');
    assert.equal(hash(mounted('delegation','catalog-delegation','delegation.json')),delegation.CATALOG_SHA256);
    assert.equal(hash(mounted('generic','catalog-generic','generic.json')),generic.Catalog__Sha256);
    assert(!('WORKLOAD_KEY' in delegation || 'Audit__OrderIngressKey' in generic));
    const workloads = JSON.parse(files['identity-plan.json']).workloads;
    assert.deepEqual(workloads.map(w=>w.name),included?['inventory','order']:['order']);
    for (const {name,audit} of workloads) {
      const proof = delegation[name.toUpperCase()+'_WORKLOAD_KEY'].secretKeyRef;
      assert.deepEqual(proof,{name:name+'-proof',key:'workload'});
      assert.deepEqual(env(name).Delegation__WorkloadKey.secretKeyRef,proof);
      assert.equal(pod(name).volumes.find(v=>v.name==='tls').secret.secretName,name+'-tls');
      const rule = auth.rules.find(r=>r.target.tools.some(t=>t.backend===name));
      assert.match(rule.cel,/pilot.*enabled/);
      const egress = one('NetworkPolicy',name).spec.egress.filter(e=>e.to[0].podSelector?.matchLabels.app);
      assert.deepEqual(egress.map(e=>[e.to[0].podSelector.matchLabels.app,e.ports[0].port]),
        [['delegation',8080],['generic',8444],[name,8444]]);
      for (const {tool,path} of audit) {
        const key = generic['Audit__Workloads__'+name+'__Tools__'+tool+'__Key'].secretKeyRef;
        assert.deepEqual(key,{name:name+'-proof',key:'audit-'+tool});
        assert.deepEqual(env(name)['Audit__Tools__'+tool+'__Key'].secretKeyRef,key);
        assert(mounted('generic','edge','locations.conf').includes('location = '+path+' {\n   if ($ssl_client_s_dn != "CN='+name+'")'));
        assert(mounted(name,'edge','locations.conf').includes('location = '+path+' {'));
      }
    }
  });
}

test('B15 requires a protected profile and budgets simultaneous rollouts even on a hot Generic Pod',async()=>{
  const {capacity,checkIsolation}=await import('./isolation.mjs');
  const names=['inventory','order'];
  for (const value of [undefined,'unlimited',2]) {
    const x=structuredClone(data);
    x.spec.contracts[0].isolation=value;
    assert.throws(()=>releases(x));
  }
  assert.throws(()=>capacity([...names,'warehouse']),/B15/);
  const dir=mkdtempSync(resolve(output,'budget-'));
  writeBundle(dir,active.files);
  const docs=parse(execFileSync('kubectl',['kustomize',dir],{encoding:'utf8'}));
  assert.deepEqual(checkIsolation(docs,names),JSON.parse(active.files['isolation.json']));
  assert.equal(capacity(names).peak,4);
  for (const mutate of [
    ({app})=>app.env.find(e=>e.name==='RateLimit__MaxConcurrent').value='16',
    ({app})=>app.env.push({name:'ratelimit__enabled',value:'false'}),
    ({app})=>app.env=app.env.filter(e=>e.name!=='RateLimit__PermitsPerMinute'),
    ({app})=>app.args=['--RateLimit:MaxConcurrent=30'],
    ({app})=>delete app.resources.limits.memory,
    ({spec})=>spec.replicas++,
    ({spec})=>spec.strategy.rollingUpdate.maxSurge='100%',
    ({spec})=>spec.template.spec.volumes.find(v=>v.name==='keys').secret.items.push({key:'x',path:'RateLimit__Enabled'}),
    ({pool})=>pool.value='4',
    ({proxy})=>proxy['locations.conf']='',
    ({objects})=>objects.push({kind:'HorizontalPodAutoscaler'})
  ]) {
    const objects=structuredClone(docs);
    const spec=objects.find(o=>o.kind==='Deployment' && o.metadata.name==='inventory').spec;
    const app=spec.template.spec.containers.find(c=>c.name==='inventory');
    const pool=objects.find(o=>o.kind==='Deployment' && o.metadata.name==='generic')
      .spec.template.spec.containers.find(c=>c.name==='postgrest').env.find(e=>e.name==='PGRST_DB_POOL');
    const proxy=objects.find(o=>o.kind==='ConfigMap' && o.metadata.name.startsWith('inventory-edge-')).data;
    mutate({app,pool,proxy,spec,objects});
    assert.throws(()=>checkIsolation(objects,names),/B15/);
  }
});
