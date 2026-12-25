// Local shortcut. CI already exports the same evidence during full test runs.
import {spawnSync} from 'node:child_process';
import {mkdirSync, mkdtempSync} from 'node:fs';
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

for (const solution of ['GenericMcp.slnx', 'samples/OrderMcp/OrderMcp.slnx', 'samples/InventoryMcp/InventoryMcp.slnx']) {
  run('dotnet', ['test', solution, '--no-restore', '-c', 'Release', '-warnaserror',
    '--filter', 'FullyQualifiedName~CatalogSnapshot']);
}
run(process.execPath, [join(import.meta.dirname, 'check.mjs')]);
run(process.execPath, [join(import.meta.dirname, 'baseline.mjs')]);
run(process.execPath, ['--test', join(import.meta.dirname, 'catalog.test.mjs'), join(import.meta.dirname, 'business.test.mjs'), join(import.meta.dirname, 'delivery.test.mjs')]);
run(process.execPath, [join(import.meta.dirname, 'business.mjs')]);
run(process.execPath, [join(import.meta.dirname, 'business.mjs'), '--inventory-only']);
run(process.execPath, [join(import.meta.dirname, 'rehearse.mjs')]);
