// Synthetic approvals for disposable namespaces only. No kubectl apply or SQL execution.
import assert from 'node:assert/strict';
import {existsSync,readFileSync,writeFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {inputs,partners,releases,writeBundle} from '../../tools/GenericMcp.Catalog/business.mjs';
import {activation,planDelivery} from '../../tools/GenericMcp.Catalog/delivery.mjs';
import {implementation} from '../../tools/GenericMcp.Catalog/implementation.mjs';

const [destination,commit,profile='business',trial] = process.argv.slice(2);
assert(['business','partners'].includes(profile));
const external = profile==='partners';
assert(!trial || (trial==='lifecycle' && external));
const read = file=>JSON.parse(readFileSync(resolve(destination,file),'utf8').replace(/^\uFEFF/,''));
const base = read('images.json'), refs = read('refs.json');
const proofs = read('proofs.json'), sdk = read('locks.json');
const owner = read('owner.json');
const trialInput = trial && read('lifecycle.json');
const workloads = trial ? trialInput.workloads ?? {[trialInput.case.service]:trialInput.builds} : {partner:[{image:refs.partner}]};
const externalImages=Object.fromEntries(Object.entries(workloads).map(([name,[a]])=>[name,a.image]));
if (trial) {
  for (const [service,[{image,lock,snapshot}]] of Object.entries(workloads)) {
    assert.equal(sdk[service],lock);
    assert.equal(trialInput.registry.registrations.find(r=>r.service===service).snapshotSha256,snapshot);
    assert(/^[^@\s]+@sha256:[a-f0-9]{64}$/.test(image));
  }
  assert.deepEqual(partners().spec.releases,trialInput.registry.releases);
}
assert(/^mcp-verify-m4-[a-f0-9]{8}$/.test(owner.name));
assert(/^[a-f0-9]{40}$/.test(commit));
const digest = ref=>ref.split('@')[1];
for (const key of trial ? ['a','inventory','generic'] : ['a','b','inventory','generic',...(external?['partner']:[])]) {
  assert(/^[^@\s]+@sha256:[0-9a-f]{64}$/.test(refs[key]));
  assert.equal(digest(refs[key]),proofs[key].digest);
  assert(/^[0-9a-f]{40}$/.test(proofs[key].commit));
}
if (!trial) {
  assert.notEqual(proofs.a.commit,proofs.b.commit);
  assert.notEqual(digest(refs.a),digest(refs.b));
}
assert.deepEqual(proofs.order,proofs.a);
assert.equal(proofs.delegation.digest,digest(base.delegation));
if (!trial) {
  assert.deepEqual(Object.keys(proofs.a.files).sort(),Object.keys(proofs.b.files).sort());
  assert.deepEqual(Object.keys(proofs.a.files).filter(k=>proofs.a.files[k]!==proofs.b.files[k]),['OrderMcp.Domain.dll']);
}
const env = 'm4-isolated';
let previous=null;
for (const [i,revision] of (external?partners().spec.releases.map(r=>r.revision):[1,2,4]).entries()) {
  // Deliberately stale platform lock on the next release, to prove the approved A is retained.
  const images = {...base, ...externalImages, generic:refs.generic, inventory:refs.inventory,
    order:!external && revision===4?base.order:refs.a, gateway:base.router};
  const lock = Object.fromEntries(['generic','delegation','gateway','edge','postgrest','inventory','order',...(external?Object.keys(workloads):[])]
    .map(k=>[k,digest(images[k])]));
  const {files}=releases(external?partners():inputs(),lock).find(r=>r.revision===revision);
  const directory = resolve(destination,'r'+revision);
  if (external && !trial && existsSync(resolve(destination,'plan-'+revision+'.json'))) {
    // Resume the same lab from a verified, already activated prefix. Never rewrite its source or approvals.
    const prior=read('plan-'+revision+'.json');
    assert.deepEqual(owner,prior.owner);
    assert.equal(prior.archive.directory,directory);
    assert.equal(prior.archive.epoch,i+1);
    const rebuilt=planDelivery({directory,revision,previous,environment:env,profile,
      visibility:revision===1?{stock_items:true}:{}},lock,prior.plan.record.sourceCommit);
    assert.deepEqual(rebuilt,prior.plan);
    assert.equal(prior.archive.manifest,rebuilt.record.manifestSha256);
    previous={directory,manifestSha256:prior.archive.manifest};
    continue;
  }
  writeBundle(directory,files);
  const request={directory,revision,previous,environment:env,profile,
    visibility:revision===1?{stock_items:true}:{}};
  const plan=planDelivery(request,lock,commit);
  const sql=activation(plan,{planSha256:plan.planSha256,businessApproval:'lab-business-'+owner.name,
    dataApproval:'lab-data-'+owner.name});
  const archive={directory,manifest:plan.record.manifestSha256,environment:env,epoch:i+1,
    sdk:Object.fromEntries(plan.identity.workloads.map(w=>[w.name,sdk[w.name]]))};
  const {state,renderedSha256}=implementation(archive);
  assert.equal(state.active,plan.record.policySha256);
  previous={directory,manifestSha256:archive.manifest};
  writeFileSync(resolve(destination,'plan-'+revision+'.json'),JSON.stringify({
    owner,archive,plan,sql,renderedSha256,state},null,2),{flag:'wx'});
  console.log('PASS verified immutable platform archive',revision,archive.manifest);
}
