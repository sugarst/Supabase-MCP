// Protected operator input only. Render from a verified archive. Never rewrite it or activate SQL.
import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import {createHash} from 'node:crypto';
import {readFileSync} from 'node:fs';
import {parseAllDocuments} from 'yaml';
import {strictJson} from './sources.mjs';
import {verified} from './delivery.mjs';

// Keep Deployment spec hashes interoperable with business_release.deployment_spec.
const hash = value => createHash('sha256').update(JSON.stringify(value,(_,v)=>
  v && typeof v==='object' && !Array.isArray(v)
    ? Object.fromEntries(Object.keys(v).sort().map(k=>[k,v[k]])) : v)).digest('hex');
const sameKeys = (a,b) => assert.deepEqual(Object.keys(a).sort(),Object.keys(b).sort());
const shared = new Set(['generic','gateway','delegation','edge','postgrest']);

export function implementation({directory,manifest,environment,epoch,sdk}, approved) {
  const {policy,identity,contracts,images,manifest:archive} = verified(directory,manifest);
  assert(/^[a-z][a-z0-9-]{0,47}$/.test(environment));
  assert(epoch===null || Number.isSafeInteger(epoch) && epoch>=0);
  const raw = execFileSync('kubectl',['kustomize',directory],{encoding:'utf8'});
  verified(directory,manifest);
  const objects = parseAllDocuments(raw).map(doc=>{
    assert(!doc.errors.length && !doc.warnings.length);
    return doc.toJS({maxAliasCount:100});
  });
  const services = Object.create(null);
  const normalized = structuredClone(objects);
  for (const workload of identity.workloads) {
    const name = workload.name;
    assert(!shared.has(name) && !services[name] && /^[a-z][a-z0-9]{0,23}$/.test(name));
    const rules = policy.rules.filter(r=>r.service===name);
    assert(rules.length && rules.every(r=>Object.hasOwn(contracts,r.tool)));
    const matches = normalized.filter(o=>o.kind==='Deployment' && o.metadata.name===name);
    assert.equal(matches.length,1);
    const deployment = matches[0];
    const apps = deployment.spec.template.spec.containers.filter(c=>c.name===name);
    assert.equal(apps.length,1);
    const image = apps[0].image;
    assert.equal(image.split('@')[1],images[name]);
    delete apps[0].image;
    assert(/^[a-f0-9]{64}$/.test(sdk[name]));
    services[name] = {deployment:name,container:name,image,sdk:sdk[name],spec:hash(deployment.spec),
      contract:hash(rules.map(r=>contracts[r.tool])),rights:hash({rules,workload})};
  }
  sameKeys(services,sdk);
  const state = {environment,manifest,epoch,revision:policy.revision,active:archive.sha256['delegation.json'],
    platform:hash(normalized),services:{...services}};
  if (approved) {
    // The protected ledger already checked compatibility and plan approval. Independently
    // re-derive every field except the approved implementation image, including retired names.
    sameKeys(services,approved.services);
    for (const [name,item] of Object.entries(services)) {
      const image = approved.services[name].image;
      assert(/^[^\s@]+@sha256:[a-f0-9]{64}$/.test(image));
      const target = objects.find(o=>o.kind==='Deployment' && o.metadata.name===name);
      target.spec.template.spec.containers.find(c=>c.name===name).image = image;
      item.image = image;
    }
    assert.deepEqual(state,approved,'incompatible implementation or archive');
  }
  return {state,renderedSha256:hash(objects),objects};
}

if (import.meta.main) {
  const [request,approved,...extra] = process.argv.slice(2);
  assert(request && !extra.length,'implementation.mjs archive.json [approved-state.json]');
  const read = path=>strictJson(readFileSync(path,'utf8'),path);
  console.log(JSON.stringify(implementation(read(request),approved && read(approved))));
}
