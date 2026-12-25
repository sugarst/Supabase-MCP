// Node 24. One desktop login per process. No files, cookie jar or persistent credentials.
import http from 'node:http';
import { createHash, randomBytes, timingSafeEqual } from 'node:crypto';
import { Readable } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import { pathToFileURL } from 'node:url';

import { readFileSync } from 'node:fs';

export function clientPolicy() {
  const file = new URL('../../catalog/releases/phase2-readonly-v1/workbuddy.json', import.meta.url);
  const raw = readFileSync(file);
  const manifest = JSON.parse(readFileSync(new URL('manifest.json',file),'utf8'));
  if (manifest.sha256['workbuddy.json'] !== createHash('sha256').update(raw).digest('hex'))
    throw new Error('WorkBuddy policy digest mismatch');
  const policy = JSON.parse(raw);
  if (policy.releaseId !== 'phase2-readonly-v1' || !policy.tools.length ||
      !policy.retryOnSession404.every(name => policy.tools.includes(name)) ||
      new Set(policy.tools).size !== policy.tools.length) throw new Error('Invalid local WorkBuddy policy');
  return policy;
}
export function readOnlyTools() { return clientPolicy().tools; }
const random = () => randomBytes(32).toString('base64url');
const accept = 'application/json, text/event-stream';
const reject = status => { throw Object.assign(new Error('Request rejected'), { status }); };
const discard = r => r.body?.cancel().catch(() => {});
const auth = value => 'Bearer ' + value;
function matches(actual, expected) {
  const a = Buffer.from(actual || ''), b = Buffer.from(expected);
  return a.length === b.length && timingSafeEqual(a, b);
}

export function createBridge({ origin, resource = null, tokens, request = fetch, now = Date.now }) {
  if (new URL(origin).origin !== origin || !origin.startsWith('https://')) reject(400);
  if (resource !== null && resource !== origin + '/mcp') reject(400);
  const policy = clientPolicy();
  const reads = new Set(policy.tools), retry = new Set(policy.retryOnSession404);
  const localKey = random(), sessions = new Map();
  const started = now();
  let last = started, rotation, closed = false, generation = 0;
  function credentials(t) {
    if (!t?.access_token || !t.refresh_token || !(t.expires_in > 0)) reject(401);
    return { generation: ++generation, access: t.access_token, refresh: t.refresh_token, until: now() + 1000 * t.expires_in };
  }
  let current = credentials(tokens);
  function invalidate() {
    closed = true;
    current = null;
    sessions.clear();
  }
  function checkExpiry() {
    if (closed || now() - last >= 1800000 || now() - started >= 28800000) {
      invalidate();
      reject(401);
    }
  }
  const send = (path, opts) => request(origin + path, {
    ...opts, redirect: 'error', signal: AbortSignal.timeout(25000)
  });
  async function rotate() {
    try {
      const response = await send('/realms/mcp-pilot/protocol/openid-connect/token', {
        method: 'POST', body: new URLSearchParams({
          grant_type: 'refresh_token', client_id: 'desktop', refresh_token: current.refresh, ...(resource ? {resource} : {})
        })
      });
      if (!response.ok) { await discard(response); reject(401); }
      const next = credentials(await response.json());
      checkExpiry();
      current = next;
      return next;
    } catch {
      // The provider may have consumed the refresh token before the response was lost.
      invalidate();
      reject(401);
    } finally { rotation = undefined; }
  }
  async function active() {
    checkExpiry();
    if (current.until - now() > 75000) return current;
    return rotation ??= rotate();
  }
  function upstream(ticket, payload, id, version, method = 'POST') {
    const headers = { authorization: auth(ticket.access), accept };
    if (version) headers['mcp-protocol-version'] = version;
    if (id) headers['mcp-session-id'] = id;
    if (payload) headers['content-type'] = 'application/json';
    return send('/mcp', { method, headers, body: payload });
  }
  async function reconnect(item, ticket) {
    if (item.reconnecting) return item.reconnecting;
    item.reconnecting = (async () => {
      const init = await upstream(ticket, item.init);
      const id = init.headers.get('mcp-session-id');
      if (!init.ok || !id) { await discard(init); reject(init.ok ? 502 : init.status); }
      const text = await init.text();
      const json = JSON.parse(text.match(/^data:\s*(.+)$/m)?.[1] ?? text);
      if (!json.result?.protocolVersion || json.result.protocolVersion !== item.version) reject(502);
      const ready = await upstream(ticket, JSON.stringify({
        jsonrpc: '2.0', method: 'notifications/initialized'
      }), id, item.version);
      await discard(ready);
      if (!ready.ok) reject(ready.status);
      item.remote = id;
      item.generation = ticket.generation;
    })();
    try { await item.reconnecting; } finally { item.reconnecting = null; }
  }
  async function handle(req, res) {
    const host = '127.0.0.1:' + req.socket.localPort;
    if (req.url !== '/mcp' || req.headers.host !== host) reject(404);
    if (req.headers.origin && req.headers.origin !== 'http://' + host) reject(403);
    if (!matches(req.headers.authorization, auth(localKey))) reject(401);
    if (!['POST', 'DELETE', 'GET'].includes(req.method)) reject(405);
    checkExpiry();
    let rpc, payload;
    if (req.method === 'POST') {
      if (!/^application\/json(?:;|$)/i.test(req.headers['content-type'] || '')) reject(415);
      const chunks = [];
      let size = 0;
      for await (const block of req) {
        if ((size += block.length) > 65536) reject(413);
        chunks.push(block);
      }
      try { rpc = JSON.parse(Buffer.concat(chunks).toString('utf8')); } catch { reject(400); }
      if (rpc?.jsonrpc !== '2.0') reject(400);
      if (rpc.method === 'tools/call' ? !reads.has(rpc.params?.name) :
        !['initialize', 'notifications/initialized', 'ping', 'tools/list'].includes(rpc.method)) reject(403);
      payload = JSON.stringify(rpc);
    }
    const starting = rpc?.method === 'initialize';
    const key = req.headers['mcp-session-id'];
    const item = sessions.get(key);
    if (!starting && !item) reject(404);
    const ticket = await active();
    const version = req.headers['mcp-protocol-version'];
    if (item && version && !starting && version !== item.version) reject(400);
    if (!starting && item.generation !== ticket.generation && req.method !== 'DELETE') await reconnect(item, ticket);
    const oldId = starting ? undefined : item.remote;
    const call = () => upstream(ticket, payload, starting ? undefined : item.remote,
      starting ? undefined : item.version, req.method);
    let response = await call();
    // Retry only known read operations, once, on an expired upstream MCP session.
    if (!starting && req.method === 'POST' && response.status === 404 &&
        (rpc.method !== 'tools/call' || retry.has(rpc.params.name))) {
      await discard(response);
      if (item.remote === oldId) await reconnect(item, ticket);
      response = await call();
    }
    if (response.status === 401) invalidate();
    if (response.ok) {
      last = now();
      if (starting) {
        const remote = response.headers.get('mcp-session-id');
        if (remote) {
          const body = await response.text();
          const negotiated = JSON.parse(body.match(/^data:\s*(.+)$/m)?.[1] ?? body).result?.protocolVersion;
          if (!negotiated) reject(502);
          response = new Response(body, { status: response.status, headers: response.headers });
          const local = random();
          if (sessions.size >= 16) sessions.delete(sessions.keys().next().value);
          sessions.set(local, { remote, init: payload, version: negotiated, generation: ticket.generation });
          res.setHeader('Mcp-Session-Id', local);
        }
      }
    }
    if (req.method === 'DELETE') sessions.delete(key);
    res.statusCode = response.status;
    res.setHeader('Cache-Control', 'no-store');
    for (const h of ['content-type','retry-after','www-authenticate']) {
      const value = response.headers.get(h);
      if (value) res.setHeader(h, value);
    }
    if (response.body) await pipeline(Readable.fromWeb(response.body), res);
    else res.end();
  }
  const server = http.createServer({ requestTimeout: 15000 }, (req, res) => {
    handle(req, res).catch(e => {
      if (!res.headersSent) res.writeHead(e.status || 502, { 'Cache-Control': 'no-store' });
      res.end();
    });
  });
  return { server, localKey, invalidate, checkExpiry };
}

async function main() {
  const chunks = [];
  for await (const chunk of process.stdin) chunks.push(chunk);
  const config = JSON.parse(Buffer.concat(chunks).toString().replace(/^\uFEFF/, ''));
  const bridge = createBridge(config);
  config.tokens = null;
  chunks.length = 0;
  bridge.server.on('error', () => {
    console.error('无法启动本机服务，请确认端口 18764 可用。');
    process.exitCode = 1;
  });
  bridge.server.listen(18764, '127.0.0.1', () => {
    console.log('WorkBuddy · Streamable HTTP     http://127.0.0.1:18764/mcp');
    console.log('Bearer Token（仅本机有效）');
    console.log(bridge.localKey);
    console.log('请保留窗口。按 Ctrl+C 关闭。空闲 30 分钟或累计 8 小时后请重新登录。');
  });
  setInterval(() => {
    try { bridge.checkExpiry(); } catch {
      console.log('本次登录已结束，请重新启动登录工具并更换本机令牌。');
      bridge.server.close();
      bridge.server.closeAllConnections();
    }
  }, 5000).unref();
}
if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href)
  main().catch(() => { console.error('启动失败，请重新登录。'); process.exitCode = 1; });
