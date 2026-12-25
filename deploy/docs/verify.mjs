import assert from 'node:assert/strict';
import { globSync, readFileSync } from 'node:fs';
import { get } from 'node:https';
import { setTimeout as delay } from 'node:timers/promises';
import { createInstance } from '../../site/dist-gateway/pagefind/pagefind.js';

const origin = process.env.MCP_DOCS_ORIGIN;
const ca = readFileSync(process.argv[2]);

// Resolve the configured origin via DNS and verify TLS.
globalThis.fetch = async input => {
  const url = new URL(input, origin);
  assert.equal(url.origin, origin);
  return new Promise((resolve, reject) => {
    const req = get(url, { ca }, res => {
      const chunks = [];
      res.on('data', chunk => chunks.push(chunk));
      res.on('error', reject);
      res.on('end', () => {
        const body = chunks.length ? Buffer.concat(chunks) : null;
        resolve(new Response(body, { status: res.statusCode }));
      });
    });
    req.setTimeout(10000, () => req.destroy(new Error('Gateway timeout')));
    req.on('error', reject);
  });
};

// Gateway configuration can propagate after the workload becomes ready.
const local = file => readFileSync(new URL('../../site/dist-gateway/' + file, import.meta.url));
for (let retry = 0; ; retry++) {
  const matches = await Promise.all(['index.html', 'pagefind/pagefind-entry.json'].map(async file => {
    const response = await fetch(file === 'index.html' ? '/docs/' : '/docs/' + file);
    return response.ok && local(file).equals(Buffer.from(await response.arrayBuffer()));
  }));
  if (matches.every(Boolean)) break;
  assert(retry < 15, 'Published homepage or search index differs from candidate');
  await delay(2000);
}
const pages = globSync('**/index.html', { cwd: new URL('../../site/dist-gateway/', import.meta.url) });
for (const file of pages) {
  const path = file.replaceAll('\\', '/');
  const response = await fetch('/docs/' + path.slice(0, -'index.html'.length));
  assert.equal(response.status, 200, path);
  assert(local(path).equals(Buffer.from(await response.arrayBuffer())), path);
}
console.log('Matched', pages.length, 'published pages to the candidate.');
const index = createInstance({ basePath: origin + '/docs/pagefind/', baseUrl: '/docs/' });
await index.init();
for (const term of ['Keycloak', 'reverify', '身份委托', '新增暴露表', 'get_orders']) {
  const { results } = await index.search(term);
  const { url } = await results[0].data();
  const path = new URL(url, origin).pathname;
  assert(path.startsWith('/docs/'));
  assert.equal((await fetch(path)).status, 200, path);
  console.log(term, decodeURI(path));
}
for (const [path, status] of [['/healthz', 204], ['/mcp', 401], ['/pilot/mcp', 404], ['/extended/mcp', 404]]) {
  assert.equal((await fetch(path)).status, status, path);
}
console.log('Verified', origin + '/docs/', 'and original MCP routes.');
