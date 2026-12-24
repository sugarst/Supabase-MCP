import test from 'node:test';
import assert from 'node:assert/strict';
import {verifyOrders} from './order-contract.mjs';

for(const ignored of ['amount','status']){
    test('matrix detects ignored '+ignored+' even if both checks are advertised',async()=>{
        const call=async args=>{
            const differences=[];
            if(ignored!=='amount' && Number(args.expectedAmount)!==10)differences.push('amount');
            if(ignored!=='status' && args.expectedStatus!=='paid')differences.push('status');
            return {result:differences.length?'mismatch':'match',differences,checked:['amount','status'],
                traceId:crypto.randomUUID().replaceAll('-','')};
        };
        await assert.rejects(verifyOrders(assert,call,'own','foreign'),{code:'ERR_ASSERTION'});
    });
}
