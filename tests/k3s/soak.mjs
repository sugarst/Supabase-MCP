// Container entry point. Credentials are read from a dedicated Secret; metrics are numeric only.
import {setTimeout as pause} from 'node:timers/promises';
import {login} from './login.mjs';
import {send,rpc,tool} from './client.mjs';
import assert from 'node:assert/strict';

const seconds=Number(process.env.DURATION_SECONDS);
assert([90,1800,28800,86400].includes(seconds));
const users=JSON.parse(process.env.FIXTURES);
const password=process.env.FIXTURE_PASSWORD;
const now=()=>performance.now();
let started, calls=0, renewed=0, cycle=0;
const metrics={read:[],order:[]};

async function reauthorize(u) {
    const oauth=await login(u.name,password,u.pilot?'order.check':'');
    assert(oauth.access_token && oauth.refresh_token);
    u.token=oauth.access_token;
    u.refresh=oauth.refresh_token;
    u.renew=now()+(seconds===90?30000:420000);
    delete u.session;
    assert.equal((await send(u,'/link',{email:u.email,password})).status,204);
    await rpc(u,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'soak',version:'1'}});
    const tools=(await rpc(u,'tools/list')).tools;
    assert.equal(tools.length,u.pilot?8:7);
    assert.equal(tools.some(t=>t.name==='order__check_order'),u.pilot);
}

async function rotate(u) {
    const r=await fetch('https://api/realms/mcp/protocol/openid-connect/token',{method:'POST',
        redirect:'error',signal:AbortSignal.timeout(8000),body:new URLSearchParams({
            grant_type:'refresh_token',client_id:'desktop',refresh_token:u.refresh})});
    assert.equal(r.status,200);
    const result=await r.json();
    assert(result.access_token && result.refresh_token);
    u.token=result.access_token;
    u.refresh=result.refresh_token;
    u.renew=now()+420000;
    renewed++;
}

async function close(){
    for(const u of users)if(u.token){
        assert.equal((await send(u,'/link',null,'DELETE')).status,204);
        delete u.token;
    }
}

function checkWindow(final=false) {
    const result={calls,renewed,seconds:Math.floor((now()-started)/1000),cycle};
    for(const [label,times] of Object.entries(metrics)){
        times.sort((a,b)=>a-b);
        const p95=times[Math.ceil(times.length*.95)-1]??0;
        result[label]={n:times.length,p95};
        if(times.length>=10)assert(p95<=(label==='read'?500:2000),'latency');
        times.length=0;
    }
    console.log(final?'PASS':'WINDOW',JSON.stringify(result));
}

async function main(){
    let next=0, logAt=0;
    try{
        for(const u of users)await reauthorize(u);
        started=now();
        let loginAt=started;
        while(now()-started<seconds*1000){
            if(now()-loginAt>7.5*3600000){
                await close();
                for(const u of users)await reauthorize(u);
                cycle++;
                loginAt=now();
            }
            const u=users[calls%2],order=calls%4===2;
            if(now()>u.renew)await rotate(u);
            const t=now();
            if(order){
                assert.equal((await tool(u,'order__check_order',{orderId:u.order,expectedStatus:'paid'})).result,'match');
            }else{
                const rows=await tool(u,'generic__list_orders',{});
                assert(rows.length===1&&rows[0].id===u.order&&rows[0].amount===u.amount,'identity mismatch');
            }
            metrics[order?'order':'read'].push(Math.ceil(now()-t));
            calls++;
            if(now()>=logAt) {
                // Measure a full 30 minutes after the baseline sample on a standalone run.
                if(!logAt && seconds===1800) started=now();
                checkWindow();
                logAt=now()+300000;
            }
            next=t+1000;
            assert(now()-t<5000,'dependency slow');
            await pause(Math.max(0,next-now()));
        }
        assert(calls>=.95*seconds && renewed>=2,'insufficient samples');
    }finally{
        await close();
    }
    checkWindow(true);
}
main().catch(()=>{console.error('FAIL',JSON.stringify({calls,renewed,cycle}));process.exitCode=1;});
