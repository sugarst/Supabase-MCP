async function execute() {
    const name='partner__order_seen';
    const owner={token:(await login(desktop,'employee-a','order.check inventory.read partner.check')).access_token};
    await start(owner,userA);
    const p=await preview(owner);
    requireOk(p.releaseDigest===input.policy,'old-policy');
    await success(await api(owner,'authorization',undefined,'DELETE'),204,'reset-lab-consent');
    await consent(owner,13);
    const issueOne=()=>api(owner,'tokens',{name:'exit',tools:p.tools.filter(t=>t.name===name),
        releaseDigest:p.releaseDigest,ttlDays:7},'POST',randomUUID());
    const pat=await success(await issueOne(),201,'exit-mint');
    requireOk((await open(pat)).join()===name,'exit-list');
    const seen=await tool(pat,name,{orderId:own});
    requireOk(seen.result==='order_visible','exit-call');
    const next=await step('retire',[seen.traceId]);
    input.pods=next.pods;
    const old=(await rawCall(pat,name,{orderId:own})).status;
    requireOk([401,403].includes(old),'old-'+old);
    await step('old-denied',[old]);
    // A new PKCE session must establish its own link before querying capabilities.
    owner.token=(await login(desktop,'employee-a','order.check inventory.read partner.check')).access_token;
    delete owner.session;
    await start(owner,userA);
    const latest=await preview(owner);
    requireOk(latest.releaseDigest===next.active && !latest.tools.some(t=>t.name.startsWith('partner__')),'retired');
    const stale=(await issueOne()).status;
    requireOk(stale===409,'stale-'+stale);
    await success(await api(owner,'authorization',undefined,'DELETE'),204,'cleanup');
    return {old,stale};
}
function validateM2(m) {
    requireOk([401,403].includes(m.old) && m.stale===409,'withdraw');
    return 'verified';
}
