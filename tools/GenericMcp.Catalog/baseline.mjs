// Compare observed SDK results to the frozen pre-migration hashes, never bless a candidate.
import {readFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {deepStrictEqual, strictEqual} from 'node:assert';
import {digest} from './verify.mjs';
import {strictJson} from './sources.mjs';

const root = resolve(import.meta.dirname, '../..');
const read = file => strictJson(readFileSync(file, 'utf8'),file);
const expected = read(resolve(root,'catalog/business/baseline.v1.json'));
const directories = process.argv.slice(2);
const businessOnly = directories[0] === '--business-only';
if (businessOnly) directories.shift();
if (!directories.length) directories.push(process.env.MCP_CATALOG_OUTPUT);
for (const dir of directories) {
  for (const [filename,hash] of Object.entries(expected.snapshots)) {
    if (businessOnly && !['inventory.json','order.json'].includes(filename)) continue;
    strictEqual(digest(read(resolve(dir,filename))),hash,filename+' SDK drift');
  }
  for (const [filename,hash] of Object.entries(expected.contracts))
    strictEqual(digest(read(resolve(root,filename))),hash,filename+' policy drift');
  const stock = read(resolve(dir,'inventory.json')).samples.check_stock;
  deepStrictEqual(stock.lookup,{name:'get_stock_items',arguments:{id:stock.arguments.itemId}});
  deepStrictEqual(JSON.parse(stock.text),{result:'sufficient',traceId:'<traceId>'});
  console.log('F0 frozen contracts verified:',dir);
}
