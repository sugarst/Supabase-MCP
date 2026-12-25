// Loaded after the shared synthetic client helpers by m1.py. Never emit a token or response.
async function execute() {
    const result = {};
    const fresh = async () => {
        // The original authentication instant is second-resolution. Equal seconds fail closed.
        await delay(1500);
        return {token:(await login(desktop, 'employee-a', 'order.check')).access_token};
    };
    const first = await login(desktop, 'employee-a', 'order.check');
    const u = {token:first.access_token};
    await start(u, userA);
    await reads(u, own, [foreign, otherTenant, noTenant], true);
    const tables = await tool(u, 'generic__list_tables', {});
    const views = await tool(u, 'generic__list_views', {});
    const schema = await tool(u, 'generic__describe_table', {tableName:'orders'});
    requireOk(tables.length === 1 && (tables[0].Name ?? tables[0].name) === 'orders' &&
        Array.isArray(views) && views.length === 0, 'metadata');
    requireOk((schema.Name ?? schema.name) === 'orders' && schema.Columns.length === 6 &&
        !('AllowWrite' in schema) && schema.Permissions.CanRead === true &&
        ['CanInsert','CanUpdate','CanDelete'].every(key => schema.Permissions[key] === false), 'read-only');
    const b = {token:(await login(desktop, 'employee-b', '')).access_token};
    await start(b, userB);
    await reads(b, foreign, [own, otherTenant, noTenant], false);
    const other = await login(agent, 'employee-b', 'offline_access');
    result.internalRejected = (await send({token:other.access_token}, '/link', userB)).status;
    result.patOff = (await send({token:'mcp_pat_v1_invalid'}, '/link', userB)).status;
    const refresh = await renew(desktop, first);
    requireOk(claim(refresh.access_token).mcp_auth_time === claim(u.token).mcp_auth_time, 'auth-time-changed');
    u.token = refresh.access_token;
    requireOk((await tool(u, 'generic__count_orders', {})).count === 1, 'ordinary-refresh');

    await step('disable');
    result.disabled = (await rawCall(u)).status;
    await step('enable');
    requireOk((await inspect(u.token)).active, 'control-token-not-restored');
    result.restored = (await rawCall(u)).status;
    const renewed = await oauth(desktop, {grant_type:'refresh_token', refresh_token:refresh.refresh_token});
    if (renewed.ok) {
        const token = (await renewed.json()).access_token;
        requireOk(claim(token).mcp_auth_time === claim(u.token).mcp_auth_time, 'reset-login-time');
        requireOk((await send({token}, '/link', {...userA,reverify:true})).status === 403, 'renewed-login');
        result.oldRefresh = 403;
    } else {
        requireOk(renewed.status === 400 && (await renewed.json()).error === 'invalid_grant', 'refresh-error');
        result.oldRefresh = 400;
    }
    result.oldLink = (await send(u, '/link', {...userA,reverify:true})).status;
    requireOk((await tool(b, 'generic__count_orders', {})).count === 1, 'unrelated-subject');

    const next = await fresh();
    result.needsReverify = (await send(next, '/link', userA)).status;
    await start(next, {...userA,reverify:true});
    // The initial pass exercises all eight tools. Recheck the business boundary
    // after recovery without repeating the complete catalog in one quota window.
    requireOk((await tool(next, 'generic__count_orders', {})).count === 1, 'reverified-count');
    for (const key of [own, foreign, otherTenant, noTenant]) {
        const check = await tool(next, checkName, {orderId:key, expectedAmount:'10.00', expectedStatus:'paid'});
        requireOk(check.result === (key === own ? 'match' : 'not_found_or_not_visible'), 'reverified-order');
        traces.push(check.traceId);
    }
    result.afterReverify = (await rawCall(u)).status;
    await step('rapid');
    requireOk((await inspect(next.token)).active, 'rapid-control');
    result.rapid = (await rawCall(next)).status;
    result.rapidOldLink = (await send(next, '/link', {...userA,reverify:true})).status;

    const last = await fresh();
    await start(last, {...userA,reverify:true});
    requireOk((await tool(last, 'generic__count_orders', {})).count === 1, 'fresh-after-rapid');
    await step('block');
    result.blocked = (await rawCall(last)).status;
    await step('release');
    result.released = (await rawCall(last)).status;
    result.oldAfterRelease = (await send(last, '/link', {...userA,reverify:true})).status;
    const recovered = await fresh();
    await start(recovered, {...userA,reverify:true});
    result.recovered = (await tool(recovered, 'generic__count_orders', {})).count;
    await step('tenant');
    result.tenant = (await rawCall(b)).status;
    await step('audit', traces);
    requireOk(now() < claim(u.token).exp, 'natural-expiry');
    return result;
}
