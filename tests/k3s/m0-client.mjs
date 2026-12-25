// Executed only in the synthetic client. No callbacks followed, no token or response logging.
import {createHash, randomBytes} from 'node:crypto';

const issuer = 'https://api/realms/mcp';
const oidc = issuer + '/protocol/openid-connect/';
const auth = 'https://api/auth/v1/';
const agent = 'mcp-pat-agent';
const desktop = 'desktop';
const claim = jwt => JSON.parse(Buffer.from(jwt.split('.')[1], 'base64url'));
const now = () => Math.floor(Date.now() / 1000);
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
const requireOk = (ok, stage) => { if (!ok) throw Error(stage); };

async function request(url, options = {}) {
    return fetch(url, {...options, redirect:'manual', signal:AbortSignal.timeout(15000)});
}

async function oauth(client, fields, path='token') {
    return request(oidc + path, {method:'POST', body:new URLSearchParams({
        client_id:client, ...(client === agent ? {client_secret:input.agent} :
            client === 'exchange' ? {client_secret:input.exchange} : {}), ...fields
    })});
}

async function response(r, stage) {
    requireOk(r.status === 200, stage + '-' + r.status);
    return r.json();
}

async function login(client, username, scope) {
    const redirect = client === agent ? 'https://console.test/agent/callback' : 'https://desktop.test/callback';
    const verifier = randomBytes(48).toString('base64url');
    const state = randomBytes(24).toString('hex');
    const query = new URLSearchParams({client_id:client, response_type:'code', redirect_uri:redirect, state,
        code_challenge:createHash('sha256').update(verifier).digest('base64url'), code_challenge_method:'S256',
        scope:'openid ' + scope});
    const page = await request(oidc + 'auth?' + query);
    const form = (await page.text()).match(/<form[^>]*action="([^"]+)"/i);
    requireOk(page.status === 200 && form, 'pkce-form-' + page.status);
    const target = new URL(form[1].replaceAll('&amp;', '&'));
    requireOk(target.origin === 'https://api' && target.pathname.startsWith('/realms/mcp/login-actions/'), 'origin');
    const cookie = page.headers.getSetCookie().map(v => v.split(';')[0]).join('; ');
    const r = await request(target, {method:'POST', headers:{cookie},
        body:new URLSearchParams({username, password:input.password})});
    requireOk(r.status === 302, 'pkce-login-' + r.status);
    const url = new URL(r.headers.get('location'));
    requireOk(url.origin + url.pathname === redirect && url.searchParams.get('state') === state &&
        url.searchParams.get('iss') === issuer && url.searchParams.get('code'), 'callback');
    return response(await oauth(client, {grant_type:'authorization_code', code:url.searchParams.get('code'),
        code_verifier:verifier, redirect_uri:redirect}), 'pkce-code');
}

async function inspect(token) {
    return response(await oauth('exchange', {token}, 'token/introspect'), 'introspection');
}

async function verifyIdentity(pair, sub, order) {
    const c = await inspect(pair.access_token);
    const scopes = c.scope?.split(' ') ?? [];
    requireOk(c.active && c.iss === issuer && c.sub === sub && c.sid && c.exp > now() &&
        (c.azp ?? c.client_id) === agent && c.aud.includes('exchange') &&
        c.aud.includes('https://gateway.test/mcp') && !c.aud.includes('order-mcp') &&
        scopes.includes('generic.read') && scopes.includes('offline_access') &&
        scopes.includes('order.check') === order && !scopes.includes('generic.write'), 'agent-claims');
    requireOk(claim(pair.refresh_token).typ === 'Offline', 'offline-refresh-type');
    if (order) {
        const result = await response(await oauth('exchange', {
            grant_type:'urn:ietf:params:oauth:grant-type:token-exchange', subject_token:pair.access_token,
            subject_token_type:'urn:ietf:params:oauth:token-type:access_token', audience:'order-mcp',
            scope:'order.check'}), 'order-exchange');
        const t = claim(result.access_token);
        requireOk(t.iss === issuer && t.sub === sub && t.azp === 'exchange' && t.jti &&
            [t.aud].flat().length === 1 && [t.aud].flat()[0] === 'order-mcp' &&
            t.scope.split(' ').includes('order.check') && t.exp > now() &&
            t.exp <= Math.min(c.exp, now() + 60), 'exchange-claims');
    }
    return c;
}

async function sb(path, fields, token) {
    return request(auth + path, {method: fields ? 'POST' : 'GET',
        headers:{...json, ...(token ? {authorization:'Bearer ' + token} : {})},
        body:fields ? JSON.stringify(fields) : undefined});
}

const userA = {email:'alice@example.com', password:input.password};
const userB = {email:'bob@example.com', password:input.password};
const [own, otherTenant, noTenant, foreign] = input.orders;
const checkName = 'order__check_order';
const initArgs = {protocolVersion:'2025-11-25', capabilities:{}, clientInfo:{name:'m0', version:'1'}};
const headers = u => ({'mcp-session-id':u.session, 'mcp-protocol-version':'2025-11-25'});
const rawCall = (u, name='generic__list_orders', args={}) =>
    send(u, '/mcp', {jsonrpc:'2.0',id:++id,method:'tools/call',params:{name,arguments:args}}, 'POST', headers(u));
const traces = [];

async function start(u, account) {
    const link = await send(u, '/link', account);
    requireOk(link.status === 204, 'link-' + link.status);
    await rpc(u, 'initialize', initArgs);
    const initialized = await send(u, '/mcp', {jsonrpc:'2.0', method:'notifications/initialized'}, 'POST', headers(u));
    requireOk(initialized.ok, 'initialize-' + initialized.status);
}

async function reads(u, mine, blocked, order) {
    const names = (await rpc(u, 'tools/list')).tools.map(t => t.name).sort();
    const expected = ['list_tables','list_views','describe_table','get_orders','list_orders','count_orders',
        'export_orders_csv'].map(n => 'generic__' + n);
    if (order) expected.push(checkName);
    requireOk(names.join() === expected.sort().join(), 'catalog');
    const rows = await tool(u, 'generic__list_orders', {});
    requireOk(rows.length === 1 && rows[0].id === mine && rows[0].tenant_id === 'north', 'list-isolation');
    requireOk((await tool(u, 'generic__count_orders', {})).count === 1, 'count-isolation');
    requireOk((await tool(u, 'generic__get_orders', {id:mine})).id === mine, 'get-visible');
    for (const key of blocked) {
        requireOk(await tool(u, 'generic__get_orders', {id:key}) === null, 'get-invisible');
    }
    const csv = await rpc(u,'tools/call',{name:'generic__export_orders_csv',arguments:{limit:10}});
    const lines = csv.content[0].text.trim().split(/\r?\n/);
    requireOk(!csv.isError && lines.length === 2 && lines[1].includes(mine) &&
        !blocked.some(key => lines[1].includes(key)), 'csv-isolation');
    if (order) {
        for (const key of [mine, ...blocked]) {
            const result = await tool(u, checkName, {orderId:key,expectedAmount:'10.00',expectedStatus:'paid'});
            requireOk(result.result === (key === mine ? 'match' : 'not_found_or_not_visible'), 'order-isolation');
            traces.push(result.traceId);
        }
    } else {
        const denied = await rawCall(u, checkName, {orderId:mine,expectedStatus:'paid'});
        requireOk(denied.status === 403, 'missing-scope');
    }
}

async function renew(client, pair) {
    const next = await response(await oauth(client, {grant_type:'refresh_token',
        refresh_token:pair.refresh_token}), 'keycloak-refresh');
    requireOk(next.refresh_token && next.refresh_token !== pair.refresh_token &&
        next.access_token !== pair.access_token, 'kc-rotation');
    return next;
}

async function signInSb(account) {
    return response(await sb('token?grant_type=password', account), 'sb-login');
}

async function sbRefresh(pair) {
    const next = await response(await sb('token?grant_type=refresh_token',
        {refresh_token:pair.refresh_token}), 'sb-refresh');
    requireOk(next.user.id === pair.user.id && next.refresh_token !== pair.refresh_token &&
        claim(next.access_token).session_id === claim(pair.access_token).session_id, 'sb-rotation');
    return next;
}

async function execute() {
    const metrics = {};
    const d = await login(desktop, 'employee-a', 'order.check');
    const dSub = claim(d.access_token).sub;
    const data = await signInSb(userA);
    const a = await login(agent, 'employee-a', 'offline_access order.check');
    const first = await verifyIdentity(a, dSub, true);
    requireOk(first.sid !== claim(d.access_token).sid, 'distinct-kc-sessions');
    const u = {token:a.access_token};
    await start(u, userA);
    await reads(u, own, [foreign, otherTenant, noTenant], true);
    await step('linked');
    metrics.keycloakTTL = a.expires_in;
    metrics.supabaseTTL = data.expires_in;
    const before = await sb('user', null, data.access_token);
    requireOk(before.ok && (await before.json()).id === data.user.id, 'desktop-evicted');
    requireOk((await inspect(d.access_token)).active, 'desktop-kc-evicted');
    // Real clocks, no JWT editing. Wait for both providers, including the later /link login.
    const deadline = Math.max(first.exp, data.expires_at, now() + data.expires_in) + 2;
    requireOk(deadline - now() <= 100, 'unexpected-lifetime');
    await delay((deadline - now()) * 1000);
    requireOk((await rawCall(u)).status === 403 && !(await inspect(a.access_token)).active, 'expired-kc');
    const expired = await sb('user', null, data.access_token);
    requireOk([401,403].includes(expired.status), 'expired-sb-' + expired.status);
    const desktopData = await sbRefresh(data);
    const desktopPair = await renew(desktop, d);
    requireOk((await inspect(desktopPair.access_token)).sub === dSub, 'desktop-identity');
    // End only the independent interactive login before using the offline credential.
    const out = await oauth(desktop, {refresh_token:desktopPair.refresh_token}, 'logout');
    requireOk(out.ok && !(await inspect(desktopPair.access_token)).active, 'desktop-logout');
    const next = await renew(agent, a);
    const renewed = await verifyIdentity(next, dSub, true);
    requireOk(renewed.sid === first.sid && renewed.exp > first.exp, 'offline-session-changed');
    u.token = next.access_token;
    await reads(u, own, [foreign, otherTenant, noTenant], true);
    await step('rotated');
    const logout = await sb('logout?scope=local', {}, desktopData.access_token);
    requireOk(logout.ok, 'sb-logout');
    const sbAfter = await sb('user', null, desktopData.access_token);
    metrics.supabaseUserAfterLogout = sbAfter.status;
    requireOk(sbAfter.status === 403 && now() < desktopData.expires_at, 'sb-user-after-logout');
    const sbRetired = await sb('token?grant_type=refresh_token', {refresh_token:desktopData.refresh_token});
    requireOk([400,401,403].includes(sbRetired.status), 'sb-refresh-after-logout');
    metrics.supabaseRefreshAfterLogout = sbRetired.status;
    requireOk((await tool(u, 'generic__count_orders', {})).count === 1, 'agent-evicted');

    await step('suspend');
    const t0 = performance.now();
    metrics.suspensionStatus = (await rawCall(u)).status;
    metrics.suspensionProbeMs = Math.ceil(performance.now() - t0);
    requireOk(metrics.suspensionStatus === 403 && (await inspect(u.token)).active, 'suspension');
    await step('resume');
    requireOk((await tool(u, 'generic__list_orders', {}))[0].id === own, 'resume');
    const result = await oauth(agent, {token:next.refresh_token,token_type_hint:'refresh_token'}, 'revoke');
    requireOk(result.ok, 'offline-revoke');
    const revoked = performance.now();
    metrics.keycloakFirstStatus = (await rawCall(u)).status;
    const retired = await oauth(agent, {grant_type:'refresh_token',refresh_token:next.refresh_token});
    requireOk(retired.status === 400 && (await retired.json()).error === 'invalid_grant', 'kc-revoked-refresh');
    metrics.keycloakRefreshAfterRevoke = retired.status;
    requireOk(metrics.keycloakFirstStatus === 403, 'revocation-' + metrics.keycloakFirstStatus);
    metrics.keycloakDeniedMs = Math.ceil(performance.now() - revoked);
    metrics.deniedBeforeExpiry = now() < renewed.exp;
    requireOk(!(await inspect(u.token)).active, 'kc-active-after-revoke');
    await step('revoked');

    await disableUser(metrics);
    await revokeDataSession(metrics);
    const second = await login(agent, 'employee-b', 'offline_access');
    const b = {token:second.access_token};
    requireOk(claim(b.token).sub !== dSub, 'different-subject');
    await verifyIdentity(second, claim(b.token).sub, false);
    await start(b, userB);
    await reads(b, foreign, [own, otherTenant, noTenant], false);
    await step('tenant');
    metrics.tenantChangeStatus = (await rawCall(b)).status;
    requireOk(metrics.tenantChangeStatus === 403 && (await inspect(b.token)).active, 'stale-actor');
    await step('audit', traces);
    return metrics;
}

async function revokeDataSession(metrics) {
    // Revoke only other sessions for this synthetic account. Confirm the requester survives.
    const pair = await login(agent, 'employee-b', 'offline_access');
    const u = {token:pair.access_token};
    await start(u, userB);
    await reads(u, foreign, [own, otherTenant, noTenant], false);
    const ownSession = await signInSb(userB);
    const out = await sb('logout?scope=others', {}, ownSession.access_token);
    requireOk(out.ok, 'sb-logout-others');
    const at = performance.now();
    metrics.supabaseFirstStatus = (await rawCall(u)).status;
    requireOk(metrics.supabaseFirstStatus === 403, 'sb-delegation-revoke');
    metrics.supabaseDeniedMs = Math.ceil(performance.now() - at);
    requireOk((await inspect(u.token)).active && now() < ownSession.expires_at, 'early-kc-expiry');
    await sbRefresh(ownSession);
    await step('data-revoked');
}

async function disableUser(metrics) {
    // A new user grant proves the previous revocation was scoped to the retired grant.
    const fresh = await login(agent, 'employee-a', 'offline_access order.check');
    const u = {token:fresh.access_token};
    await start(u, userA);
    requireOk((await tool(u, 'generic__count_orders', {})).count === 1, 'before-disable');
    await step('disable');
    const startTime = performance.now();
    const status = (await rawCall(u)).status;
    const r = await oauth(agent, {grant_type:'refresh_token',refresh_token:fresh.refresh_token});
    metrics.disabledRefresh = r.status;
    requireOk(r.status === 400 && (await r.json()).error === 'invalid_grant', 'disabled-refresh');
    metrics.disabledProbeMs = Math.ceil(performance.now() - startTime);
    requireOk(status === 403 && now() < claim(u.token).exp && !(await inspect(u.token)).active,
        'disabled-user-still-active');
    metrics.disabledStatus = status;
    await step('enable');
    metrics.oldAccessAfterEnable = (await inspect(u.token)).active;
    const before = await rawCall(u);
    metrics.oldMcpAfterEnable = before.status;
    if (before.status === 200) {
        const rows = await tool(u, 'generic__list_orders', {});
        requireOk(rows.length === 1 && rows[0].id === own, 'restored-rls');
    }
    await step('contain');
    metrics.suspendedMcp = (await rawCall(u)).status;
    await step('release');
    metrics.unblockedMcp = (await rawCall(u)).status;
    const replacement = {token:(await login(agent, 'employee-a', 'offline_access')).access_token};
    await start(replacement, {...userA, reverify:true});
    requireOk((await tool(replacement, 'generic__count_orders', {})).count === 1, 'reverify');
    metrics.afterReverify = (await rawCall(u)).status;
    requireOk(now() < claim(u.token).exp, 'expired-before-recovery-check');
}
