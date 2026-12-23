import assert from 'node:assert/strict';
import { globSync, readFileSync } from 'node:fs';
import { get } from 'node:https';
import { setTimeout as delay } from 'node:timers/promises';
import { createInstance } from '../../site/dist-example/pagefind/pagefind.js';

const origin = 'https://mcp.example.invalid:30443';
const ca = readFileSync(process.argv[2]);

// Pin the LAN address but still validate the Gateway's hostname and CA.
globalThis.fetch = async input => {
  const url = new URL(input, origin);
  assert.equal(url.origin, origin);
  return new Promise((resolve, reject) => {
    const req = get(url, { ca, family: 4, lookup: (_, opts, cb) => cb(null, '192.0.2.10', 4) }, res => {
      const chunks = [];
      res.on('data', chunk => chunks.push(chunk));
      res.on('error', reject);
      res.on('end', () => resolve(new Response(Buffer.concat(chunks), { status: res.statusCode })));
    });
    req.setTimeout(10000, () => req.destroy(new Error('Gateway timeout')));
    req.on('error', reject);
  });
};

// Gateway configuration can propagate after the workload becomes ready.
const local = file => readFileSync(new URL('../../site/dist-example/' + file, import.meta.url));
for (let retry = 0; ; retry++) {
  const home = await fetch('/docs/');
  if (home.ok && local('index.html').equals(Buffer.from(await home.arrayBuffer()))) break;
  assert(retry < 15, 'Published homepage differs from candidate');
  await delay(2000);
}
const meta = await fetch('/docs/pagefind/pagefind-entry.json');
assert(local('pagefind/pagefind-entry.json').equals(Buffer.from(await meta.arrayBuffer())));
const pages = globSync('**/index.html', { cwd: new URL('../../site/dist-example/', import.meta.url) });
for (const file of pages) {
  const path = file.replaceAll('\\', '/');
  const response = await fetch('/docs/' + path.slice(0, -'index.html'.length));
  assert.equal(response.status, 200, path);
  assert(local(path).equals(Buffer.from(await response.arrayBuffer())), path);
}
console.log('Matched', pages.length, 'published pages to the candidate.');
const index = createInstance({ basePath: origin + '/docs/pagefind/', baseUrl: '/docs/' });
await index.init();
for (const term of ['身份委托', '新增暴露表', 'get_orders']) {
  const { results } = await index.search(term);
  const { url } = await results[0].data();
  const path = new URL(url, origin).pathname;
  assert(path.startsWith('/docs/'));
  assert.equal((await fetch(path)).status, 200, path);
  console.log(term, decodeURI(path));
}
for (const [path, status] of [['/healthz', 200], ['/mcp', 401], ['/extended/mcp', 404]]) {
  assert.equal((await fetch(path)).status, status, path);
}
console.log('Verified', origin + '/docs/', 'and original MCP routes.');
