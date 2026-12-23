"""Private TLS boundary for the Docker workloads on either side of the lab node."""
from cluster import apply, json, k, Path, yaml
from ipaddress import ip_address

space = 'mcp-boundary'
labels = {'app': 'relay'}
proxy = {'gateway.envoyproxy.io/owning-gateway-name':'aigw-run'}
traefik = {'app.kubernetes.io/name':'traefik'}

def selector(labels):
    return {'matchLabels':labels}

def peer(namespace, labels):
    return {'namespaceSelector':selector({'kubernetes.io/metadata.name':namespace}), 'podSelector':selector(labels)}

def port(number):
    return [{'protocol':'TCP','port':number}]

def policy(ns, name, target, **rules):
    return {'apiVersion':'networking.k8s.io/v1','kind':'NetworkPolicy','metadata':{'namespace':ns,'name':name},
            'spec':{'podSelector':selector(target),'policyTypes':[x.title() for x in rules],**rules}}

def install(data):
    backend = str(ip_address(data['backend']))
    adapter = str(ip_address(data['adapter']))
    if not all(ip_address(ip).is_private and not ip_address(ip).is_loopback for ip in [backend,adapter]):
        raise ValueError('lab bridge required')
    ip = json.loads(k('get','svc','traefik','-n','kube-system','-o','json'))['spec']['clusterIP']
    conf = Path('tests/p1/relay.conf').read_text().replace('TRAEFIK',ip).replace('BACKEND',backend)
    meta = {'namespace':space,'name':'relay'}
    # Never persist last-applied annotations, key material or command arguments on the host.
    k('create','-f','-',body=json.dumps({'apiVersion':'v1','kind':'Secret','metadata':meta,
        'immutable':True,'stringData':data['tls']}).encode())
    eg = 'envoy-gateway-system'
    allowed = peer('kube-system',traefik)
    svc = {'apiVersion':'v1','kind':'Service','metadata':meta,
           'spec':{'type':'NodePort','externalTrafficPolicy':'Local','selector':labels,
                   'ports':[{'port':8443,'nodePort':30443}]}}
    spec = {'automountServiceAccountToken':False,
            'volumes':[{'name':'keys','secret':{'secretName':'relay','defaultMode':256}},
                       {'name':'config','configMap':{'name':'relay'}}],
            'containers':[{'name':'relay','image':'nginx:1.30.9-alpine',
                'resources':{'requests':{'cpu':'20m','memory':'16Mi'},'limits':{'memory':'96Mi','cpu':'1'}},
                'securityContext':{'allowPrivilegeEscalation':False},
                'volumeMounts':[{'name':'keys','mountPath':'/keys','readOnly':True},
                                {'name':'config','mountPath':'/etc/nginx/conf.d','readOnly':True}]}]}
    internal = {'apiVersion':'v1','kind':'Service','metadata':{'namespace':space,'name':'backends'},
                'spec':{'selector':labels,'ports':[{'port':8181}]}}
    docs = [policy(space,'restricted',{},ingress=[
                {'from':[peer(eg,proxy)],'ports':port(8181)},
                {'from':[{'ipBlock':{'cidr':adapter+'/32'}}],'ports':port(8443)}],
                egress=[{'to':[allowed],'ports':port(8000)},
                        {'to':[{'ipBlock':{'cidr':backend+'/32'}}],'ports':port(4443)}]),
            policy(eg,'only-traefik',proxy,ingress=[{'from':[allowed],'ports':port(1975)}]),
            policy('kube-system','only-relay',traefik,ingress=[{'from':[peer(space,labels)],'ports':port(8000)}]),
            {'apiVersion':'v1','kind':'ConfigMap','metadata':meta,'data':{'default.conf':conf}},svc,internal,
            {'apiVersion':'apps/v1','kind':'Deployment','metadata':meta,'spec':{'selector':selector(labels),
                'template':{'metadata':{'labels':labels},'spec':spec}}}]
    apply(yaml.safe_dump_all(docs))
    k('rollout','status','deployment/relay','-n',space,'--timeout=75s')
    return json.loads(k('get','svc','backends','-n',space,'-o','json'))['spec']['clusterIP']

def verify():
    eg = 'envoy-gateway-system'
    pods = json.loads(k('get','pod','-n',eg,'-l','gateway.envoyproxy.io/owning-gateway-name=aigw-run','-o','json'))['items']
    assert pods, 'policy selector did not match proxy'
    relay = json.loads(k('get','pod','-n',space,'-l','app=relay','-o','json'))['items'][0]['status']['podIP']
    proxy_ip = next(p['status']['podIP'] for p in pods if 'deletionTimestamp' not in p['metadata'])
    # A regular pod in the proxy namespace must not be able to bypass either listener.
    k('run','negative','-n',eg,'--image=rancher/mirrored-library-busybox:1.38.0','--restart=Never','--','sleep','90')
    try:
        k('wait','-n',eg,'--for=condition=Ready','pod/negative','--timeout=45s')
        for host,number in [(relay,8181),(proxy_ip,1975)]:
            k('exec','-n',eg,'negative','--','sh','-c',f'! wget -T 2 -O /dev/null http://{host}:{number}/mcp 2>/tmp/result && ! grep -q "HTTP/" /tmp/result')
        print('PASS NetworkPolicy denies untrusted pod to relay and Envoy')
    finally:
        k('delete','pod','negative','-n',eg,'--grace-period=1','--wait=false')
