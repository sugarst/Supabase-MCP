// Distinct from the R path. Rotate the lab's enforce policy after the rollback.
async function execute() {
    const owner = {token:(await login(desktop,'employee-a','order.check')).access_token};
    await start(owner,userA);
    await consent(owner);
    const preview = async () => success(await api(owner,'capabilities',undefined,'GET'),200,'preview');
    const issue = p => api(owner,'tokens',{name:'review',tools:p.tools.filter(t=>t.name===checkName),
        releaseDigest:p.releaseDigest,ttlDays:7},'POST',randomUUID());
    const first = await preview();
    const pat = await success(await issue(first),201,'before');
    requireOk((await open(pat)).join()===checkName,'initial');
    const check = async u => {
        const r = await tool(u,checkName,{orderId:own,expectedAmount:'10.00'});
        requireOk(r.result==='match','order');
        traces.push(r.traceId);
    };
    await check(pat);
    const next = await step('policy',traces);
    input.pods = next.pods;
    const after = await preview();
    requireOk(after.releaseDigest===next.active && first.releaseDigest!==after.releaseDigest,'switch');
    const old = (await rawCall(pat,checkName,{orderId:own,expectedAmount:'10.00'})).status;
    requireOk([401,403].includes(old),'unexpected-old-'+old);
    const stale = (await issue(first)).status;
    requireOk(stale===409,'stale-'+stale);
    await success(await api(owner,'authorization',undefined,'DELETE'),204,'retire-old');
    await consent(owner);
    const replacement = await success(await issue(after),201,'after');
    requireOk((await open(replacement)).join()===checkName,'new-rights');
    await check(replacement);
    await success(await api(owner,'authorization',undefined,'DELETE'),204,'revoke');
    await step('checked',traces);
    return {old,stale,reauthorized:true};
}

function validateM2(m) {
    requireOk([401,403].includes(m.old) && m.stale===409 && m.reauthorized,'policy');
    return 'verified';
}
