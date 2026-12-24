// Summarize a continuous slice of the read-only probe. Never promote a slice to a full soak.
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {pathToFileURL} from 'node:url';

export function summarize30m(log) {
    const lines=log.trim().split(/\r?\n/).filter(l=>/^(WINDOW|PASS|FAIL) /.test(l));
    const records=lines.slice(0,7).map(line=>{
        assert(!line.startsWith('FAIL '),'probe failed within requested interval');
        return JSON.parse(line.slice(line.indexOf(' ')+1));
    });
    assert.equal(records.length,7,'need a baseline and six windows');
    const [base,...windows]=records;
    assert(base.calls===1 && base.seconds>=0 && base.seconds<=5 && base.renewed===0);
    const report={seconds:0,calls:0,renewals:0,read:0,order:0,maxReadP95:0,maxOrderP95:0};
    for (const [i,w] of windows.entries()) {
        const prev=records[i];
        const elapsed=w.seconds-prev.seconds;
        const count=w.calls-prev.calls;
        assert([w.calls,w.seconds,w.renewed].every(Number.isSafeInteger));
        assert(elapsed>=285 && elapsed<=310 && count>=elapsed*.95 && count<=elapsed+1);
        assert(w.renewed>=prev.renewed && w.cycle===0);
        // Call indexes 2, 6, 10, ... are checks, the rest are reads.
        assert.equal(w.order.n,Math.floor((w.calls+1)/4)-Math.floor((prev.calls+1)/4));
        assert.equal(w.read.n,count-w.order.n);
        for (const [route,limit] of [['read',500],['order',2000]]) {
            const {n,p95}=w[route];
            assert(Number.isSafeInteger(p95) && p95>0 && p95<=limit);
            report[route]+=n;
        }
        report.maxReadP95=Math.max(report.maxReadP95,w.read.p95);
        report.maxOrderP95=Math.max(report.maxOrderP95,w.order.p95);
        report.calls+=count;
        report.seconds+=elapsed;
        report.renewals=w.renewed;
    }
    assert(report.seconds>=1800 && report.renewals>=2);
    return report;
}

if(process.argv[1] && import.meta.url===pathToFileURL(process.argv[1]).href)
    console.log(JSON.stringify(summarize30m(readFileSync(0,'utf8'))));
