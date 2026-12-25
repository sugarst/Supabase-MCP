// Produce review-only plans with synthetic image IDs. Never emit activation SQL or use a cluster.
import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import {createHash} from 'node:crypto';
import {mkdtempSync,writeFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {parseAllDocuments} from 'yaml';
import {inputs,inventoryOnly,releases,writeBundle} from './business.mjs';
import {planDelivery} from './delivery.mjs';
import {output} from './sources.mjs';

const hash = value=>createHash('sha256').update(value).digest('hex');
const commit = execFileSync('git',['rev-parse','HEAD'],{cwd:import.meta.dirname,encoding:'utf8'}).trim();
const base = mkdtempSync(resolve(output,'rehearsal-'));
const report = {offlineOnly:true,sourceBase:commit,profiles:{}};
for (const [profile,load] of [['inventory-only',inventoryOnly],['business',inputs]]) {
  const spec = load();
  const names = ['generic','delegation','gateway','postgrest','edge',...spec.spec.contracts.map(c=>c.service)];
  const lock = Object.fromEntries(names.map(name=>[name,'sha256:'+hash('offline-rehearsal/'+name)]));
  const plans = [];
  let previous = null;
  for (const {revision,files} of releases(spec,lock)) {
    const directory = resolve(base,profile,'r'+revision);
    writeBundle(directory,files);
    const visibility = profile==='inventory-only' && revision===1
      ? Object.fromEntries(spec.spec.data.resources.map(r=>[r.table,true])) : {};
    const plan = planDelivery({environment:'rehearsal',profile,revision,directory,previous,visibility},lock,commit,true);
    const yaml = execFileSync('kubectl',['kustomize',directory],{encoding:'utf8'});
    const objects = parseAllDocuments(yaml).map(doc=>{
      assert(!doc.errors.length && !doc.warnings.length,'invalid offline YAML');
      return doc.toJS({maxAliasCount:100});
    });
    const deployments = objects.filter(obj=>obj.kind==='Deployment');
    const services = plan.identity.workloads.map(w=>w.name);
    assert.deepEqual(deployments.map(d=>d.metadata.name).sort(),['delegation','gateway','generic',...services].sort());
    const containers = deployments.flatMap(d=>d.spec.template.spec.containers);
    assert.deepEqual([...new Set(containers.map(c=>c.name))].sort(),Object.keys(plan.images).sort());
    for (const c of containers)
      assert.equal(c.image,'registry.example.invalid/mcp/'+c.name+'@'+plan.images[c.name]);
    const tools = JSON.parse(files['workbuddy.json']).tools;
    assert.deepEqual(tools,Object.keys(plan.changes.after).sort());
    plans.push({plan,tools,renderedSha256:hash(yaml),files:Object.keys(JSON.parse(files['manifest.json']).sha256).length});
    previous={directory,manifestSha256:plan.record.manifestSha256};
  }
  report.profiles[profile]=plans;
  console.log(profile,plans.map(p=>p.tools.length).join(' -> '),'verified',plans.reduce((n,p)=>n+p.files,0),'files');
}
const destination=resolve(base,'review.json');
writeFileSync(destination,JSON.stringify(report,null,2)+'\n',{flag:'wx'});
console.log('Review only: '+destination);
