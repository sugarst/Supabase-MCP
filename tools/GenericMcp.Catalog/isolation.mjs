// Trusted policy, independent of the business repository and the archive under review.
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {strictJson} from './sources.mjs';

const source = readFileSync(new URL('../../catalog/business/isolation.v1.json',import.meta.url),'utf8');
export const budget = strictJson(source,'isolation.v1.json');
const w = budget.workload;
export const unit = strictJson(readFileSync(new URL('../../catalog/business/isolation.tool-v1.json',import.meta.url),'utf8'),'tool-v1');
export const isUnit = name => /^[a-z][a-z0-9]{0,18}unit[12]$/.test(name);
const fail = 'B15: invalid shared resource budget';
const one = entries => {
  assert.equal(entries.length,1,fail);
  return entries[0];
};

export function capacity(names) {
  assert.equal(new Set(names).size,names.length,fail);
  assert.equal(budget.version,1,fail);
  for (const value of [budget.pool,budget.genericConcurrency,budget.reserved,budget.genericPerMinute,
    budget.reservedPerMinute,w.replicas,w.maxSurge,w.maxConcurrent,w.permitsPerMinute])
    assert(Number.isSafeInteger(value) && value>0,fail);
  // A hot Generic Pod may receive every lookup. Never multiply capacity by Generic replicas.
  const units = names.filter(isUnit).sort();
  for (const name of units) assert(units.includes(name.slice(0,-1)+(name.endsWith('1')?'2':'1')),fail);
  assert(unit.strategy==='Recreate' && unit.replicas===1 && unit.maxSurge===0 &&
    unit.maxConcurrent===1 && unit.permitsPerMinute===6,fail);
  const pods = (names.length-units.length)*(w.replicas+w.maxSurge);
  const peak = pods*w.maxConcurrent + units.length*unit.maxConcurrent;
  // Reserve a second minute bucket for each replacement, even without overlapping processes.
  const rate = pods*w.permitsPerMinute + 2*units.length*unit.permitsPerMinute;
  assert(peak+budget.reserved<=Math.min(budget.pool,budget.genericConcurrency),fail);
  assert(rate+budget.reservedPerMinute<=budget.genericPerMinute,fail);
  return {policy:budget,services:[...names].sort(),peak,...(units.length?{units,unit,rate}:{})};
}

function env(app,expected) {
  for (const [key,value] of Object.entries(expected)) {
    const item=one(app.env.filter(e=>e.name.replaceAll(':','__').toLowerCase()===key.toLowerCase()));
    assert.deepEqual(item,{name:key,value:String(value)},fail);
  }
}

export function checkIsolation(objects,names) {
  const deployments=objects.filter(o=>o.kind==='Deployment');
  assert.deepEqual(deployments.map(d=>d.metadata.name).sort(),['generic','gateway','delegation',...names].sort(),fail);
  assert(!objects.some(o=>o.kind==='HorizontalPodAutoscaler'),fail);
  const spec=name=>one(deployments.filter(d=>d.metadata.name===name)).spec;
  const app=(s,name)=>one(s.template.spec.containers.filter(c=>c.name===name));
  const shared=spec('generic');
  env(app(shared,'postgrest'),{PGRST_DB_POOL:budget.pool});
  env(app(shared,'generic'),{RateLimit__MaxConcurrent:budget.genericConcurrency,
    RateLimit__PermitsPerMinute:budget.genericPerMinute,RateLimit__Enabled:true});
  const genericKeys=one(shared.template.spec.volumes.filter(v=>v.name==='keys')).secret.items;
  assert(genericKeys.length && genericKeys.every(i=>!i.path.toLowerCase().includes('ratelimit')),fail);
  for (const name of names) {
    const w=isUnit(name)?unit:budget.workload;
    const s=spec(name), pod=s.template.spec, c=app(s,name);
    assert.equal(s.replicas,w.replicas,fail);
    if (isUnit(name)) {
      assert.deepEqual(s.strategy,{type:w.strategy},fail);
      assert.deepEqual(s.selector.matchLabels,{app:name},fail);
      const service=one(objects.filter(o=>o.kind==='Service' && o.metadata.name===name));
      assert.deepEqual(service.spec.selector,{app:name},fail);
      assert.equal(c.env.filter(e=>e.name.startsWith('Audit__Tools__')).length,1,fail);
      assert(c.env.filter(e=>e.name.startsWith('Audit__Tools__') || e.name==='Delegation__WorkloadKey')
        .every(e=>e.valueFrom?.secretKeyRef?.name===name+'-proof'),fail);
    } else {
      assert.deepEqual(s.strategy.rollingUpdate,{maxSurge:w.maxSurge,maxUnavailable:0},fail);
      assert.equal(s.strategy.type??'RollingUpdate','RollingUpdate',fail);
    }
    assert(!c.command && !c.args && !c.envFrom && !pod.initContainers && pod.containers.length===2,fail);
    env(c,{RateLimit__Enabled:true,RateLimit__MaxConcurrent:w.maxConcurrent,
      RateLimit__PermitsPerMinute:w.permitsPerMinute,SecretsDirectory:'/identity'});
    assert.deepEqual(c.resources.limits,{cpu:w.cpu,memory:w.memory},fail);
    assert.equal(one(c.volumeMounts.filter(m=>m.mountPath==='/identity' && m.readOnly)).name,'keys',fail);
    const keys=one(pod.volumes.filter(v=>v.name==='keys')).secret.items;
    assert.deepEqual(keys,['Issuer','JwksUrl','ExchangeClient'].map(k=>({
      key:'Delegation__'+k,path:'Delegation__'+k})),fail);
    const cm=one(pod.volumes.filter(v=>v.name==='edge')).configMap.name;
    const proxy=one(objects.filter(o=>o.kind==='ConfigMap' && o.metadata.name===cm)).data;
    const expected=readFileSync(new URL('../../deploy/k3s/business/service.conf',import.meta.url),'utf8')
      .replaceAll('\r\n','\n').replaceAll('__SERVICE__',name).split('__AUDIT_LOCATIONS__')[0];
    assert(proxy['locations.conf'].startsWith(expected) &&
      expected.includes('limit_conn business_reads '+w.maxConcurrent+';') &&
      proxy['nginx.conf'].includes('proxy_next_upstream off;'),fail);
  }
  return capacity(names);
}
