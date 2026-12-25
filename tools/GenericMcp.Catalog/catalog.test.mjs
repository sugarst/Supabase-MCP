import assert from 'node:assert/strict';
import {spawnSync} from 'node:child_process';
import {mkdtempSync, writeFileSync, readFileSync, rmSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {test} from 'node:test';
import {loadSources, strictJson} from './sources.mjs';
import {digest, verify} from './verify.mjs';
import {compile, differences} from './release.mjs';
import {parseAllDocuments} from 'yaml';

const baseline = loadSources();
const tool = (sdk, name) => sdk.tools.find(t => t.name === name);
const generic = s => s.route.backendRefs.find(b => b.name === 'generic');
const auth = s => s.route.securityPolicy.authorization;
const order = s => auth(s).rules.find(r => r.target.tools.some(t => t.backend === 'order'));

test('release is reproducible, approved and limited to read contracts', () => {
  const files = compile(baseline);
  const changed = structuredClone(baseline);
  changed.registry.tools.reverse();
  changed.frozenDigest = digest(changed.registry);
  const again = compile(changed);
  for (const key of Object.keys(files).filter(k => k !== 'manifest.json')) assert.equal(files[key],again[key]);
  assert.deepEqual(differences(files),[]);
  const policy = JSON.parse(files['delegation.json']);
  assert.deepEqual(policy.direct.map(t=>t.tool),baseline.reads.map(n=>'generic__'+n).sort());
  assert.ok(policy.direct.every(t=>t.scopes.includes('generic.read')));
  assert.deepEqual(policy.rules,[{...baseline.rules[0],to:'id',workloadKeyRef:'WORKLOAD_KEY'}]);
  const client = JSON.parse(files['workbuddy.json']);
  assert.deepEqual(client.retryOnSession404,client.tools);
  assert.ok(!/WORKLOAD|EXCHANGE_SECRET|Bearer|Authorization/.test(files['workbuddy.json']));
  assert.deepEqual(JSON.parse(files['identity-plan.json']).optionalScopes,['order.check']);
  assert.deepEqual(JSON.parse(files['generic.json']).tables.orders.columns,
    ['id','user_id','tenant_id','status','amount','created_at']);
});

test('compiled router, workload proxies and network policies agree', () => {
  const files = compile(baseline);
  const docs = name => parseAllDocuments(files[name]).map(d=>d.toJS());
  const route = docs('route.yaml').find(r=>r.kind==='MCPRoute').spec;
  assert.deepEqual(verify({...baseline,route}),[]);
  const backends = docs('route.yaml').filter(r=>r.kind==='Backend');
  assert.equal(backends.length,route.backendRefs.length);
  for (const backend of backends) {
    const ip = backend.spec.endpoints[0].ip;
    assert.equal(ip.address,'127.0.0.1');
    assert.ok(files['gateway.conf'].includes('listen 127.0.0.1:'+ip.port+';'));
  }
  assert.ok(files['gateway.conf'].includes('CN=delegation'));
  const policies = docs('policies.yaml');
  const incoming = policies.find(p=>p.metadata.name==='generic').spec.ingress;
  assert.deepEqual(incoming.filter(r=>r.ports[0].port===8445).map(r=>r.from[0].podSelector.matchLabels.app),['delegation']);
  const orderEgress = policies.find(p=>p.metadata.name==='order').spec.egress;
  assert.ok(orderEgress.some(r=>r.to[0].podSelector.matchLabels.app==='order' && r.ports[0].port===8444));
  assert.doesNotMatch(files['kustomization.yaml'],/CATALOG_APPROVED_SHA256/);
  assert.match(files['kustomization.yaml'],/value: shadow/);
});

test('unexpected, stale or missing generated files block publication', t => {
  const dir = mkdtempSync(join(tmpdir(),'catalog-output-'));
  t.after(()=>rmSync(dir,{recursive:true,force:true}));
  const files = compile(baseline);
  writeFileSync(join(dir,'gateway.conf'),'changed');
  writeFileSync(join(dir,'extra.json'),'{}');
  const errors = differences(files,dir).join('\n');
  assert.match(errors,/gateway\.conf: missing or changed/);
  assert.match(errors,/delegation\.json: missing or changed/);
  assert.match(errors,/extra\.json: unexpected/);
  const invalid = structuredClone(baseline);
  invalid.registry.tools.find(t=>t.delegation).delegation.target = 'list_orders';
  assert.throws(()=>compile(invalid),/delegation\.target/);
});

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
