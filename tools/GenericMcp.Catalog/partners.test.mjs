import assert from 'node:assert/strict';
import test from 'node:test';
import {createHash} from 'node:crypto';
import {mkdtempSync,readFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {output} from './sources.mjs';
import {partners,releases,writeBundle} from './business.mjs';
import {planDelivery} from './delivery.mjs';

const digest = value=>createHash('sha256').update(value).digest('hex');
const lock = Object.fromEntries(['generic','delegation','gateway','postgrest','edge','order','partner']
  .map(name=>[name,'sha256:'+digest(name)]));

test('untrusted, missing or modified evidence cannot authorize a partner',()=>{
  assert.throws(()=>partners(()=>Buffer.from('{}')),/evidence drift/);
  assert.throws(()=>partners(()=>{throw Error('missing');}),/missing/);
  const bytes = readFileSync(resolve(output,'partner.json'));
  assert.throws(()=>partners(()=>Buffer.from(bytes.toString().replace('order_visible','stock_visible'))),/drift/);
  for (const mode of ['from','target','audit','capacity']) {
    const input = partners();
    const tools = input.spec.contracts.at(-1).tools;
    if (mode==='capacity') input.spec.releases[1].services.push('inventory');
    else if (mode==='audit') input.snapshots.get('partner').workload.service='order';
    else tools[0][mode]=tools[1][mode];
    assert.throws(()=>releases(input),/B15|drift|unbound/);
  }
});

test('onboard and drain preserve existing contracts, projection, workloads and shared images',()=>{
  const plans=[];
  let previous=null;
  const plan=(revision,files,images)=>{
    const directory=mkdtempSync(resolve(output,'partner-'));
    writeBundle(directory,files);
    return {directory,plan:planDelivery({environment:'rehearsal',profile:'partners',revision,directory,
      previous,visibility:revision===1?{stock_items:true}:{}},images,'a'.repeat(40),true)};
  };
  for (const {revision,files} of releases(partners(),lock)) {
    if (revision===5) {
      const later=releases(partners(),lock).find(b=>b.revision===7);
      assert.throws(()=>plan(7,later.files,lock),/out of sequence/);
      const changed={...lock,order:'sha256:'+digest('other')};
      assert.throws(()=>plan(revision,releases(partners(),changed)[1].files,changed),/unrelated workload/);
    }
    const result=plan(revision,files,lock);
    previous={directory:result.directory,manifestSha256:result.plan.record.manifestSha256};
    plans.push(result.plan);
  }
  const [before,active,after,rejoined,retired,retry,final]=plans;
  assert.deepEqual(retry.changes.after,active.changes.after);
  assert.deepEqual(final.changes.after,before.changes.after);
  assert.deepEqual(final.retired,after.retired);
  assert.deepEqual(rejoined.changes.after,active.changes.after);
  assert.deepEqual(retired.changes.after,before.changes.after);
  assert.deepEqual(retired.retired,after.retired);
  assert.deepEqual(before.images,after.images);
  assert.deepEqual(before.changes.after,after.changes.after);
  assert.equal(new Set(plans.map(p=>p.record.genericSha256)).size,1);
  assert.deepEqual(active.identity.workloads.find(w=>w.name==='partner').audit,after.retired);
  assert.deepEqual(after.retired.map(p=>p.tool),['order_seen','stock_seen']);
  assert.equal(active.isolation.peak,4);
});
