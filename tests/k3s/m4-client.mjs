// Run with the shared M0 MCP helpers and the native reference client inside the disposable client Pod.
import http from 'node:http';
import { once } from 'node:events';
const resource = base + '/mcp';

async function authorize(login) {
    const page = await request(login.url);
    const form = (await page.text()).match(/<form[^>]*action="([^"]+)"/i);
    requireOk(page.status === 200 && form, 'login-form');
    const target = new URL(form[1].replaceAll('&amp;', '&'));
    requireOk(target.origin === 'https://api' && target.pathname.startsWith('/realms/mcp/login-actions/'), 'login-origin');
    const cookie = page.headers.getSetCookie().map(v => v.split(';')[0]).join('; ');
    const server = http.createServer();
    server.listen(18763, '127.0.0.1');
    await once(server, 'listening');
    try {
        const response = await request(target, {method:'POST', headers:{cookie},
            body:new URLSearchParams({username:'employee-a',password:input.password})});
        requireOk(response.status === 302, 'login-status');
        const callback = new URL(response.headers.get('location'));
        requireOk(callback.origin + callback.pathname === 'http://127.0.0.1:18763/callback', 'callback');
        const incoming = once(server, 'request', {signal:AbortSignal.timeout(5000)});
        const result = request(callback);
        const [req, res] = await incoming;
        requireOk(req.headers.host === '127.0.0.1:18763' && req.method === 'GET', 'listener-host');
        res.writeHead(204, {'cache-control':'no-store'}).end();
        requireOk((await result).ok, 'listener-status');
        const pair = await login.complete(callback.origin + req.url);
        const payload = claim(pair.token);
        requireOk(payload.iss === issuer && payload.azp === 'mcp-native' &&
            payload.aud.includes(resource) && !payload.aud.includes('order-mcp'), 'audience');
        return pair;
    } finally {
        server.close();
        server.closeAllConnections();
    }
}

async function runNative() {
    const options = {resource, issuer, clientId:'mcp-native', scopes:['openid']};
    const anon = await request(resource);
    const challenge = anon.headers.get('www-authenticate');
    requireOk(anon.status === 401 && challenge.includes('resource_metadata="' + base +
        '/.well-known/oauth-protected-resource/mcp"') && challenge.includes('scope="generic.read"'), 'anonymous');
    const cancelled = await nativeLogin(options);
    cancelled.cancel();
    await assert.rejects(cancelled.complete('http://127.0.0.1:18763/callback'), /Invalid callback/);
    const limited = await nativeLogin(options);
    const a = await authorize(limited);
    requireOk((await send(a,'/console/api/capabilities',undefined,'GET')).status === 403, 'management');
    await start(a, userA);
    requireOk((await rpc(a,'tools/list')).tools.length === 7,'restricted-list');
    const denied = await rawCall(a,checkName,{orderId:own,expectedStatus:'paid'});
    const hint = denied.headers.get('www-authenticate') || '';
    requireOk(denied.status === 403 && hint.includes('error="insufficient_scope"') &&
        hint.includes('scope="generic.read order.check"'), 'scope-challenge');
    requireOk((await send(a,'/session',null,'DELETE')).status === 204, 'limited-end');
    await limited.logout();

    const login = await nativeLogin({...options, scopes:['openid','order.check']});
    const user = await authorize(login);
    await start(user, userA);
    await reads(user,own,[otherTenant,noTenant,foreign],true);
    const expiry = claim(user.token).exp;
    requireOk(expiry > now() && expiry <= now() + 45, 'lifetime');
    await delay((expiry - now() + 2) * 1000);
    const expired = await rawCall(user);
    requireOk(expired.status === 401 && expired.headers.get('www-authenticate')?.includes('error="invalid_token"'), 'expired');
    const next = await login.renew();
    requireOk(next.token !== user.token && claim(next.token).sub === claim(user.token).sub &&
        claim(next.token).aud.includes(resource), 'renewal');
    await rpc(next,'initialize',initArgs);
    requireOk((await send(next,'/mcp',{jsonrpc:'2.0',method:'notifications/initialized'},'POST',headers(next))).ok,'reconnect');
    requireOk((await rpc(next,'tools/list')).tools.length === 8,'reconnected-list');
    requireOk((await tool(next,'generic__get_orders',{id:own})).id === own,'reconnected-rls');
    requireOk((await send(next,'/session',null,'DELETE')).status === 204, 'linked-end');
    requireOk((await rawCall(next)).status === 403, 'unlinked');
    await login.logout();
    requireOk((await rawCall(next)).status === 401, 'logged-out');
    await assert.rejects(login.renew(), /sign-in required/);
    return {traces, anonymous:401, restricted:7, insufficientScope:403, full:8, expired:401, renewed:200,
        sessionEnded:403, loggedOut:401, rls:true, cancelled:true};
}

try {
    console.log(JSON.stringify(await runNative()));
} catch (error) {
    const code = /^[a-z0-9-]{1,40}$/i.test(error.message) ? error.message : error.name;
    console.log(JSON.stringify({failed:code, line:error.stack?.match(/eval\d*\]:(\d+)/)?.[1]}));
}
