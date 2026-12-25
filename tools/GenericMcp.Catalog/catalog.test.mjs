import assert from 'node:assert/strict';
import {spawnSync} from 'node:child_process';
import {mkdtempSync, writeFileSync, readFileSync, rmSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {test} from 'node:test';
import {loadSources, strictJson} from './sources.mjs';
import {digest, verify} from './verify.mjs';

const baseline = loadSources();
const tool = (sdk, name) => sdk.tools.find(t => t.name === name);
const generic = s => s.route.backendRefs.find(b => b.name === 'generic');
const auth = s => s.route.securityPolicy.authorization;
const order = s => auth(s).rules.find(r => r.target.tools.some(t => t.backend === 'order'));

test('frozen release agrees with the SDK, deployment and desktop client', () => {
  assert.deepEqual(verify(baseline), []);
  assert.equal(baseline.registry.tools.length, 8);
});

test('reordering sets, JSON properties and route rules is harmless', () => {
  const s = structuredClone(baseline);
  s.sdk.generic.tools.reverse();
  generic(s).toolSelector.include.reverse();
  auth(s).rules.reverse();
  s.relay.reverse();
  s.reads.reverse();
  assert.deepEqual(verify(s), []);
  assert.equal(digest({a:1,b:2}), digest({b:2,a:1}));
});

test('duplicate JSON keys cannot shadow a policy', () => {
  assert.throws(() => strictJson('{"rules":[{"scope":"x","scope":"y"}]}', 'rules'), /unique/i);
});

for (const [label, change, diagnostic] of [
  ['unreviewed baseline edit', s => s.registry.tools[0].resource = 'private', 'registry.sha256'],
  ['unknown policy field', s => s.registry.services.order.extra = true, 'registry.services.order'],
  ['incorrect public name', s => s.registry.tools[0].publicName = 'generic__other', 'count_orders.publicName'],
  ['lost rejection case', s => s.sdk.order.samples.check_order.rejectedArguments.pop(), 'check_order.rejectedArguments'],
  ['duplicate tool', s => s.registry.tools[1] = s.registry.tools[0], 'registry.generic__count_orders'],
  ['removed SDK tool', s => s.sdk.generic.tools.pop(), 'sdk.generic.tools.'],
  ['extra SDK tool', s => s.sdk.order.tools.push({name:'other'}), 'sdk.order.tools.other'],
  ['parameter default', s => tool(s.sdk.generic,'list_orders').inputSchema.properties.limit.default = 99, 'list_orders.inputSchema.properties.limit.default'],
  ['missing required UUID', s => delete s.sdk.order.tools[0].inputSchema.required, 'check_order.inputSchema.required'],
  ['changed type', s => tool(s.extended,'get_orders').inputSchema.properties.id.type = 'integer', 'get_orders.inputSchema.properties.id.type'],
  ['read-only flag', s => s.sdk.order.tools[0].annotations.readOnlyHint = false, 'check_order.annotations.readOnlyHint'],
  ['changed Generic operation', s => s.sdk.generic.authorization.list_orders.operation = 'row.get', 'list_orders.operation'],
  ['misdirected extended resource', s => s.extended.authorization.get_orders.resource = 'public.other', 'get_orders.resource'],
  ['missing authorization evidence', s => delete s.sdk.generic.authorization, 'sdk.generic.authorization'],
  ['changed result', s => s.sdk.generic.samples.count_orders.text = '{"count":"1"}', 'count_orders.result.count'],
  ['CSV columns', s => s.sdk.generic.samples.export_orders_csv.text = 'id,secret', 'export_orders_csv.result'],
  ['wrong nested argument', s => s.sdk.order.samples.check_order.lookup.arguments.id = 'other', 'lookup.arguments.id'],
  ['missing direct read', s => s.reads.pop(), 'delegation.reads'],
  ['incorrect ticket audience', s => s.rules[0].audience = 'other', 'delegation.rules.order__check_order.audience'],
  ['wrong mapping', s => s.rules[0].from = 'other', 'delegation.rules.order__check_order.from'],
  ['unregistered delegation', s => s.rules[0].target = 'get_other', 'delegation.rules.order__check_order.target'],
  ['rule duplicated', s => s.rules.push(s.rules[0]), 'delegation.rules.order__check_order: duplicate'],
  ['wrong rule mount', s => s.settings.files = [], 'delegation.settings.files'],
  ['writes enabled', s => s.env.find(e => e.name.endsWith("Write")).value = 'true', 'generic.env.Features__Crud__Write'],
  ['CSV disabled in default host', s => s.defaults.ExportCsv = false, 'generic.defaults.ExportCsv'],
  ['MRTR enabled', s => s.settings.literals.push('ENABLE_MRTR=true'), 'delegation.settings.writes'],
  ['missing route', s => generic(s).toolSelector.include.pop(), 'gateway.backends.generic.toolSelector.include.export_orders_csv: missing'],
  ['unexpected header', s => generic(s).forwardHeaders.push({name:'Authorization'}), 'gateway.backends.generic.forwardHeaders'],
  ['gateway allows by default', s => auth(s).defaultAction = 'Allow', 'gateway.authorization.defaultAction'],
  ['missing authorization', s => auth(s).rules = [order(s)], 'gateway.authorization.tools.generic__'],
  ['duplicate authorization', s => auth(s).rules.push(order(s)), 'gateway.authorization.order__check_order'],
  ['broader scope', s => order(s).source.jwt.scopes = ['generic.read'], 'order__check_order.source.jwt.scopes'],
  ['removed pilot check', s => delete order(s).cel, 'order__check_order.cel'],
  ['unapproved desktop tool', s => s.relay.push('generic__insert_orders'), 'workbuddy.tools'],
  ['incorrect desktop scope', s => s.requestedScopes.pop(), 'workbuddy.scopes'],
  ['wrong audit identity', s => s.audit = s.audit.replace('CN=order','CN=other'), 'audit.locations'],
  ['removed audit registration', s => s.auditSeed = '', 'audit.seed']
]) test('reject ' + label, () => {
  const s = structuredClone(baseline);
  change(s);
  const issues = verify(s);
  assert.ok(issues.some(i => i.includes(diagnostic)), issues.join('\n') || 'unexpected success');
});

test('CLI fails closed for missing evidence and reports a real SDK drift without updating approval', t => {
  const dir = mkdtempSync(join(tmpdir(), 'catalog-test-'));
  t.after(() => rmSync(dir, {recursive:true, force:true}));
  const check = () => spawnSync(process.execPath, ['check.mjs'], {
    cwd: import.meta.dirname, env: {...process.env, MCP_CATALOG_OUTPUT:dir}, encoding:'utf8'
  });
  assert.equal(check().status, 1);
  const s = structuredClone(baseline);
  tool(s.sdk.generic,'list_orders').inputSchema.properties.limit.default = 100;
  for (const [name, value] of Object.entries({...s.sdk, 'generic-extended':s.extended, delegation:s.reads}))
    writeFileSync(join(dir,name + '.json'), JSON.stringify(value));
  const attempt = check();
  assert.equal(attempt.status, 1);
  const report = JSON.parse(readFileSync(join(dir,'report.json')));
  assert.equal(report.status, 'failed');
  assert.match(report.differences.join('\n'), /list_orders.inputSchema.properties.limit.default/);
  assert.equal(report.sha256, baseline.frozenDigest);
});
