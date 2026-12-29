import assert from 'node:assert/strict';
import { globSync, readFileSync } from 'node:fs';
import { readFile } from 'node:fs/promises';
import { base, output, readmes, route } from './src/documents.mjs';
const { createInstance } = await import('./' + output + '/pagefind/pagefind.js');

const sources = [...Object.keys(readmes), ...globSync('docs/**/*.md', { cwd: '..' })];
const pages = new Map();
for (const source of sources) {
  const path = route(source.replaceAll('\\', '/'));
  const html = readFileSync(output + path.slice(base.length) + 'index.html', 'utf8');
  assert.equal(html.match(/<h1\b/g)?.length, 1, source);
  assert(!pages.has(path), 'Duplicate route ' + path);
  pages.set(path, html);
}

const access = pages.get(route('docs/access.md'));
const example = 'https://mcp.example.invalid:30443';
const expected = base && process.env.MCP_DOCS_ORIGIN || example;
for (const path of ['/mcp', '/.well-known/oauth-protected-resource/mcp', '/console/']) {
  assert(access.includes(expected + path), 'Missing access URL ' + path);
}
if (expected !== example) assert(!access.includes(example + '/'));
assert(access.includes('18764/mcp') && access.includes('TableAllowWrite') && access.includes('128.50'));
assert(access.includes('Supabase Auth service') && access.includes('DELETE /session') && access.includes('POST /link'));
assert(access.includes('https://sso.example.org/realms/team/.well-known/openid-configuration'));
assert(access.includes('-Issuer') && !access.includes(expected + '/realms/'));
const auth = pages.get(route('docs/MCP-统一认证-双模式接入.md'));
const deployment = pages.get(route('deploy/k3s/overlays/README.md'));
assert(auth.includes('SUPABASE_ISSUER') && auth.includes('KEYCLOAK_BACKCHANNEL'));
assert(deployment.includes('foundations') && deployment.includes('IsolatedLab') && deployment.includes('mcp_gateway'));
assert(deployment.includes('business-') && deployment.includes('runtimeSha256') && deployment.includes('reconcile'));
assert(deployment.includes('wait-db') && deployment.includes('PGUSER') && deployment.includes('127.0.0.1:3001/ready'));
const coldStart = pages.get(route('docs/Generic-MCP-数据库连接与K3s冷启动治理技术方案.md'));
assert(coldStart.includes('RollingUpdate') && coldStart.includes('IsolatedLab') && coldStart.includes('data:image/svg+xml'));
assert(coldStart.includes('Delegation 独立初始化与就绪治理') && coldStart.includes('event_freshness'));
assert(auth.includes('native_ready') && deployment.includes('8081/healthz'));
assert(pages.get(route('docs/Generic-MCP-专项介绍.md')).includes('supabase-mcp-unified.neoncompass6.chatgpt.site'));

const oauth = pages.get(route('docs/MCP-统一认证-M4-OAuth自动发现与客户端接入.md'));
assert(access.includes('GenericMcp.WorkBuddy.exe --check-policy') && !access.includes('-AutoDiscover') && access.includes('insufficient_scope'));
assert(oauth.includes('/.well-known/oauth-protected-resource/mcp') && oauth.includes('GATEWAY_TOKEN_AUDIENCE'));
assert(oauth.includes('OAUTH_DISCOVERY_ENABLED') && oauth.includes('DELETE /session'));

let count = 0;
for (const [path, html] of pages) {
  assert(pages.get(base + '/').includes('href="' + path + '"'), 'Missing navigation for ' + path);
  for (const [, href] of html.matchAll(/<a\b[^>]*? href="([^"]+)"/g)) {
    if (/^(?:[a-z]+:|\/\/)/i.test(href)) continue;
    const url = new URL(href, 'http://localhost' + path);
    const target = pages.get(decodeURIComponent(url.pathname));
    const id = decodeURIComponent(url.hash.slice(1));
    assert(target && (!id || target.includes('id="' + id + '"')), path + ' → ' + href);
    count++;
  }
}

// Exercise the built Pagefind client against local files without starting a server.
const meta = JSON.parse(readFileSync(output + '/pagefind/pagefind-entry.json', 'utf8'));
assert.equal(meta.languages['zh-cn'].page_count, pages.size);
globalThis.fetch = async url => new Response(await readFile(new URL(url)));
const index = createInstance({ basePath: new URL('./' + output + '/pagefind/', import.meta.url).href });
await index.init();
for (const term of ['Keycloak', 'reverify', '身份委托', '新增暴露表', 'get_orders']) {
  const { results } = await index.search(term);
  assert(results.length > 0, 'No matches for ' + term);
}
console.log('Verified %d pages, %d internal links and Chinese / English search.', pages.size, count);
