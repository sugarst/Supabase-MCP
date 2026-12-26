// Local shortcut. CI already exports the same evidence during full test runs.
import {spawnSync} from 'node:child_process';
import assert from 'node:assert/strict';
import {strictJson} from './sources.mjs';
import {mkdirSync, mkdtempSync, readFileSync, writeFileSync, lstatSync} from 'node:fs';
import {join, resolve} from 'node:path';

const root = resolve(import.meta.dirname, '../..');
const parent = join(root, 'artifacts/catalog');
mkdirSync(parent, {recursive:true});
const directory = mkdtempSync(join(parent, 'run-'));
console.log('MCP_CATALOG_OUTPUT=' + directory);

function run(command, args) {
  const result = spawnSync(command, args, {
    cwd: root, stdio: 'inherit', env: {...process.env, MCP_CATALOG_OUTPUT: directory}
  });
  if (result.error) throw result.error;
  if (result.status !== 0) process.exit(result.status ?? 1);
}

const registry = file=>strictJson(readFileSync(join(root,'catalog/business',file),'utf8'),file);
const local = registry('capture.v1.json');
const [option,source,...extra] = process.argv.slice(2);
assert(!option || (option==='--evidence' && source && !extra.length),'usage: capture.mjs [--evidence DIRECTORY]');
if (source) {
  // Data only. Do not run third-party projects or accept manifests/paths supplied by them.
  const names = [...Object.keys(local),...registry('partners.v1.json').registrations.map(r=>r.service)];
  for (const name of names) {
    assert(/^[a-z][a-z0-9]{0,23}$/.test(name));
    const path = resolve(source,name+'.json');
    const stat = lstatSync(path);
    assert(stat.isFile() && stat.size<=1024*1024,'expected a small regular snapshot');
    const bytes = readFileSync(path);
    strictJson(bytes.toString('utf8'),name);
    writeFileSync(join(directory,name+'.json'),bytes,{flag:'wx'});
  }
}
for (const solution of ['GenericMcp.slnx', ...(source?[]:Object.values(local))]) {
  run('dotnet', ['test', solution, '--no-restore', '-c', 'Release', '-warnaserror',
    '--filter', 'FullyQualifiedName~CatalogSnapshot']);
}
run(process.execPath, [join(import.meta.dirname, 'check.mjs')]);
run(process.execPath, [join(import.meta.dirname, 'baseline.mjs')]);
run(process.execPath, ['--test', join(import.meta.dirname, 'catalog.test.mjs'), join(import.meta.dirname, 'business.test.mjs'), join(import.meta.dirname, 'delivery.test.mjs')]);
run(process.execPath, [join(import.meta.dirname, 'business.mjs')]);
run(process.execPath, [join(import.meta.dirname, 'business.mjs'), '--inventory-only']);
run(process.execPath, [join(import.meta.dirname, 'rehearse.mjs')]);
if (source) run(process.execPath,[join(import.meta.dirname,'business.mjs'),'--partners']);
