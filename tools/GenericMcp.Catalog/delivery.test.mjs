import test from 'node:test';
import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {mkdtempSync} from 'node:fs';
import {resolve} from 'node:path';
import {inputs,inventoryOnly,releases,writeBundle} from './business.mjs';
import {activation,planDelivery,difference} from './delivery.mjs';
import {output} from './sources.mjs';

const hash = value=>createHash('sha256').update(value).digest('hex');
const images = Object.fromEntries(['generic','delegation','gateway','edge','postgrest','inventory','order']
  .map(name=>[name,'sha256:'+hash('offline-'+name)]));
const commit = 'b'.repeat(40);
const stock = 'inventory__check_stock';
const fixtures = {};
for (const [profile,load] of [['inventory-only',inventoryOnly],['business',inputs]]) {
  const builds = releases(load(),images);
  let previous = null;
  fixtures[profile] = builds.map(({revision,files})=>{
    const directory = mkdtempSync(resolve(output,'delivery-'));
    writeBundle(directory,files);
    const request = {environment:'lab',profile,directory,revision,previous,visibility:{}};
    previous = {directory,manifestSha256:hash(files['manifest.json'])};
    return {request,files};
  });
  test('reproducible '+profile+' grants, retirement and reactivation',()=>{
    const plans = fixtures[profile].map(({request})=>planDelivery(request,images,commit));
    assert.equal(plans[0].record.previousId,null);
    assert.deepEqual(plans[1].changes.added,[stock]);
    assert.deepEqual(plans[2].changes.removed,[stock]);
    assert.equal(plans[2].retired[0].tool,'check_stock');
    assert(plans[1].changes.after[stock].includes('inventory.read'));
    assert(plans[1].changes.after[stock].includes('role:authenticated'));
    if (profile==='business') {
      assert.deepEqual(plans[3].changes.added,[stock]);
      assert.notEqual(plans[3].record.policySha256,plans[1].record.policySha256);
      assert.equal(plans[3].record.genericSha256,plans[1].record.genericSha256);
    }
    for (const plan of plans) {
      const sql = activation(plan,{planSha256:plan.planSha256,businessApproval:'BUS-1',dataApproval:'DATA-1'});
      assert(sql.includes(plan.record.manifestSha256));
      assert(sql.includes(plan.planSha256));
      assert(!sql.includes('set_catalog_block'));
    }
  });
}

const [one,two,three] = fixtures['inventory-only'];
test('authority drift reports inherited restrictions, expansions, remaps and contract changes',()=>{
  const read = name=>JSON.parse(two.files[name+'.json']);
  const before = {generic:read('generic'),policy:read('delegation'),contracts:read('contracts')};
  const after = structuredClone(before);
  after.policy.direct.find(t=>t.operation==='row.get').scopes.pop();
  after.policy.direct.find(t=>t.operation==='row.list').scopes.push('more.read');
  after.policy.rules[0].from='other';
  after.contracts[stock].description+='!';
  const report = difference(before,after);
  assert.deepEqual(report.expanded.sort(),['generic__get_stock_items',stock]);
  assert.deepEqual(report.restricted,['generic__list_stock_items']);
  assert.deepEqual(report.contracts,[stock]);
  assert.deepEqual(report.remapped,[stock]);
});
test('column and metadata changes remain visible when SDK tools do not change',()=>{
  const read = name=>JSON.parse(two.files[name+'.json']);
  const before = {generic:read('generic'),policy:read('delegation'),contracts:read('contracts')};
  const after = structuredClone(before);
  after.generic.tables.stock_items.columns = ['id','sku','extra'];
  after.policy.metadata.stock_items = ['generic.read'];
  after.generic.tables.stock_items.metadataScopes.push('more.read');
  const report = difference(before,after);
  assert.deepEqual(report.contracts,[]);
  assert.deepEqual(report.resources,[{name:'public.stock_items',from:'table',to:'table',
    columnsAdded:['extra'],columnsRemoved:['available'],
    requirementsDropped:['inventory.read'],requirementsAdded:['more.read']}]);
});
for (const tamper of ['content','digest','extra']) {
  test('reject '+tamper+' drift even with local manifest edits',()=>{
    const directory = mkdtempSync(resolve(output,'drift-'));
    const files = {...one.files};
    if (tamper==='extra') files['extra.sql']='select 1;';
    else {
      files['route.yaml']+='\n';
      if (tamper==='digest') {
        const m = JSON.parse(files['manifest.json']);
        m.sha256['route.yaml']=hash(files['route.yaml']);
        files['manifest.json']=JSON.stringify(m);
      }
    }
    writeBundle(directory,files);
    assert.throws(()=>planDelivery({...one.request,directory},images,commit),/drift|trusted digest|unexpected release files/);
  });
}
test('stale approval, unclean build, forged record, reused reference and unmanaged table are refused',()=>{
  const plan = planDelivery(two.request,images,commit);
  const approval = {planSha256:plan.planSha256,businessApproval:'A',dataApproval:'B'};
  assert.throws(()=>activation(plan,{...approval,dataApproval:'A'}));
  assert.throws(()=>activation(plan,{...approval,dataApproval:"invalid'"}));
  assert.throws(()=>activation({...plan,dirty:true},approval));
  assert.throws(()=>activation(planDelivery({...two.request,environment:'other'},images,commit),approval));
  assert.throws(()=>planDelivery({...two.request,visibility:{unmanaged:true}},images,commit));
  plan.record.environment='other';
  assert.throws(()=>activation(plan,approval));
});
test('stale predecessor, downgrade and unauthorized public image changes stop before activation',()=>{
  assert.throws(()=>planDelivery({...three.request,previous:two.request.previous},images,commit),/retirement/);
  assert.throws(()=>planDelivery({...one.request,previous:three.request.previous},images,commit),/new revision/);
  const lock = {...images,generic:'sha256:'+hash('other')};
  const directory = mkdtempSync(resolve(output,'changed-'));
  writeBundle(directory,releases(inventoryOnly(),lock)[1].files);
  assert.throws(()=>planDelivery({...two.request,directory},lock,commit),/shared image changed/);
});
