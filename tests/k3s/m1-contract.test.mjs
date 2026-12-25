import assert from 'node:assert/strict';
import test from 'node:test';
import {validateM1} from './m1-contract.mjs';

const run = {
    internalRejected:403, patOff:401, disabled:403, restored:403, oldLink:403, oldRefresh:403,
    needsReverify:409, afterReverify:403, rapid:403, rapidOldLink:403, blocked:403, released:403,
    oldAfterRelease:403, recovered:1, tenant:403
};

test('M1 requires denial of both a restored access token and its refresh chain', () => {
    assert.equal(validateM1(run), 'enforced');
    assert.equal(validateM1({...run, oldRefresh:400}), 'enforced');
    for (const name of Object.keys(run)) {
        for (const value of [200, 503, 0, null]) assert.throws(() => validateM1({...run, [name]:value}));
    }
});

test('M1 rejects incomplete evidence and unexpected fields', () => {
    for (const name of Object.keys(run)) {
        const partial = {...run};
        delete partial[name];
        assert.throws(() => validateM1(partial));
    }
    assert.throws(() => validateM1({...run, access_token:'redacted'}));
});
