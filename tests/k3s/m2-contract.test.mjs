import test from 'node:test';
import assert from 'node:assert/strict';
import {validateM2} from './m2-contract.mjs';

const evidence = {catalog:8,rows:36,crossPat:404,crossOAuth:404,direct:403,wrongScope:403,replay:403,
    tokenLimit:409,renewals:2,rotated:401,revoked:401,revokedAll:401,disabled:403,recovered:1};

test('M2 requires the exact denial, renewal and recovery evidence',()=>{
    assert.equal(validateM2(evidence),'verified');
    for (const name of Object.keys(evidence)) {
        const partial = {...evidence};
        delete partial[name];
        assert.throws(()=>validateM2(partial));
        for (const value of [null,0,200,429,503]) assert.throws(()=>validateM2({...evidence,[name]:value}));
    }
});

test('M2 refuses unexpected fields including secrets',()=>{
    assert.throws(()=>validateM2({...evidence,token:'redacted'}));
});
