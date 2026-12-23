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
for (const term of ['身份委托', '新增暴露表', 'get_orders']) {
  const { results } = await index.search(term);
  assert(results.length > 0, 'No matches for ' + term);
}
console.log('Verified %d pages, %d internal links and Chinese / English search.', pages.size, count);
