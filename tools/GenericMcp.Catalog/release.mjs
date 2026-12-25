import {createHash} from 'node:crypto';
import {readFileSync, readdirSync, mkdirSync, writeFileSync} from 'node:fs';
import {resolve} from 'node:path';
import {parseAllDocuments, stringify} from 'yaml';
import {verify} from './verify.mjs';

export const destination = resolve(import.meta.dirname, '../../catalog/releases/phase2-readonly-v1');
const json = value => JSON.stringify(value, null, 2) + '\n';
const yaml = docs => docs.map(d => stringify(d, {lineWidth:0, aliasDuplicateObjects:false})).join('---\n');
const hash = text => createHash('sha256').update(text).digest('hex');
const byName = (a,b) => a.publicName < b.publicName ? -1 : a.publicName > b.publicName ? 1 : 0;
const check = (condition, message) => { if (!condition) throw new Error(message); };

export function routeAndProxy(services, tools, scopes) {
  // Only reuse the common router infrastructure. No service endpoints or policies are copied.
  const docs = parseAllDocuments(readFileSync(resolve(import.meta.dirname, '../../deploy/k3s/phase2/route.yaml'), 'utf8'))
    .map(doc => { check(!doc.errors.length, 'invalid router infrastructure'); return doc.toJS(); });
  const infra = docs.filter(d => ['ConfigMap','GatewayClass','Gateway','EnvoyProxy'].includes(d.kind));
  const oauth = docs.find(d => d.kind === 'MCPRoute').spec.securityPolicy.oauth;
  check(oauth.issuer==='https://id.example.invalid/realms/mcp' && oauth.audiences.length===1 &&
    oauth.audiences[0]==='https://mcp.example.invalid/mcp' && oauth.protectedResourceMetadata.resource===oauth.audiences[0] &&
    infra.find(d=>d.kind==='ConfigMap')?.data?.jwks==='__PUBLIC_JWKS__','unexpected OAuth template');
  oauth.protectedResourceMetadata.scopesSupported = scopes;
  const authorization = {defaultAction:'Deny', rules:[]};
  const backendRefs = [], backends = [], pools = [], listeners = [];
  for (const name of Object.keys(services).sort()) {
    const {path,forwardHeaders,gatewayScope,requiredClaims} = services[name];
    const local = tools.filter(t => t.service === name).map(t => t.sdk.name);
    const port = 1980 + backends.length;
    const peer = name === 'generic' ? 'delegation' : name;
    check(local.length && path === (name === 'generic' ? '/generic' : '/mcp'), 'invalid backend');
    const expected = name === 'generic' ? {name:'X-Generic-Grant'} :
      {name:'X-' + name[0].toUpperCase()+name.slice(1)+'-Token',backendHeader:'Authorization'};
    check(forwardHeaders.length === 1 && forwardHeaders[0].name === expected.name &&
      forwardHeaders[0].backendHeader === expected.backendHeader,'unexpected credential forwarding');
    backendRefs.push({name, group:'gateway.envoyproxy.io', kind:'Backend',path,forwardHeaders,toolSelector:{include:local}});
    const cel = Object.entries(requiredClaims).sort().map(([k,v]) =>
      'request.auth.jwt.claims['+JSON.stringify(k)+'] == '+JSON.stringify(v)).join(' && ');
    authorization.rules.push({action:'Allow',source:{jwt:{scopes:[gatewayScope]}},
      target:{tools:local.map(tool => ({backend:name,tool}))},...(cel ? {cel} : {})});
    backends.push({apiVersion:'gateway.envoyproxy.io/v1alpha1',kind:'Backend',metadata:{name,namespace:'default'},
      spec:{endpoints:[{ip:{address:'127.0.0.1',port}}]}});
    pools.push('upstream '+peer+'_pool {\n server '+peer+':'+(name==='generic'?8080:8443)+
      ';\n keepalive 16;\n keepalive_timeout 30s;\n keepalive_time 2m;\n}\n');
    listeners.push('server {\n listen 127.0.0.1:'+port+';\n location = '+path+
      ' {\n   proxy_ssl_name '+peer+';\n   proxy_pass https://'+peer+'_pool;\n }\n}\n');
  }
  const route = {apiVersion:'aigateway.envoyproxy.io/v1beta1',kind:'MCPRoute',metadata:{name:'phase2',namespace:'default'},
    spec:{parentRefs:[{name:'aigw-run',group:'gateway.networking.k8s.io',kind:'Gateway'}],
      path:'/mcp',backendRefs,securityPolicy:{oauth,authorization}}};
  const edge = [
    'server {',' listen 8099;',' location = /ready {','   proxy_pass http://127.0.0.1:1975/mcp;',
    '   proxy_intercept_errors on;','   error_page 401 405 = @listening;',' }',' location @listening { return 204;',' }','}',
    'server {',' listen 8443 ssl;',' ssl_verify_client on;',
    ' if ($ssl_client_s_dn != "CN=delegation") { return 403; }',
    ' location = /mcp {proxy_pass http://127.0.0.1:1975;}','}',''
  ].join('\n');
  // Preserve the literal JSON string after the environment replaces the public JWKS placeholder.
  const router = yaml([route,...backends,...infra]).replace('jwks: __PUBLIC_JWKS__', "jwks: '__PUBLIC_JWKS__'");
  return {'route.yaml':router,'gateway.conf':pools.join('')+edge+listeners.join('')};
}

export function policies(business) {
  const pod = app => ({podSelector:{matchLabels:{app}}});
  const dns = {to:[{namespaceSelector:{matchLabels:{'kubernetes.io/metadata.name':'kube-system'}},
    podSelector:{matchLabels:{'k8s-app':'kube-dns'}}}],ports:['UDP','TCP'].map(protocol=>({port:53,protocol}))};
  const names = ['delegation','gateway','generic',...business];
  const items = new Map(names.map(name=>[name,{apiVersion:'networking.k8s.io/v1',kind:'NetworkPolicy',metadata:{name},
    spec:{...pod(name),policyTypes:['Ingress','Egress'],ingress:[],egress:[dns]}}]));
  function allow(from,to,port) {
    items.get(to).spec.ingress.push({from:[pod(from)],ports:[{port}]});
    items.get(from)?.spec.egress.push({to:[pod(to)],ports:[{port}]});
  }
  allow('entry','delegation',8081);
  allow('gateway','delegation',8080);
  allow('delegation','gateway',8443);
  allow('delegation','generic',8443);
  allow('delegation','generic',8445);
  for (const name of business) {
    allow('gateway',name,8443);
    allow(name,'delegation',8080);
    allow(name,'generic',8444);
    allow(name,name,8444);
  }
  return yaml([...items.values()]);
}

export function shadowOverlay(files) {
  const deployment = (name,settings,additional=[]) => {
    const volume = 'catalog-'+name;
    const container = {name,env:[...Object.entries(settings).map(([name,value])=>({name,value})),...additional],
      volumeMounts:[{name:volume,mountPath:'/catalog',readOnly:true}]};
    return {patch:stringify({apiVersion:'apps/v1',kind:'Deployment',metadata:{name},
      spec:{template:{spec:{containers:[container],volumes:[{name:volume,configMap:{name:volume}}]}}}})};
  };
  const dataPort = {name:'https-catalog',port:8445,targetPort:8445};
  return yaml([{apiVersion:'kustomize.config.k8s.io/v1beta1',kind:'Kustomization',
    resources:['../../../deploy/k3s/phase2'],
    configMapGenerator:[
      {name:'catalog-generic',files:['generic.json']},{name:'catalog-delegation',files:['delegation.json']},
      {name:'routes',behavior:'merge',files:['route.yaml']},
      {name:'gateway-edge',behavior:'merge',files:['locations.conf=gateway.conf']}
    ],
    patches:[
      {path:'policies.yaml'},
      {patch:stringify({apiVersion:'v1',kind:'Service',metadata:{name:'generic'},spec:{ports:[dataPort]}})},
      deployment('delegation',{CATALOG_MODE:'shadow',CATALOG_FILE:'/catalog/delegation.json',
        CATALOG_SHA256:hash(files['delegation.json']),CAPABILITIES:'https://generic:8445/internal/capabilities'}),
      deployment('generic',{Catalog__File:'/catalog/generic.json',Catalog__Sha256:hash(files['generic.json']),
        Catalog__CapabilitiesPort:'8445',Catalog__DelegatedOnly:'false',Catalog__ComparisonOnly:'true',
        Kestrel__Endpoints__Mcp__Url:'http://127.0.0.1:8180',
        Kestrel__Endpoints__Audit__Url:'https://127.0.0.1:8082',
        Kestrel__Endpoints__Capabilities__Url:'https://0.0.0.0:8445',
        Kestrel__Endpoints__Capabilities__ClientCertificateMode:'RequireCertificate'},
        [{name:'Catalog__DelegationCertificateSha256',valueFrom:{configMapKeyRef:{
          name:'catalog-verification',key:'delegationCertificateSha256'}}}])
    ]}]);
}

// Compile only the reviewed v1 read profile. The independent SDK evidence is mandatory even on write.
export function compile(src) {
  const problems = verify(src);
  check(!problems.length, problems.join('\n'));
  const {profile:releaseId,entryScope,services} = src.registry;
  const tools = [...src.registry.tools].sort(byName);
  const business = Object.keys(services).filter(s=>s!=='generic').sort();
  // The frozen v1 template has a single credential slot. Multi-service profiles use explicit references.
  check(business.length===1, 'v1 requires exactly one workload');
  check(entryScope==='generic.read' && !Object.keys(services.generic.requiredClaims).length, 'unsupported entry');
  const scopes = [...new Set(Object.values(services).map(s=>s.gatewayScope))].sort();
  const direct = [], rules = [], tables = {};
  const columns = tools.find(t => t.publicName==='generic__describe_table').sample.result;
  for (const t of tools) {
    const {service,publicName,resource,operation,sdk,delegation:d} = t;
    const cfg = services[service];
    if (d) {
      check(cfg.audience===service+'-mcp' && cfg.gatewayScope.startsWith(service+'.') &&
        cfg.requiredClaims.pilot==='enabled' && Object.keys(cfg.requiredClaims).length===1,
        'unsupported exchange policy');
      rules.push({service,audience:cfg.audience,tool:publicName,scope:cfg.gatewayScope,from:d.from,
        target:d.target,to:d.to,workloadKeyRef:'WORKLOAD_KEY'});
      continue;
    }
    const key = operation==='row.get' ? sdk.inputSchema.required[0] : undefined;
    direct.push({tool:publicName,resource,operation,scopes:[entryScope],...(key ? {key} : {})});
    if (operation==='metadata') continue;
    check(resource==='public.'+columns.Name && columns.Schema==='public','missing approved projection');
    const table = tables[columns.Name] ??= {columns:columns.Columns.map(c=>c.Name),
      metadataScopes:['role:authenticated'],operations:{}};
    check(!table.operations[operation], 'duplicate operation');
    table.operations[operation]=['role:authenticated'];
  }
  const policy = {releaseId,entryScope,direct,rules};
  const files = {
    'delegation.json':json(policy),
    'generic.json':json({releaseId,tables,views:{}}),
    'workbuddy.json':json({releaseId,scopes:['openid',...scopes.filter(s=>s!==entryScope)],
      tools:tools.map(t=>t.publicName),retryOnSession404:tools.filter(t=>t.retryOnSession404).map(t=>t.publicName)}),
    'identity-plan.json':json({releaseId,client:'desktop',defaultScopes:[entryScope],
      optionalScopes:scopes.filter(s=>s!==entryScope),resource:src.route.securityPolicy.oauth.audiences,
      exchangeOnly:business.map(s=>({audience:services[s].audience,scope:services[s].gatewayScope,
        requiredClaims:services[s].requiredClaims}))}),
    ...routeAndProxy(services,tools,scopes),
    'policies.yaml':policies(business)
  };
  files['kustomization.yaml'] = shadowOverlay(files);
  files['manifest.json'] = json({releaseId,registrySha256:src.frozenDigest,
    sha256:Object.fromEntries(Object.entries(files).map(([name,value])=>[name,hash(value)]))});
  return files;
}

export function differences(files, dir=destination) {
  const actual = new Set(readdirSync(dir));
  const errors = [];
  for (const [name,value] of Object.entries(files)) {
    if (!actual.delete(name) || readFileSync(resolve(dir,name),'utf8')!==value) errors.push('release.'+name+': missing or changed');
  }
  for (const name of actual) errors.push('release.'+name+': unexpected');
  return errors;
}

export function writeCandidate(files) {
  mkdirSync(destination,{recursive:true});
  for (const [name,content] of Object.entries(files)) writeFileSync(resolve(destination,name),content);
}
