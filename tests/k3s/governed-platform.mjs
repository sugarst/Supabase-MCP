async function execute() {
    const {owner,pat,p}=await authorize();
    const before=[await order(pat),await stock(pat)];
    const next=await step('platform',before);
    input.pods=next.pods;
    const after=await preview(owner);
    requireOk(after.releaseDigest===next.active && after.releaseDigest!==p.releaseDigest,'new-policy');
    const old=(await rawCall(pat,inventory,body)).status;
    requireOk([401,403].includes(old),'old-'+old);
    const stale=(await issue(owner,p)).status;
    requireOk(stale===409,'stale-'+stale);
    await success(await api(owner,'authorization',undefined,'DELETE'),204,'retire-old');
    await consent(owner,12);
    const fresh=await success(await issue(owner,after),201,'new');
    requireOk((await open(fresh)).join()===selection.join(),'selection');
    requireOk((await tool(owner,'generic__count_orders',{})).count===1,'control');
    const verified=[await order(fresh),await stock(fresh)];
    await denied(fresh);
    await closeGrant(owner,fresh);
    await step('verified',verified);
    return {old,stale,reauthorized:true,revoked:401};
}
function validateM2(m) {
    requireOk(m.stale===409 && m.reauthorized && m.revoked===401,'platform');
    return 'verified';
}
