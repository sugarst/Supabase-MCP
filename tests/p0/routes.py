"""Bind both controllers to independent GatewayClasses. No host kubectl."""
from cluster import apply, verify_node, k, json, yaml, time, Path, sys
import ipaddress

ns = 'envoy-gateway-system'
api='gateway.networking.k8s.io/v1'
def obj(kind, name, spec, namespace='default'):
    return {'apiVersion':api,'kind':kind,'metadata':{'name':name,'namespace':namespace},'spec':spec}

def send(docs):
    apply(yaml.safe_dump_all(docs))

def setup(data):
    docs=list(yaml.safe_load_all(Path('tests/phase2/route.yaml').read_text(encoding='utf8')))
    for d in docs:
        if d['kind']=='Backend':
            ip=ipaddress.ip_address(data[d['metadata']['name']])
            if not ip.is_private or ip.is_loopback: raise ValueError('non-lab backend')
            d['spec']['endpoints']=[{'ip':{'address':str(ip),'port':8080}}]
        if d['kind']=='ConfigMap':
            d['data']['jwks']=json.dumps(data['keys'],separators=(',',':'))
        if d['kind']=='MCPRoute':
            oauth=d['spec']['securityPolicy']['oauth']
            oauth['issuer']='https://api/realms/mcp'
        if d['kind']=='EnvoyProxy':
            d['spec']={'provider':{'type':'Kubernetes','kubernetes':{
                'envoyService':{'type':'ClusterIP'},
                'envoyDeployment':{'container':{'image':'docker.io/envoyproxy/envoy:distroless-v1.40.2'}}}}}
    send(docs[1:]+docs[:1])
    send([obj('Gateway','outer',{'gatewayClassName':'traefik-gateway','listeners':[{
        'name':'web','protocol':'HTTP','port':8000,'allowedRoutes':{'namespaces':{'from':'Same'}}}]},ns)])
    for _ in range(45):
        services=json.loads(k('get','svc','-n',ns,'-o','json'))['items']
        svc=next((s for s in services if s['metadata']['name'].startswith('envoy-default-aigw-run-')),None)
        if svc: break
        time.sleep(1)
    else: raise RuntimeError('EG service missing')
    send([obj('HTTPRoute','mcp-lab',{'parentRefs':[{'name':'outer'}],
        'rules':[{'matches':[{'path':{'type':'Exact','value':'/mcp'}}],
        'backendRefs':[{'name':svc['metadata']['name'],'port':1975}]}]},ns)])

def verify():
    print('Gateway API', json.loads(k('get','crd','gateways.gateway.networking.k8s.io','-o','json'))['metadata']['annotations']['gateway.networking.k8s.io/bundle-version'])
    for name in ('traefik-gateway','aigw-run'):
        k('wait','gatewayclass/'+name,'--for=condition=Accepted','--timeout=60s')
    for name,space in [('outer',ns),('aigw-run','default')]:
        k('wait','gateway/'+name,'-n',space,'--for=condition=Programmed','--timeout=125s')
    # Programmed can be set by the initial 2-container revision before the
    # mutating webhook has finished rolling out the MCP extproc revision.
    for attempt in range(45):
        deployments=json.loads(k('get','deployments','-n',ns,'-o','json'))['items']
        proxy=next((d for d in deployments if d['metadata']['name'].startswith('envoy-default-aigw-run-')),None)
        pods=json.loads(k('get','pods','-n',ns,'-o','json'))['items']
        ready=any(p['metadata']['name'].startswith('envoy-default-aigw-run-')
            and 'deletionTimestamp' not in p['metadata']
            and any('ai-gateway-extproc:' in c['image'] and c.get('ready')
                for c in p['status'].get('initContainerStatuses',[])+p['status'].get('containerStatuses',[]))
            for p in pods)
        if proxy and ready:
            print(k('rollout','status','deployment/'+proxy['metadata']['name'],'-n',ns,'--timeout=100s'))
            break
        time.sleep(1)
    else: raise RuntimeError('Missing MCP processor')
    for name,space in [('httproute/mcp-lab',ns),('mcproute/phase2','default')]:
        doc=json.loads(k('get',name,'-n',space,'-o','json'))
        status=doc['status']
        if 'parents' in status:
            parent,=status['parents']
            if parent['controllerName']!='traefik.io/gateway-controller': raise ValueError('route ownership')
            needed={'Accepted','ResolvedRefs'}
            conditions=parent['conditions']
        else:
            needed={'Accepted'}
            conditions=status['conditions']
        if not needed.issubset({c['type'] for c in conditions if c['status']=='True'}): raise ValueError(name)
        print(name, 'OK')
    print(k('get','gateway','-A'))


verify_node()
if sys.argv[1]=='setup':setup(json.load(sys.stdin))
else: verify()
