// Same OAuth session and same PAT across both changes. No credentials leave this client.
import {isDeepStrictEqual} from 'node:util';
const ordered = tools => tools.slice().sort((a,b)=>a.name.localeCompare(b.name));
async function execute() {
    const owner = {token:(await login(desktop,'employee-a','order.check')).access_token};
    await start(owner,userA);
    requireOk(await consent(owner) === 403,'grant-replay');
    const {tools,releaseDigest} = await success(await api(owner,'capabilities',undefined,'GET'),200,'capabilities');
    const selected = tools.filter(t => t.name === checkName);
    requireOk(selected.length===1,'selection');
    const one = await success(await api(owner,'tokens',{name:'business',tools:selected,releaseDigest,ttlDays:7},
        'POST',randomUUID()),201,'mint');
    requireOk((await open(one)).join()===checkName,'initial-rights');
    const catalog = ordered((await rpc(owner,'tools/list')).tools);
    requireOk(catalog.length===8,'oauth-tools');
    let probes = 0, during = 0;
    for (const stage of ['promote','rollback','verified']) {
        requireOk(isDeepStrictEqual(ordered((await rpc(owner,'tools/list')).tools),catalog),'catalog-drift');
        requireOk((await rpc(one,'tools/list')).tools.map(t=>t.name).join()===checkName,'rights');
        requireOk((await tool(owner,'generic__count_orders',{})).count===1,'control');
        for (const caller of [one,owner]) {
            const result = await tool(caller,checkName,{orderId:own,expectedAmount:'10.00'});
            requireOk(result.result==='match','order');
            traces.push(result.traceId);
        }
        requireOk((await rawCall(one,'generic__get_orders',{id:own})).status===403,'direct');
        requireOk((await rawCall(one,'generic__export_orders_csv',{})).status===403,'export');
        const latest = await success(await api(owner,'capabilities',undefined,'GET'),200,'capabilities');
        requireOk(latest.releaseDigest===releaseDigest && isDeepStrictEqual(ordered(latest.tools),ordered(tools)),'preview');
        if (stage==='verified') await step(stage,traces);
        else {
            const transition = step(stage,traces);
            await delay(4500);
            try {
                requireOk((await tool(owner,'generic__count_orders',{})).count===1,'live-control');
                const live = await tool(one,checkName,{orderId:own,expectedAmount:'10.00'});
                requireOk(live.result==='match','live-order');
                traces.push(live.traceId);
                during++;
            } finally { await transition; }
        }
        probes++;
    }
    await success(await api(owner,'authorization',undefined,'DELETE'),204,'revoke');
    requireOk((await rawCall(one)).status===401,'post-revoke');
    return {probes, during, businessCalls:traces.length, revoked:401};
}

function validateM2(metrics) {
    requireOk(metrics.probes===3 && metrics.during===2 && metrics.businessCalls===8 && metrics.revoked===401,'incomplete');
    return 'verified';
}
