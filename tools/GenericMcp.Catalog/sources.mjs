import {readFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {parseAllDocuments, parseDocument} from 'yaml';
import {clientPolicy} from '../workbuddy/relay.mjs';

const root = resolve(import.meta.dirname, '../..');
const read = path => readFileSync(resolve(root, path), 'utf8');
export const output = resolve(process.env.MCP_CATALOG_OUTPUT || resolve(root, 'artifacts/catalog'));

function decode(doc, path) {
  if (doc.errors.length || doc.warnings.length) {
    throw new Error(path + ': ' + [...doc.errors, ...doc.warnings].map(e => e.message).join('\n'));
  }
  return doc.toJS({maxAliasCount: 32});
}

// JSON.parse alone would silently accept a repeated key. Also validate the JSON syntax.
export function strictJson(text, path) {
  const value = JSON.parse(text);
  decode(parseDocument(text, {schema: 'json', uniqueKeys: true}), path);
  return value;
}

function manifest(file, kind) {
  const path = 'deploy/k3s/phase2/' + file;
  const resources = parseAllDocuments(read(path)).map(doc => decode(doc, path)).filter(d => d.kind === kind);
  if (resources.length !== 1) throw new Error(path + ': expected exactly one ' + kind);
  return resources[0];
}

export function loadSources(building = false) {
  const phase = 'deploy/k3s/phase2/';
  const deployment = manifest('generic.yaml', 'Deployment');
  const containers = deployment.spec.template.spec.containers.filter(c => c.name === 'generic');
  if (containers.length !== 1) throw new Error('generic.yaml: expected one generic container');
  const env = containers[0].env.filter(e => e.name.startsWith('Features__') || e.name === 'Audit__Required');
  const settings = manifest('kustomization.yaml', 'Kustomization').configMapGenerator
    .filter(c => c.name === 'delegation-settings');
  if (settings.length !== 1) throw new Error('Missing or duplicate delegation-settings');
  const starter = read('tools/workbuddy/Start-WorkBuddy.ps1');
  if (!starter.includes("$scope = $policy.scopes -join ' '") || !/^\s*\$query\['scope'\]\s*=\s*\$scope\s*$/mi.test(starter))
    throw new Error('WorkBuddy: missing policy scope binding');
  const registry = strictJson(read('catalog/phase2-readonly.json'), 'registry');
  const client = building ? {
    tools:registry.tools.map(t=>t.publicName),
    scopes:['openid', ...Object.values(registry.services).map(s=>s.gatewayScope).filter(s=>s!==registry.entryScope)]
  } : clientPolicy();
  const snapshot = name => JSON.parse(readFileSync(resolve(output, name + '.json'), 'utf8'));
  return {
    registry,
    frozenDigest: read('catalog/phase2-readonly.sha256').trim(),
    schema: strictJson(read('catalog/registry.schema.json'), 'schema'),
    sdk: {generic: snapshot('generic'), order: snapshot('order')},
    extended: snapshot('generic-extended'), reads: snapshot('delegation'),
    route: manifest('route.yaml', 'MCPRoute').spec,
    rules: strictJson(read(phase + 'rules.json'), 'rules.json'),
    env, settings: settings[0],
    defaults: strictJson(read('src/GenericMcp.Host/appsettings.json'), 'appsettings.json').Features,
    audit: read(phase + 'generic.conf').replace(/#.*$/gm, ''),
    auditSeed: read('docs/migrations/018_workload_audit.sql').replace(/--.*$/gm, ''),
    relay: client.tools, requestedScopes: client.scopes
  };
}
