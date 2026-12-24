import test from 'node:test';
import assert from 'node:assert/strict';
import {assess} from './gate.mjs';
import {summarize30m} from './window.mjs';

test('30 minute slice excludes warmup and rejects gaps, latency failures and truncated logs',()=>{
    const rows=Array.from({length:7},(_,i)=>({
        calls:1+300*i,seconds:300*i,renewed:2*Math.floor(i*5/7),cycle:0,
        read:{n:i?225:1,p95:i?130+i:400},order:{n:i?75:0,p95:i?150+i:0}
    }));
    const lines=records=>records.map(row=>'WINDOW '+JSON.stringify(row)).join('\n');
    assert.deepEqual(summarize30m(lines(rows)),{
        calls:1800,seconds:1800,renewals:8,read:1350,order:450,maxReadP95:136,maxOrderP95:156
    });
    for(const mutate of [r=>r.pop(),r=>r[2].seconds+=60,r=>r[4].order.n--,r=>r[5].read.p95=501,
        r=>r[3].order.p95=2001,r=>r[6].seconds--,r=>r[2].calls++]) {
        const sample=structuredClone(rows);
        mutate(sample);
        assert.throws(()=>summarize30m(lines(sample)));
    }
});

function series(mode,ms) {
    return {mode,batch:'sample',namespace:'lab',report:[1,4,8,16].map(c=>({c,n:c*4,p50:10,p95:ms,p99:ms}))};
}
const valid=()=>({direct:series('direct',200),read:series('read',500),order:series('order',2000)});

test('all three budgets apply independently at each concurrency',()=>{
    const data=valid();
    assert.deepEqual(assess(data),[]);
    data.direct.report[0].p95--;
    data.read.report[2].p95=data.read.report[2].p99=600;
    data.order.report[3].p95=data.order.report[3].p99=2001;
    assert.deepEqual(assess(data).map(f=>f.metric),['gateway delta','read','gateway delta','order']);
});
test('partial, malformed or mismatched samples cannot pass',()=>{
    for(const mutate of [x=>x.order.report.pop(),x=>x.read.report[1].n++,x=>x.direct.report[0].p95=NaN,
        x=>x.order.report[0].n=0,x=>x.read.mode='direct',x=>x.read.batch='old',x=>x.order.namespace='other']){
        const data=valid();
        mutate(data);
        assert.throws(()=>assess(data));
    }
});
