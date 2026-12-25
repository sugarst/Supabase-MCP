// Fail closed on drift in the in-cluster evidence, including timing-only false positives.
export function validateM0(m) {
    const expected = {
        keycloakTTL:75, supabaseTTL:80, keycloakRefreshAfterRevoke:400,
        suspensionStatus:403, tenantChangeStatus:403, deniedBeforeExpiry:true,
        disabledStatus:403, disabledRefresh:400, keycloakFirstStatus:403,
        suspendedMcp:403, unblockedMcp:403, afterReverify:403
    };
    for (const [name, value] of Object.entries(expected)) {
        if (m[name] !== value) throw Error('unexpected-' + name);
    }
    const statuses = {supabaseUserAfterLogout:[403], supabaseRefreshAfterLogout:[400,401,403],
        supabaseFirstStatus:[403], oldAccessAfterEnable:[true,false], oldMcpAfterEnable:[200,403]};
    for (const [name, allowed] of Object.entries(statuses)) {
        if (!allowed.includes(m[name])) throw Error('unexpected-' + name);
    }
    if (!m.oldAccessAfterEnable && m.oldMcpAfterEnable === 200) throw Error('inconsistent-recovery');
    const times = ['keycloakDeniedMs','supabaseDeniedMs','suspensionProbeMs','disabledProbeMs'];
    for (const name of times) {
        if (!Number.isSafeInteger(m[name]) || m[name] < 0 || m[name] > 5000) throw Error('invalid-latency');
    }
    if (Object.keys(m).length !== Object.keys(expected).length + Object.keys(statuses).length + times.length) {
        throw Error('unexpected-fields');
    }
    return m.oldAccessAfterEnable ? 'platform-revocation-required' : 'no-reactivation-observed';
}
