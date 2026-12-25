// Trusted policy, independent of the business repository and the archive under review.
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {strictJson} from './sources.mjs';

const source = readFileSync(new URL('../../catalog/business/isolation.v1.json',import.meta.url),'utf8');
export const budget = strictJson(source,'isolation.v1.json');
const w = budget.workload;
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
  const pods = names.length*(w.replicas+w.maxSurge);
  const peak = pods*w.maxConcurrent;
  assert(peak+budget.reserved<=Math.min(budget.pool,budget.genericConcurrency),fail);
  assert(pods*w.permitsPerMinute+budget.reservedPerMinute<=budget.genericPerMinute,fail);
  return {policy:budget,services:[...names].sort(),peak};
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
    const s=spec(name), pod=s.template.spec, c=app(s,name);
    assert.equal(s.replicas,w.replicas,fail);
    assert.deepEqual(s.strategy.rollingUpdate,{maxSurge:w.maxSurge,maxUnavailable:0},fail);
    assert.equal(s.strategy.type??'RollingUpdate','RollingUpdate',fail);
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
