import test from 'node:test';
import assert from 'node:assert/strict';
import {validateM0} from './m0-contract.mjs';

const observation = {
    keycloakTTL:75, supabaseTTL:80, keycloakRefreshAfterRevoke:400,
    suspensionStatus:403, tenantChangeStatus:403, deniedBeforeExpiry:true,
    disabledStatus:403, disabledRefresh:400, keycloakFirstStatus:403, oldAccessAfterEnable:false,
    oldMcpAfterEnable:403, suspendedMcp:403, unblockedMcp:403, afterReverify:403,
    supabaseUserAfterLogout:403,
    supabaseRefreshAfterLogout:400, supabaseFirstStatus:403,
    keycloakDeniedMs:21, supabaseDeniedMs:13, suspensionProbeMs:5, disabledProbeMs:12
};

test('M0 accepts a complete, sanitized profile and bounded provider delay', () => {
    assert.equal(validateM0(observation), 'no-reactivation-observed');
    validateM0({...observation, supabaseDeniedMs:3012});
    assert.throws(() => validateM0({...observation, supabaseFirstStatus:200}));
});

test('M0 cannot report expiry alone as revocation', () => {
    assert.throws(() => validateM0({...observation, deniedBeforeExpiry:false}));
    for (const key of ['keycloakTTL','supabaseTTL']) assert.throws(() => validateM0({...observation,[key]:3600}));
});

test('M0 rejects missing results and extra data, including credential fields', () => {
    for (const name of Object.keys(observation)) {
        const partial = {...observation};
        delete partial[name];
        assert.throws(() => validateM0(partial));
    }
    assert.throws(() => validateM0({...observation, access_token:'forbidden'}), /unexpected-fields/);
});

test('M0 distinguishes authorization failures from downtime and stale access', () => {
    for (const key of ['suspensionStatus','tenantChangeStatus','keycloakRefreshAfterRevoke','disabledStatus',
        'disabledRefresh','keycloakFirstStatus','supabaseRefreshAfterLogout','supabaseUserAfterLogout']) {
        for (const code of [200,404,429,503]) assert.throws(() => validateM0({...observation,[key]:code}));
    }
    assert.throws(() => validateM0({...observation,supabaseFirstStatus:503}));
});

test('M0 rejects missing, negative and invalid durations', () => {
    for (const key of Object.keys(observation).filter(k => k.endsWith('Ms'))) {
        for (const value of [-1, 5001, NaN, Infinity, '1', null]) {
            assert.throws(() => validateM0({...observation,[key]:value}));
        }
    }
});

test('M0 records upstream recovery separately from mandatory platform containment', () => {
    const restored = {...observation, oldAccessAfterEnable:true, oldMcpAfterEnable:403};
    assert.equal(validateM0(restored), 'provider-restored-platform-denied');
    for (const oldAccessAfterEnable of [true,false]) {
        assert.throws(() => validateM0({...restored,oldAccessAfterEnable,oldMcpAfterEnable:200}));
    }
    for (const key of ['suspendedMcp','unblockedMcp','afterReverify']) {
        assert.throws(() => validateM0({...restored,[key]:200}));
    }
});
