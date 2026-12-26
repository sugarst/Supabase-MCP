// Offline only. No access to cluster credentials and no database writes.
import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import {createHash} from 'node:crypto';
import {lstatSync, readdirSync, readFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {parse,parseAllDocuments} from 'yaml';
import {capacity,checkIsolation} from './isolation.mjs';
import {z} from 'zod';
import {inputs, inventoryOnly, partners, releases} from './business.mjs';
import {strictJson} from './sources.mjs';

const hash = value => createHash('sha256').update(value).digest('hex');
const digest = z.string().regex(/^[a-f0-9]{64}$/);
const reference = z.string().regex(/^[A-Za-z0-9._/-]{1,96}$/);
const component = z.string().regex(/^[a-z][a-z0-9]{0,23}$/);
const requestSchema = z.strictObject({
  environment:z.string().regex(/^[a-z][a-z0-9-]{0,47}$/),
  profile:z.enum(['business','inventory-only','partners']),
  revision:z.int().positive(),
  directory:z.string().min(1),
  previous:z.strictObject({directory:z.string().min(1),manifestSha256:digest}).nullable(),
  visibility:z.record(z.string().regex(/^[a-z][a-z0-9_]{0,62}$/),z.boolean())
});
const lock = z.record(component,z.string().regex(/^sha256:[0-9a-f]{64}$/));
const approvalSchema = z.strictObject({
  planSha256:digest, businessApproval:reference, dataApproval:reference
});
const read = path => strictJson(readFileSync(path,'utf8'),path);
const canonical = obj => JSON.stringify(obj,(_,v)=>v && typeof v==='object' && !Array.isArray(v)
  ? Object.fromEntries(Object.keys(v).sort().map(k=>[k,v[k]])) : v);
const unique = items => [...new Set(items)].sort();
const minus = (a,b) => a.filter(item=>!b.includes(item)).sort();

export function verified(directory, trusted) {
  assert(lstatSync(directory).isDirectory(),'expected a real release directory');
  const file = name => {
    assert(/^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(name),'invalid release filename');
    const path = resolve(directory,name);
    assert(lstatSync(path).isFile(),'non-regular release file');
    return readFileSync(path);
  };
  const raw = file('manifest.json');
  assert.equal(hash(raw),trusted,'manifest does not match trusted digest');
  const manifest = strictJson(raw.toString('utf8'),'manifest.json');
  const names = Object.keys(manifest.sha256);
  assert.deepEqual(readdirSync(directory).sort(),[...names,'manifest.json'].sort(),'unexpected release files');
  const contents = Object.create(null);
  for (const name of names) {
    const data = file(name);
    assert.equal(hash(data),manifest.sha256[name],'release drift: '+name);
    contents[name] = data.toString('utf8');
  }
  const json = name=>strictJson(contents[name],name);
  const policy = json('delegation.json'), generic = json('generic.json'), client = json('workbuddy.json');
  const contracts = json('contracts.json'), identity = json('identity-plan.json');
  const images = Object.fromEntries(parse(contents['kustomization.yaml']).images.map(i=>[i.name.split('/').at(-1),i.digest]));
  lock.parse(images);
  assert.equal(policy.releaseId,generic.releaseId);
  assert.equal(manifest.releaseId,policy.releaseId+'-r'+policy.revision);
  assert.equal(client.releaseId,manifest.releaseId);
  assert.equal(identity.releaseId,manifest.releaseId);
  const tools = [...policy.direct,...policy.rules].map(t=>t.tool).sort();
  assert.deepEqual(tools,client.tools);
  assert.deepEqual(tools,Object.keys(contracts).sort());
  assert(!minus(client.retryOnSession404,tools).length,'invalid retry set');
  return {manifest,policy,generic,contracts,identity,images};
}

export function checkedRender(directory,manifestSha256,bundle) {
  const raw=execFileSync('kubectl',['kustomize',directory],{encoding:'utf8'});
  verified(directory,manifestSha256);
  const objects=parseAllDocuments(raw).map(doc=>{
    assert(!doc.errors.length && !doc.warnings.length);
    return doc.toJS({maxAliasCount:100});
  });
  const isolation=checkIsolation(objects,bundle.identity.workloads.map(w=>w.name));
  const file=readFileSync(resolve(directory,'isolation.json'),'utf8');
  assert.equal(hash(file),bundle.manifest.sha256['isolation.json'],'B15: isolation drift');
  assert.deepEqual(strictJson(file,'isolation.json'),isolation,'B15: budget mismatch');
  return {objects,isolation};
}

// Include downstream requirements so widening a read also appears on every dependent business tool.
function facts(bundle) {
  const facts = new Map();
  if (!bundle) return facts;
  const {policy,generic,contracts} = bundle;
  for (const item of policy.direct) {
    const table = generic.tables[item.resource.slice(7)];
    const permissions = unique([...item.scopes,...(table?.operations[item.operation]??[])]);
    const binding = {resource:item.resource,operation:item.operation,key:item.key};
    facts.set(item.tool,{permissions,binding,contract:hash(canonical(contracts[item.tool]))});
  }
  for (const rule of policy.rules) {
    const target = facts.get('generic__'+rule.target);
    const permissions = unique([...target.permissions,rule.scope,'pilot=enabled',
      ...(rule.table ? [...policy.metadata[rule.table],...generic.tables[rule.table].metadataScopes] : [])]);
    facts.set(rule.tool,{permissions,binding:rule,contract:hash(canonical(contracts[rule.tool]))});
  }
  return facts;
}

// Resource visibility can change without renaming a tool or changing its input schema.
function resourceChanges(previous,current) {
  function resources(bundle) {
    const map = new Map();
    if (!bundle) return map;
    const {generic,policy} = bundle;
    for (const [name,table] of Object.entries(generic.tables))
      map.set('public.'+name,{type:'table',columns:table.columns,
        metadata:unique([...table.metadataScopes,...(policy.metadata[name]??[])])});
    for (const [name,requirements] of Object.entries(generic.views))
      map.set('public.'+name,{type:'view',columns:[],
        metadata:unique([...requirements,...(policy.metadata[name]??[])])});
    return map;
  }
  const before = resources(previous), after = resources(current);
  const changes = [];
  for (const name of unique([...before.keys(),...after.keys()])) {
    const old = before.get(name), next = after.get(name);
    if (canonical(old)===canonical(next)) continue;
    changes.push({name,from:old?.type??null,to:next?.type??null,
      columnsAdded:minus(next?.columns??[],old?.columns??[]),
      columnsRemoved:minus(old?.columns??[],next?.columns??[]),
      requirementsDropped:minus(old?.metadata??[],next?.metadata??[]),
      requirementsAdded:minus(next?.metadata??[],old?.metadata??[])});
  }
  return changes;
}

export function difference(previous,current) {
  const before = facts(previous), after = facts(current);
  const added = minus([...after.keys()],[...before.keys()]);
  const removed = minus([...before.keys()],[...after.keys()]);
  const expanded = [], restricted = [], remapped = [], contracts = [];
  for (const [tool,item] of after) {
    const old = before.get(tool);
    if (!old) continue;
    if (minus(old.permissions,item.permissions).length) expanded.push(tool);
    if (minus(item.permissions,old.permissions).length) restricted.push(tool);
    if (canonical(old.binding)!==canonical(item.binding)) remapped.push(tool);
    if (old.contract!==item.contract) contracts.push(tool);
  }
  const permissions = m=>Object.fromEntries([...m].map(([key,v])=>[key,v.permissions]));
  const projections = bundle=>bundle ? {resources:bundle.generic.tables,views:bundle.generic.views,
    metadata:bundle.policy.metadata} : {};
  return {added,removed,expanded,restricted,remapped,contracts,
    before:permissions(before),after:permissions(after),resources:resourceChanges(previous,current),
    previousProjection:projections(previous),projection:projections(current)};
}

export function planDelivery(raw,images,commit,dirty=false) {
  const request = requestSchema.parse(raw);
  const input = ({business:inputs,'inventory-only':inventoryOnly,partners})[request.profile]();
  const builds = releases(input,lock.parse(images));
  assert.deepEqual(builds,releases(input,images),'non-reproducible release');
  const expected = builds.find(b=>b.revision===request.revision);
  assert(expected,'revision not in the registered plan');
  const manifestSha256 = hash(expected.files['manifest.json']);
  const current = verified(request.directory,manifestSha256);
  const {isolation}=checkedRender(request.directory,manifestSha256,current);
  const previous = request.previous && verified(request.previous.directory,request.previous.manifestSha256);
  assert((previous?.policy.revision??0)<request.revision,'rollback requires a new revision');
  // Until drain completes, a retired workload can still be consuming a slot.
  capacity([...new Set([...(previous?.identity.workloads??[]),...current.identity.workloads].map(w=>w.name))]);
  const pairs = bundle=>(bundle?.identity.workloads??[]).flatMap(w=>w.audit.map(a=>a.path));
  assert.deepEqual(current.identity.retired.map(p=>p.path).sort(),minus(pairs(previous),pairs(current)),
    'retirement plan does not match the actual predecessor');
  if (previous && canonical(previous.generic)===canonical(current.generic) &&
      canonical(pairs(previous))!==canonical(pairs(current))) {
    for (const key of ['generic','delegation','gateway','edge','postgrest'])
      assert.equal(current.images[key],previous.images[key],'shared image changed during service transition: '+key);
  }
  if (request.profile==='partners') {
    const index = builds.indexOf(expected);
    assert.equal(previous?.policy.revision,builds[index-1]?.revision,'partner transition out of sequence');
    if (index===0) assert.equal(current.identity.workloads.some(w=>!inputs().snapshots.has(w.name)),false,
      'a partner must enter through a reviewed transition');
  }
  if (previous && request.profile==='partners') {
    const delta = difference(previous,current);
    for (const key of ['expanded','restricted','remapped','contracts','resources'])
      assert.deepEqual(delta[key],[],'unexpected change to retained tools: '+key);
    const original = inputs().snapshots;
    assert([...delta.added,...delta.removed].every(t=>!original.has(t.split('__')[0])),
      'cannot add or remove existing services in partner profile');
    assert.deepEqual(current.generic,previous.generic,'partner cannot change data projection');
    assert.deepEqual(request.visibility,{},'partner cannot change data visibility');
    for (const {name} of current.identity.workloads) {
      if (previous.identity.workloads.some(w=>w.name===name))
        assert.equal(current.images[name],previous.images[name],'unrelated workload changed: '+name);
    }
  }
  for (const [table,enabled] of Object.entries(request.visibility)) {
    assert(Object.hasOwn(current.generic.tables,table) ||
      (!enabled && Object.hasOwn(previous?.generic.tables??{},table)),'unmanaged table');
  }
  const record = {environment:request.environment,releaseId:current.manifest.releaseId,
    revision:request.revision,previousId:previous?.manifest.releaseId??null,
    previousManifestSha256:request.previous?.manifestSha256??null,
    manifestSha256,policySha256:current.manifest.sha256['delegation.json'],
    genericSha256:current.manifest.sha256['generic.json'],
    sourceCommit:z.string().regex(/^[0-9a-f]{40}$/).parse(commit),visibility:request.visibility};
  const plan = {record,dirty,isolation,profile:request.profile,images:current.images,
    previousImages:previous?.images??{},changes:difference(previous,current),
    retired:current.identity.retired,identity:current.identity};
  return {...plan,planSha256:hash(canonical(plan))};
}

export function activation(proposal,input) {
  const {planSha256,...plan} = proposal;
  const approved = approvalSchema.parse(input);
  assert.deepEqual(plan.isolation,capacity(plan.identity.workloads.map(w=>w.name)),'B15: approval budget drift');
  assert(!plan.dirty,'activation requires a clean source tree');
  assert.equal(hash(canonical(plan)),planSha256,'plan drift');
  assert.equal(approved.planSha256,planSha256,'approval does not match this plan');
  assert.notEqual(approved.businessApproval,approved.dataApproval,'separate review references required');
  const json = canonical({...plan.record,...approved});
  assert(!json.includes("'") && !json.includes('\\'),'unexpected SQL literal');
  return "begin;\nselect mcp_private.publish_catalog('"+json+"'::jsonb);\ncommit;";
}

if (import.meta.main) {
  const [action,file,approval,...extra] = process.argv.slice(2);
  assert((action==='plan' && !approval || action==='activation' && approval) && file && !extra.length,
    'delivery.mjs plan request.json | activation request.json approval.json');
  assert(process.env.MCP_CATALOG_IMAGES,'a reviewed image lock is required');
  const git = (...args)=>execFileSync('git',args,{cwd:import.meta.dirname,encoding:'utf8'}).trim();
  const proposal = planDelivery(read(file),read(process.env.MCP_CATALOG_IMAGES),git('rev-parse','HEAD'),
    git('status','--porcelain','--untracked-files=normal').length>0);
  console.log(action==='plan' ? JSON.stringify(proposal,null,2) : activation(proposal,read(approval)));
}
