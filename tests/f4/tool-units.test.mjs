// Exercise the real probe with the buffered response surface of m2-client.mjs, without a cluster.
import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {runInNewContext} from 'node:vm';
import {sample} from '../k3s/bench.mjs';

for (const mode of ['direct','read','order']) {
  test('paired benchmark samples and teardown: '+mode, async () => {
    const users = [{order:'a',pilot:true},{order:'b',pilot:false}];
    const opened = [], closed = [], seen = new Set();
    const input = {mode, users, batch:'paired', namespace:'lab', rounds:4};
    let calls = 0;
    const client = {
      open(user, path) { assert.equal(path, mode); opened.push(user); return user; },
      call(user, name, args) {
        ++calls;
        seen.add(user.order);
        if (mode === 'order') {
          assert.equal(name,'order__check_order');
          assert.deepEqual(args,{orderId:'a',expectedStatus:'paid'});
          return {result:'match'};
        }
        assert.equal(name,mode === 'direct' ? 'list_orders' : 'generic__list_orders');
        return [{id:user.order}];
      },
      close(user) { closed.push(user); }
    };
    const result = await sample(input,client);
    assert.equal(result.mode, mode);
    assert.equal(result.batch, input.batch);
    assert.equal(result.namespace, input.namespace);
    assert.deepEqual(result.report.map(r=>[r.c,r.n]),[[1,4],[4,16],[8,32],[16,64]]);
    assert(result.report.every(r=>r.p50>0 && r.p50<=r.p95 && r.p95<=r.p99));
    assert.equal(calls, 1 + (1+4+8+16)*5);
    assert.deepEqual([...seen],mode === 'order' ? ['a'] : ['a','b']);
    assert.deepEqual(closed, opened);
  });
}

for (const fault of ['open','request','isolation','cleanup']) {
  test('benchmark rejects '+fault+' and closes all opened sessions', async () => {
    const users = [{order:'a'},{order:'b'}];
    const closed = [];
    let calls = 0;
    await assert.rejects(sample({mode:'read',users,batch:'sample',namespace:'lab',rounds:4},{
      open(user) {
        if (fault === 'open' && user === users[1]) throw Error('open');
        return user;
      },
      call(user) {
        if (fault === 'request' && ++calls === 8) throw Error('request');
        return [{id:fault === 'isolation' ? 'other' : user.order}];
      },
      close(user) {
        closed.push(user);
        if (fault === 'cleanup' && user === users[0]) throw Error('close');
      }
    }), {open:/open/, request:/request/, isolation:/RLS mismatch/, cleanup:/cleanup failed/}[fault]);
    assert.deepEqual(closed, fault === 'open' ? users.slice(0,1) : users);
  });
}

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
      if (phase==='stop') { assert.equal(cooldowns,0); offline=true; }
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
  assert.equal(cooldowns,3);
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

async function refresh(mismatch) {
  const steps=[], direct=[], nested=[];
  let loggedOut=false;
  const context={
    input:{probe:{stage:'refresh',contract:{version:2,tools:[]},baseline:[]},
      policy:'fixed',pods:['a',mismatch==='same'?'a':'b']},
    desktop:{}, userA:{}, own:'mine', otherTenant:'south', noTenant:'none', foreign:'other',
    login:async()=>({access_token:'test'}), start:async()=>{}, list:async()=>[],
    preview:async()=>({releaseDigest:'fixed',tools:[]}), checkName:'order__check_order',
    requireOk:(ok,reason)=>assert.ok(ok,reason),
    step:async (phase,events=[])=>steps.push([phase,events.length]),
    replica:0,
    order:async()=>String(context.replica+=mismatch==='retry'?2:1),
    tool:async (owner,name,args)=>{
      if (name==='generic__get_orders') {
        direct.push(args.id);
        return mismatch==='direct'?{}:null;
      }
      assert.equal(name,context.checkName);
      nested.push(args.orderId);
      return {result:mismatch==='nested'?'match':'not_found_or_not_visible',traceId:args.orderId};
    },
    send:async (owner,path,body,method)=>{
      assert.equal(path,'/session');
      assert.equal(method,'DELETE');
      loggedOut=true;
      return {status:204};
    },
    rawCall:async (owner,name)=>{
      assert.equal(name,loggedOut?context.checkName:'generic__export_stock_items_csv');
      return {status:mismatch===(loggedOut?'logout':'export')?200:403};
    }
  };
  const result=await runInNewContext(source+'\nexecute()',context);
  assert.deepEqual(steps,[['arm',0],['crossed',1],['renewed',2],['logged-out',5]]);
  assert.deepEqual(direct,['south','none','other']);
  assert.deepEqual(nested,direct);
  assert.equal(result.blocked,2);
  assert.equal(result.hiddenPairs,3);
}

test('refresh probe requires two replicas, single attempts, row isolation and revocation',async()=>{
  await refresh();
  await assert.rejects(refresh('same'),/distinct-replicas/);
  await assert.rejects(refresh('retry'),/first-request/);
  for (const mode of ['direct','nested']) await assert.rejects(refresh(mode),/isolation/);
  for (const mode of ['logout','export']) await assert.rejects(refresh(mode),/denied-200/);
});

async function concurrent(mismatch) {
  const steps=[], calls=[];
  const checkName='order__check_order';
  let retired=false, loggedOut=false;
  const context={
    input:{probe:{stage:'concurrent',contract:{version:2,tools:[]},baseline:[checkName]},
      policy:'fixed',pods:['a',mismatch==='same'?'a':'b']},
    desktop:{}, userA:{}, own:'mine', checkName, replica:0,
    login:async()=>({access_token:'desktop'}), start:async()=>{}, list:async()=>[checkName],
    preview:async()=>({releaseDigest:'fixed',tools:[{name:checkName}]}),
    requireOk:(ok,reason)=>assert.ok(ok,reason),
    step:async phase=>steps.push(phase), randomUUID:()=>String(context.replica),
    delay:async()=>{}, success:async r=>r, consent:async()=>{retired=false;},
    api:async(_,path,body)=>{
      context.replica++;
      if (path==='authorization') { retired=true; return {status:204}; }
      assert.deepEqual(body.tools.map(t=>t.name),[checkName]);
      return {id:body.name,token:body.name};
    },
    open:async pat=>{ pat.session=mismatch==='shared'?'same':pat.id; return [checkName]; },
    order:async user=>{
      calls.push(user.token);
      context.replica+=mismatch==='retry'?2:1;
      return String(context.replica);
    },
    denied:async()=>{},
    rawCall:async user=>{
      context.replica++;
      if (user.id && retired) return {status:mismatch==='retired'?200:401};
      return {status:mismatch==='pending' && !loggedOut?200:403};
    },
    send:async()=>{context.replica++; loggedOut=true; return {status:204};}
  };
  const result=await runInNewContext(source+'\nexecute()',context);
  assert.deepEqual(calls,['desktop','desktop','alpha','alpha','alpha','beta']);
  assert.equal(result.events.length,6);
  assert.deepEqual(steps,[...['oauth','keycloak','supabase','revoke','logout']
    .flatMap(label=>[label+'-arm',label+'-done']),'clean']);
}

test('concurrent probe requires distinct peers, single attempts and rejection during and after revocation',async()=>{
  await concurrent();
  for (const [mode,reason] of [['same',/distinct-replicas/],['shared',/independent-tokens/],
    ['retry',/two-requests/],['pending',/pending-200/],['retired',/revoked-pat/]]) {
    await assert.rejects(concurrent(mode),reason);
  }
});
