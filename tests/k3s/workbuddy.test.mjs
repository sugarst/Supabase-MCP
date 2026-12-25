import { test } from 'node:test';
import assert from 'node:assert/strict';
import { once } from 'node:events';
import { createBridge } from '../../tools/workbuddy/relay.mjs';
import { readFileSync } from 'node:fs';

const protocolVersion = '2025-06-18';
const tokens = n => ({ access_token: 'access-' + n, refresh_token: 'refresh-' + n, expires_in: 600 });
async function fixture(t, resource = null) {
  const s = { time: 0, rotations: 0, sessions: 0, calls: 0, ready: 0, errors: [] };
  const origin = 'https://example.invalid';
  const bridge = createBridge({origin, resource, tokens: tokens(0), now: () => s.time,
    async request(url, opts) {
      assert.equal(opts.redirect, 'error');
      if (url === origin + '/realms/mcp-pilot/protocol/openid-connect/token') {
        assert.equal(opts.body.get('refresh_token'), tokens(s.rotations).refresh_token);
        assert.equal(opts.body.get('grant_type'), 'refresh_token');
        assert.equal(opts.body.get('resource'),resource);
        assert.equal(opts.body.get('client_id'), 'desktop');
        s.rotations++;
        if (s.lost) throw Error('lost response');
        return Response.json(tokens(s.rotations));
      }
      assert.equal(url, origin + '/mcp');
      assert.equal(opts.headers.authorization, 'Bearer ' + tokens(s.rotations).access_token);
      const rpc = JSON.parse(opts.body);
      if (rpc.method === 'initialize') {
        s.sessions++;
        return new Response('data: ' + JSON.stringify({result:{protocolVersion}}) + '\n\n',
          {headers:{'mcp-session-id':'remote-'+s.sessions, 'content-type':'text/event-stream'}});
      }
      assert.equal(opts.headers['mcp-session-id'], 'remote-'+s.sessions);
      assert.equal(opts.headers['mcp-protocol-version'], protocolVersion);
      if (rpc.method === 'notifications/initialized') {
        s.ready++;
        return new Response(null,{status:202});
      }
      s.calls++;
      return Response.json({result:{}}, {status: s.errors.shift() || 200});
    }
  });
  bridge.server.listen(0, '127.0.0.1');
  await once(bridge.server, 'listening');
  t.after(() => { bridge.server.close(); bridge.server.closeAllConnections(); });
  const url = 'http://127.0.0.1:' + bridge.server.address().port + '/mcp';
  const headers = {'content-type':'application/json', authorization:'Bearer '+bridge.localKey};
  s.rpc = async (method = 'tools/list', params = {}, extra = {}) => {
    const response = await fetch(url,{method:'POST', headers:{...headers,...extra},
      body:JSON.stringify({jsonrpc:'2.0',method,params})});
    await response.text();
    return response;
  };
  const init = await s.rpc('initialize',{protocolVersion:'2025-11-25'});
  assert.equal(init.status,200);
  headers['mcp-session-id'] = init.headers.get('mcp-session-id');
  assert.notEqual(headers['mcp-session-id'],'remote-1');
  headers['mcp-protocol-version'] = protocolVersion;
  assert.equal((await s.rpc('notifications/initialized')).status,202);
  return s;
}

test('every frozen read is forwarded and can recover from a single missing session', async t => {
  const {tools} = JSON.parse(readFileSync(new URL('../../catalog/phase2-readonly.json', import.meta.url)));
  const s = await fixture(t);
  for (const {service, sdk, sample} of tools) {
    const name = service + '__' + sdk.name;
    s.errors.push(404, 200);
    assert.equal((await s.rpc('tools/call', {name, arguments: sample.arguments})).status, 200, name);
  }
  assert.equal(s.calls, tools.length * 2);
  assert.equal((await s.rpc('tools/call', {name: 'generic__get_unregistered'})).status, 403);
  assert.equal(s.calls, tools.length * 2);
});

test('use the approved resource on refresh and refuse mismatched audiences', async t => {
  const s = await fixture(t,'https://example.invalid/mcp');
  s.time += 550000;
  assert.equal((await s.rpc()).status,200);
  assert.equal(s.rotations,1);
  assert.throws(() => createBridge({origin:'https://example.invalid', resource:'https://other.invalid/mcp', tokens:tokens(0)}));
});

test('rotate once, reconnect using negotiated protocol and retain the local session', async t => {
  const s = await fixture(t);
  s.time += 550000;
  const requests = await Promise.all([s.rpc(),s.rpc()]);
  assert.deepEqual(requests.map(r => r.status), [200,200]);
  assert.deepEqual([s.rotations,s.sessions,s.ready],[1,2,2]);
  s.time += 550000;
  assert.equal((await s.rpc('tools/call',{name:'order__check_order'})).status,200);
  assert.deepEqual([s.rotations,s.sessions,s.ready],[2,3,3]);
});
test('recover once from a missing gateway session, never replay revoked access', async t => {
  const s = await fixture(t);
  s.errors.push(404,200,403,404,404);
  assert.equal((await s.rpc()).status,200);
  assert.equal((await s.rpc()).status,403);
  assert.equal((await s.rpc()).status,404);
  assert.deepEqual([s.calls,s.sessions,s.ready],[5,3,3]);
});
test('do not reuse a refresh token when a response is lost', async t => {
  const s = await fixture(t);
  s.lost = true;
  s.time = 560000;
  assert.equal((await s.rpc()).status,401);
  assert.equal((await s.rpc()).status,401);
  assert.equal(s.rotations,1);
});
test('reject foreign origins, unknown sessions, missing keys and non-read tools locally', async t => {
  const s = await fixture(t);
  assert.equal((await s.rpc('tools/list',{}, {origin:'https://example.invalid'})).status,403);
  assert.equal((await s.rpc('tools/list',{}, {authorization:''})).status,401);
  assert.equal((await s.rpc('tools/list',{}, {'mcp-session-id':'other'})).status,404);
  assert.equal((await s.rpc('tools/call',{name:'generic__insert_orders'})).status,403);
  assert.equal(s.calls,0);
  s.time = 1800000;
  assert.equal((await s.rpc()).status,401);
  assert.equal(s.rotations,0);
});
test('401 invalidates the connection instead of retrying', async t => {
  const s = await fixture(t);
  s.errors.push(401);
  assert.equal((await s.rpc()).status,401);
  assert.equal((await s.rpc()).status,401);
  assert.equal(s.calls,1);
});
