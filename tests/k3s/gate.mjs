import { readFileSync } from 'node:fs';
import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';

// Compare paired, fully completed runs. A failed request aborts the driver before reporting.
export function assess(records) {
    const failures=[];
    assert.deepEqual(Object.keys(records).sort(),['direct','order','read']);
    assert(records.direct.batch&&Object.values(records).every(r=>r.batch===records.direct.batch&&
        r.namespace===records.direct.namespace),'benchmarks must be from the same run');
    const levels=[1,4,8,16];
    for(const [mode,data] of Object.entries(records)) {
        assert.equal(data.mode,mode);
        assert.deepEqual(data.report.map(row=>row.c),levels);
        for (const row of data.report) {
            assert(Number.isInteger(row.n)&&row.n>=4*row.c);
            assert([row.p50,row.p95,row.p99].every(v=>Number.isFinite(v)&&v>0));
            assert(row.p50<=row.p95 && row.p95<=row.p99);
        }
    }
    for(const [i,c] of levels.entries()) {
        const [direct,read,order]=['direct','read','order'].map(k=>records[k].report[i]);
        assert(direct.n===read.n && order.n===read.n);
        if(read.p95>500)failures.push({c,metric:'read',ms:read.p95});
        if(read.p95-direct.p95>300)failures.push({c,metric:'gateway delta',ms:read.p95-direct.p95});
        if(order.p95>2000)failures.push({c,metric:'order',ms:order.p95});
    }
    return failures;
}

if (process.argv[1] && import.meta.url===pathToFileURL(process.argv[1]).href) {
    const records=Object.fromEntries(['direct','read','order'].map(name=>
        [name,JSON.parse(readFileSync('artifacts/p2lab/'+name+'.json','utf8'))]));
    const failures=assess(records);
    console.log(JSON.stringify({failures}));
    if(failures.length)process.exitCode=1;
}
