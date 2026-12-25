async function execute() {
    const {owner,pat,p}=await authorize();
    const ownerTools=await list(owner);
    const orders=[], stocks=[], samples=[];
    const sample=async (who,phase) => {
        const start=Date.now();
        requireOk((await tool(owner,'generic__count_orders',{})).count===1,'control');
        stocks.push(await stock(who));
        orders.push(await order(who));
        samples.push({phase,elapsed:Date.now()-start,start});
    };
    for (const stage of ['promote','rollback','verified']) {
        requireOk((await list(owner)).join()===ownerTools.join(),'oauth-drift');
        requireOk((await list(pat)).join()===selection.join(),'pat-drift');
        const latest=await preview(owner);
        requireOk(latest.releaseDigest===p.releaseDigest && latest.tools.length===12,'policy');
        await sample(pat,stage);
        await sample(owner,stage);
        await denied(pat);
        if (stage==='verified') await step(stage,[...orders,...stocks]);
        else {
            const done=step(stage,[...orders,...stocks]);
            try {
                await delay(5500);
                await sample(pat,'during-'+stage);
            } finally { await done; }
            // Keep the 60/minute shared capability budget and cross real upstream expiration.
            await delay(62000);
        }
    }
    await closeGrant(owner,pat);
    return {samples,orders:orders.length,stock:stocks.length,revoked:401};
}
function validateM2(m) {
    requireOk(m.orders===8 && m.stock===8 && m.revoked===401,'rollout');
    return 'verified';
}
