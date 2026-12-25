// Exercise the real probe with the buffered response surface of m2-client.mjs, without a cluster.
import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {runInNewContext} from 'node:vm';

const source = readFileSync(new URL('../k3s/lifecycle-client.mjs', import.meta.url),'utf8');
const names = ['exampleunit1__first','exampleunit2__second'];

async function scenario(selection, status, mismatch = '') {
  const contract = {version:2, service:'example', rule:{tool:names[selection],expected:'changed'},
    tools:['first','second'].map((name,i)=>({unit:'exampleunit'+(i+1), name, from:name+'Id',
      arguments:{}, target:i?'get_stock_items':'get_orders', expected:name}))};
  const steps = [];
  let trace=0, offline=false, cooldowns=0;
  const context = {
    input:{probe:{stage:'fault',contract,baseline:[]},policy:'fixed',stock:'item'},
    desktop:{}, userA:{}, own:'order', login:async()=>({access_token:'test'}),
    start:async()=>{}, consent:async()=>{}, list:async()=>names,
    preview:async()=>({releaseDigest:'fixed',tools:names.map(name=>({name}))}),
    api:async(user,path,body)=>body?.tools[0].name, success:async response=>response,
    open:async pat=>[pat], randomUUID:()=>String(++trace), delay:async ms=>{ if (ms===62000) cooldowns++; },
    requireOk:(ok,reason)=>assert.ok(ok,reason),
    step:async phase=>{
      steps.push(phase);
      if (phase==='stop') { assert.equal(cooldowns,1); offline=true; }
      if (phase==='resume') offline=false;
    },
    rawCall:async (pat,name)=>{
      assert.ok(offline);
      if (pat!==name) return {status:mismatch==='permissions'?200:403};
      assert.equal(name,names[selection]);
      const raw=JSON.stringify(mismatch==='false-success'?{result:{}}:{error:{code:-32603}});
      return {status,ok:status===200,headers:{},text:async()=>raw,json:async()=>JSON.parse(raw)};
    },
    order:async()=>String(++trace),
    tool:async (pat,name)=>{
      if(name==='generic__get_stock_items') return {available:2};
      assert.equal(pat,name);
      if(offline) assert.notEqual(name,names[selection]);
      return {result:offline && mismatch==='peer'?'changed':contract.tools[names.indexOf(name)].expected,
        traceId:String(++trace)};
    }
  };
  const result = await runInNewContext(source+'\nexecute()',context);
  assert.deepEqual(steps,['replace','stop','resume','recovered']);
  assert.equal(cooldowns,4);
  assert.equal(result.events.length,46);
  assert.equal(result.blocked,8);
  assert.deepEqual([...result.failures],Array(4).fill(status));
  for(const key of ['peer','order','generic']) assert.equal(result.latency[key].length,20);
}

test('fault probe supports both slots, buffered HTTP errors and explicit MCP failures', async()=>{
  for(const slot of [0,1]) for(const code of [500,502,503,504,200]) await scenario(slot,code);
});

test('a denial, false success, peer drift or permission leak cannot qualify as isolation',async()=>{
  await assert.rejects(scenario(1,403),/unexpected-outage/);
  await assert.rejects(scenario(0,200,'false-success'),/false-success/);
  await assert.rejects(scenario(1,500,'peer'),/result-/);
  await assert.rejects(scenario(0,503,'permissions'),/denied-/);
});
