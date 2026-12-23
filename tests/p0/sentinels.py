"""Temporary non-MCP paths model unrelated Traefik routes, without importing real manifests."""
from cluster import verify_node, docker, lab, run, k, apply, yaml, json, sys, time

ns='envoy-gateway-system'
labels={'app':'sentinel'}
api='gateway.networking.k8s.io/v1'
def resource(version,kind,name,spec):
    return dict(apiVersion=version,kind=kind,metadata={'namespace':ns,'name':name},spec=spec)

def install():
    pod={'metadata':{'labels':labels},'spec':{'automountServiceAccountToken':False,'containers':[{
        'name':'probe','image':'rancher/mirrored-library-busybox:1.38.0',
        'command':['sh','-ec','for i in 1 2 3 4 5 6 7; do echo probe-$i > /tmp/path-$i; done; exec httpd -f -p 8080 -h /tmp']}]}}
    docs=[resource('apps/v1','Deployment','sentinel',{'selector':{'matchLabels':labels},'template':pod}),
          resource('v1','Service','sentinel',{'selector':labels,'ports':[{'port':8080}]})]
    for i in range(1,8):
        docs.append(resource(api,'HTTPRoute',f'sentinel-{i}',{'parentRefs':[{'name':'outer'}],
            'rules':[{'matches':[{'path':{'type':'Exact','value':f'/path-{i}'}}],
                      'backendRefs':[{'name':'sentinel','port':8080}]}]}))
    apply(yaml.safe_dump_all(docs))
    k('rollout','status','deployment/sentinel','-n',ns,'--timeout=90s')

def verify():
    routes=json.loads(k('get','httproute','-n',ns,'-o','json'))['items']
    names={d['metadata']['name'] for d in routes}
    if names!={'mcp-lab',*(f'sentinel-{i}' for i in range(1,8))}: raise RuntimeError('Unexpected outer routes')
    for route in routes:
        parent,=route['status']['parents']
        if parent['controllerName']!='traefik.io/gateway-controller': raise RuntimeError('Unexpected controller')
        if not {'Accepted','ResolvedRefs'} <= {c['type'] for c in parent['conditions'] if c['status']=='True'}:
            raise RuntimeError('Unresolved route')
    output=run(docker+['exec',lab,'sh','-ec',
        'for i in 1 2 3 4 5 6 7; do wget -T 3 -qO- "http://127.0.0.1:30080/path-$i"; done'])
    if output.splitlines()!=[f'probe-{i}' for i in range(1,8)]: raise RuntimeError('Wrong response')
    print('PASS Traefik owns 7 synthetic paths and MCP route, 7/7 response bodies')

verify_node()
if sys.argv[1]=='install':install()
if sys.argv[1]=='restart':
    for space,controller in [('envoy-ai-gateway-system','ai-gateway-controller'),
                             ('envoy-gateway-system','envoy-gateway'),('kube-system','traefik')]:
        k('rollout','restart','deployment/'+controller,'-n',space)
        print(k('rollout','status','deployment/'+controller,'-n',space,'--timeout=150s'),flush=True)
for i in range(12):
    try:
        verify()
        break
    except Exception:
        if i==11: raise
        time.sleep(2)
