import {createHash} from 'node:crypto';
import {registry, jsonSchema} from './schema.mjs';

const external = t => t.service + '__' + t.sdk.name;
const sorted = list => [...list].sort();
const isObject = v => v !== null && typeof v === 'object';
const canonical = value => JSON.stringify(value, (_, x) => isObject(x) && !Array.isArray(x)
  ? Object.fromEntries(sorted(Object.keys(x)).map(k => [k, x[k]])) : x);
export const digest = value => createHash('sha256').update(canonical(value)).digest('hex');

// Compare sets by identity. Array order remains meaningful for the sample results and CSV columns.
export function verify(src) {
  const errors = [];
  const fail = (path, reason) => errors.push(path + ': ' + reason);
  function compare(path, expected, actual) {
    if (expected === actual) return;
    if (isObject(expected) && isObject(actual) && Array.isArray(expected) === Array.isArray(actual)) {
      for (const key of sorted(new Set([...Object.keys(expected), ...Object.keys(actual)]))) {
        const child = path + '.' + key;
        if (!Object.hasOwn(actual, key)) fail(child, 'missing');
        else if (!Object.hasOwn(expected, key)) fail(child, 'unexpected');
        else compare(child, expected[key], actual[key]);
      }
    } else {
      const show = x => (JSON.stringify(x) ?? 'undefined').slice(0, 150);
      fail(path, 'expected ' + show(expected) + ', received ' + show(actual));
    }
  }
  function index(path, rows, key) {
    const entries = Object.create(null);
    for (const row of rows) {
      const id = key(row);
      if (Object.hasOwn(entries, id)) fail(path + '.' + id, 'duplicate');
      entries[id] = row;
    }
    return entries;
  }
  function membership(path, expected, actual) {
    const asSet = values => index(path, values, x => x);
    compare(path, asSet(expected), asSet(actual));
  }
  const parsed = registry.safeParse(src.registry);
  if (!parsed.success) return parsed.error.issues.map(i => 'registry.' + i.path.join('.') + ': ' + i.message);
  const {tools, services, entryScope} = parsed.data;
  compare('registry.sha256', src.frozenDigest, digest(src.registry));
  compare('schema', jsonSchema, src.schema);
  const approved = index('registry', tools, external);
  const names = sorted(Object.keys(approved));
  const members = service => tools.filter(t => t.service === service);
  const locals = service => sorted(members(service).map(t => t.sdk.name));
  compare('registry.generic.count', 7, members('generic').length);
  compare('registry.order.count', 1, members('order').length);
  compare('registry.entryScope', services.generic.gatewayScope, entryScope);

  function checkSdk(label, service, snapshot) {
    const actual = index(label, snapshot.tools, t => t.name);
    compare(label + '.tools', Object.fromEntries(members(service).map(t => [t.sdk.name, t.sdk])), actual);
    compare(label + '.samples', locals(service), sorted(Object.keys(snapshot.samples)));
    if (service === 'generic') {
      const expected = Object.fromEntries(members(service).map(t =>
        [t.sdk.name, {operation: t.operation, resource: t.resource}]));
      compare(label + '.authorization', expected, snapshot.authorization);
    }
    for (const t of members(service)) {
      const name = t.sdk.name, sample = snapshot.samples[name];
      if (!sample) continue;
      const path = label + '.samples.' + name;
      compare(path + '.arguments', t.sample.arguments, sample.arguments);
      compare(path + '.rejectedArguments', t.rejectedArguments, sample.rejectedArguments);
      try {
        const result = t.resultEncoding === 'csv-text' ? sample.text : JSON.parse(sample.text);
        compare(path + '.result', t.sample.result, result);
      } catch { fail(path + '.result', 'invalid JSON text'); }
      const d = t.delegation;
      compare(path + '.lookup', d && {name: d.target, arguments: {[d.to]: t.sample.arguments[d.from]}}, sample.lookup);
    }
  }
  for (const service of Object.keys(services)) checkSdk('sdk.' + service, service, src.sdk[service]);
  checkSdk('sdk.genericExtended', 'generic', src.extended);
  membership('delegation.reads', locals('generic'), src.reads);
  membership('workbuddy.tools', names, src.relay);
  const scopes = sorted(Object.values(services).map(s => s.gatewayScope));
  compare('workbuddy.scopes', sorted(['openid', ...scopes.filter(s => s !== entryScope)]), sorted(src.requestedScopes));

  const expectedRules = {};
  for (const t of tools) {
    const id = external(t), path = 'registry.' + id;
    compare(path + '.publicName', id, t.publicName);
    const {inputSchema: input} = t.sdk;
    for (const field of input.required ?? []) {
      if (!Object.hasOwn(input.properties, field) || !Object.hasOwn(t.sample.arguments, field))
        fail(path, 'missing required field ' + field);
    }
    for (const field of Object.keys(t.sample.arguments))
      if (!Object.hasOwn(input.properties, field)) fail(path, 'unknown example argument ' + field);
    compare(path + '.resultEncoding', t.operation === 'row.export' ? 'csv-text' : 'json-text', t.resultEncoding);
    const business = t.service !== 'generic';
    compare(path + '.delegation', business, !!t.delegation);
    compare(path + '.business', business, t.operation === 'business.read');
    if (!t.delegation) continue;
    const {target, from, to} = t.delegation;
    const nested = approved['generic__' + target];
    if (!nested || nested.operation !== 'row.get' || nested.resource !== t.resource)
      fail(path + '.delegation.target', 'must reference a registered single read of the same resource');
    for (const [schema, arg] of [[input, from], [nested?.sdk.inputSchema, to]]) {
      const p = schema?.properties[arg];
      if (p?.type !== 'string' || p.format !== 'uuid' || !schema.required?.includes(arg))
        fail(path + '.delegation.' + arg, 'required UUID expected');
    }
    compare(path + '.targetArguments', [to], Object.keys(nested?.sdk.inputSchema.properties ?? {}));
    const {audience, gatewayScope} = services[t.service];
    expectedRules[id] = {service: t.service, audience, tool: id, scope: gatewayScope, from, target};
  }
  compare('delegation.rules', expectedRules, index('delegation.rules', src.rules, r => r.tool));
  compare('delegation.settings.files', ['RULES=rules.json'], src.settings.files);
  compare('delegation.settings.writes', ['ENABLE_MRTR=false'], src.settings.literals.filter(s => s.startsWith('ENABLE_MRTR=')));
  compare('generic.defaults', {
    Extended: false, Crud: {Read: true, Write: false}, ExportCsv: true, RunSql: false,
    StorageBuckets: [], ReadOnlyFunctions: [], DirectorySubjects: [], AdminTools: false,
    OpsTools: false, Realtime: false
  }, src.defaults);
  compare('generic.env', {Features__Extended: 'true', Features__Crud__Write: 'false', Audit__Required: 'true'},
    Object.fromEntries(Object.entries(index('generic.env', src.env, e => e.name)).map(([k, e]) => [k, e.value])));

  const route = src.route;
  compare('gateway.path', '/mcp', route.path);
  compare('gateway.scopes', scopes, sorted(route.securityPolicy.oauth.protectedResourceMetadata.scopesSupported));
  const backends = index('gateway.backends', route.backendRefs, b => b.name);
  compare('gateway.backends', sorted(Object.keys(services)), sorted(Object.keys(backends)));
  const expectedAuth = {};
  for (const [service, {path, forwardHeaders, gatewayScope, requiredClaims}] of Object.entries(services)) {
    const backend = backends[service];
    if (backend) {
      const include = 'gateway.backends.' + service + '.toolSelector.include';
      membership(include, locals(service), backend.toolSelector.include);
      compare('gateway.backends.' + service, {
        name: service, group: 'gateway.envoyproxy.io', kind: 'Backend', path,
        forwardHeaders, toolSelector: {include: backend.toolSelector.include}
      }, backend);
    }
    const cel = Object.entries(requiredClaims).map(([k, v]) =>
      'request.auth.jwt.claims[' + JSON.stringify(k) + '] == ' + JSON.stringify(v)).join(' && ');
    for (const tool of members(service)) expectedAuth[external(tool)] = {
      action: 'Allow', source: {jwt: {scopes: [gatewayScope]}}, ...(cel ? {cel} : {})
    };
  }
  const {rules, ...defaults} = route.securityPolicy.authorization;
  compare('gateway.authorization', {defaultAction: 'Deny'}, defaults);
  const actualAuth = Object.create(null);
  for (const {target, ...policy} of rules) {
    if (!target?.tools?.length || Object.keys(target).length !== 1) {
      fail('gateway.authorization', 'invalid or empty target'); continue;
    }
    for (const tool of target.tools) {
      const id = tool.backend + '__' + tool.tool;
      compare('gateway.target.' + id, {backend: tool.backend, tool: tool.tool}, tool);
      if (Object.hasOwn(actualAuth, id)) fail('gateway.authorization.' + id, 'duplicate');
      actualAuth[id] = policy;
    }
  }
  compare('gateway.authorization.tools', expectedAuth, actualAuth);

  // The v1 profile still has a dedicated mTLS location. Do not treat a comment as an active route.
  const audit = [...src.audit.matchAll(/location\s+=\s+(\/internal\/[^\s{]+)\s*\{\s*if\s*\(\$ssl_client_s_dn\s*!=\s*"CN=([^"]+)"\)\s*\{\s*return 403;\s*\}/g)];
  compare('audit.locations', [[services.order.auditPath, 'order']], audit.map(m => m.slice(1)));
  const seeds = [...src.auditSeed.matchAll(/insert\s+into\s+mcp_private\.audit_workloads\s+values\s*\(\s*'([^']+)'\s*,\s*'([^']+)'\s*\)\s*;/gi)];
  compare('audit.seed', members('order').map(external), seeds.map(m => m[1] + '__' + m[2]));
  return errors.sort();
}
