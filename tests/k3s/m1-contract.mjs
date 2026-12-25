export function validateM1(m) {
    const expected = {
        internalRejected:403, patOff:401, disabled:403, restored:403, oldLink:403, needsReverify:409,
        afterReverify:403, rapid:403, rapidOldLink:403, blocked:403, released:403,
        oldAfterRelease:403, recovered:1, tenant:403
    };
    for (const [key,value] of Object.entries(expected)) {
        if (m[key] !== value) throw Error('m1-' + key.toLowerCase() + '-' + Number(m[key]));
    }
    if (![400,403].includes(m.oldRefresh)) throw Error('m1-refresh');
    if (Object.keys(m).length !== Object.keys(expected).length + 1) throw Error('extra-fields');
    return 'enforced';
}
