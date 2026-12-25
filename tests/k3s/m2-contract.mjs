export function validateM2(metrics) {
    const expected = {catalog:8,rows:36, crossPat:404, crossOAuth:404, direct:403, wrongScope:403, replay:403,
        tokenLimit:409, renewals:2, rotated:401, revoked:401, revokedAll:401, disabled:403, recovered:1};
    for (const [name,value] of Object.entries(expected))
        if (metrics[name] !== value) throw Error('m2-' + name.toLowerCase() + '-' + Number(metrics[name]));
    if (Object.keys(metrics).length !== Object.keys(expected).length) throw Error('extra-fields');
    return 'verified';
}
