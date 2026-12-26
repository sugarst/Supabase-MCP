// Offline only. kubectl kustomize does not contact a cluster or apply resources.
import assert from 'node:assert/strict';
import {execFileSync} from 'node:child_process';
import {createHash} from 'node:crypto';
import {readFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {parseAllDocuments} from 'yaml';
import {destination} from './release.mjs';
import {budget} from './isolation.mjs';

function parse(text) {
  return parseAllDocuments(text).map(doc=>{
    assert.deepEqual(doc.errors, []);
    return doc.toJS({maxAliasCount:100});
  });
}

const digests = JSON.parse(readFileSync(resolve(destination,'manifest.json'),'utf8')).sha256;
const hash = str => createHash('sha256').update(str).digest('hex');
for (const [mode,path] of [['shadow',destination],['enforce',resolve(import.meta.dirname,'../../deploy/k3s/phase2-enforce')]]) {
  const resources = parse(execFileSync('kubectl',['kustomize',path],{encoding:'utf8'}));
  const one = (kind,name) => {
    const items = resources.filter(d=>d.kind===kind && d.metadata.name===name);
    assert.equal(items.length,1,kind+'/'+name);
    return items[0];
  };
  function container(name,container=name) {
    const spec = one('Deployment',name).spec.template.spec;
    const c = spec.containers.find(c=>c.name===container);
    const env = Object.fromEntries((c.env??[]).map(e=>[e.name,e.value??e.valueFrom]));
    const config = mount => {
      const volume = c.volumeMounts.find(v=>v.mountPath===mount);
      assert.equal(volume.readOnly,true);
      return one('ConfigMap',spec.volumes.find(v=>v.name===volume.name).configMap.name).data;
    };
    return {env,config};
  }
  const generic = container('generic'), delegation = container('delegation');
  const order = container('order');
  assert.equal(order.env.RateLimit__Enabled,'true');
  assert.equal(order.env.RateLimit__MaxConcurrent,String(budget.workload.maxConcurrent));
  assert.equal(order.env.RateLimit__PermitsPerMinute,String(budget.workload.permitsPerMinute));
  const peak = (budget.workload.replicas+budget.workload.maxSurge)*budget.workload.maxConcurrent;
  assert(peak+budget.reserved<=Number(container('generic','postgrest').env.PGRST_DB_POOL));
  assert(container('order','edge').config('/config')['locations.conf']
    .includes('limit_conn business_reads '+budget.workload.maxConcurrent+';'));
  const route = container('gateway').config('/config')['route.yaml'];
  assert.equal(hash(route),digests['route.yaml']);
  const jwks = '{"keys":[]}';
  assert.equal(parse(route.replace('__PUBLIC_JWKS__',jwks)).find(d=>d.kind==='ConfigMap').data.jwks,jwks);
  assert.equal(hash(container('gateway','edge').config('/config')['locations.conf']),digests['gateway.conf']);
  assert.equal(hash(generic.config('/catalog')['generic.json']),generic.env.Catalog__Sha256);
  assert.equal(hash(delegation.config('/catalog')['delegation.json']),delegation.env.CATALOG_SHA256);
  assert.equal(generic.env.Catalog__Sha256,digests['generic.json']);
  assert.equal(delegation.env.CATALOG_SHA256,digests['delegation.json']);
  assert.equal(generic.env.Catalog__ComparisonOnly,String(mode==='shadow'));
  assert.equal(generic.env.Catalog__DelegatedOnly,String(mode==='enforce'));
  assert.equal(generic.env.Kestrel__Endpoints__Capabilities__ClientCertificateMode,'RequireCertificate');
  assert.equal(generic.env.Catalog__DelegationCertificateSha256.configMapKeyRef.name,'catalog-verification');
  assert.equal(delegation.env.CATALOG_MODE,mode);
  assert.equal(delegation.env.CAPABILITIES,'https://generic:8445/internal/capabilities');
  if (mode==='enforce') {
    assert.equal(delegation.env.GENERIC,'https://generic:8445/mcp');
    assert.equal(delegation.env.CATALOG_APPROVED_SHA256.configMapKeyRef.name,'catalog-approval');
  } else {
    assert.equal(delegation.env.CATALOG_APPROVED_SHA256,undefined);
    assert.equal(delegation.env.GENERIC,undefined);
  }
  assert.deepEqual(one('Service','generic').spec.ports.map(p=>p.port).sort(),[8443,8444,8445]);
  const incoming = one('NetworkPolicy','generic').spec.ingress.filter(e=>e.ports.some(p=>p.port===8445));
  assert.deepEqual(incoming,[{from:[{podSelector:{matchLabels:{app:'delegation'}}}],ports:[{port:8445}]}]);
  console.log(mode,'verified pinned policies, authenticated listener, proxy, router and NetworkPolicy');
}
