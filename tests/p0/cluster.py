"""Install and probe controllers only inside our disposable Docker Desktop node."""
import json, os, re, subprocess as sp, sys, time
from pathlib import Path

root = Path('artifacts/p0')
sys.path.insert(0, str(root / 'lib'))
import yaml

lab = os.environ['MCP_LAB']
if not re.fullmatch('mcp-p0-[a-f0-9]{8}', lab):
    raise ValueError('Invalid lab')
docker = ['docker', '--context', 'desktop-linux']
def run(cmd, body=None):
    return sp.check_output(cmd, input=body, timeout=180).decode()

def k(*args, body=None):
    return run(docker + ['exec','-i',lab,'kubectl',*args], body)

def apply(body):
    print(k('apply','--server-side','--field-manager=mcp-lab','-f','-',body=body.encode()).strip().splitlines()[-1],flush=True)

def chart(name, path, args=''):
    return run(['helm','template',name,str(path),'--kube-version','1.36.7',*args.split()])

def verify_node():
    info=json.loads(run(docker+['inspect',lab]))[0]
    if set(info['NetworkSettings']['Networks']) != {lab} or info['HostConfig']['PortBindings']:
        raise RuntimeError('Unexpected network or exposed ports')
    if any(m['Type']=='bind' for m in info['Mounts']):
        raise RuntimeError('Host mounts forbidden')
    if json.loads(k('version','-o','json'))['serverVersion']['gitVersion']!='v1.36.7+k3s1':
        raise RuntimeError('Incorrect server')
    k('wait','node/mcp-lab','--for=condition=Ready','--timeout=60s')

def install():
    apply((root/'v1.6.1.yaml').read_text(encoding='utf8'))
    apply((root/'envoy-gateway-crds.yaml').read_text(encoding='utf8'))
    ar=Path('artifacts/phase2')
    apply(chart('ar-crds',ar/'ai-gateway-crds-helm-v1.3.0.tgz','--include-crds'))
    apply(chart('traefik',root/'traefik.tgz','--namespace kube-system --set image.repository=rancher/mirrored-library-traefik,image.tag=3.7.19,providers.kubernetesGateway.enabled=true,providers.kubernetesIngress.enabled=false,providers.kubernetesCRD.enabled=false,gateway.enabled=false,gatewayClass.name=traefik-gateway,service.spec.type=NodePort,ports.web.nodePort=30080,ingressClass.enabled=false'))
    apply('apiVersion: v1\nkind: Namespace\nmetadata: {name: envoy-ai-gateway-system}')
    apply(chart('ai-gateway',ar/'ai-gateway-helm-v1.3.0.tgz','--namespace envoy-ai-gateway-system'))
    # Keep only EG's controller resources. The embedded Gateway API bundle must not own shared CRDs.
    manifest=(root/'install.yaml').read_text(encoding='utf8')
    resources=manifest[manifest.index('# Source: gateway-helm/templates/namespace.yaml'):]
    docs=[d for d in yaml.safe_load_all(resources) if d]
    assert all(d['kind']!='CustomResourceDefinition' for d in docs)
    config=next(d['data'] for d in docs if d['kind']=='ConfigMap' and d['metadata']['name']=='envoy-gateway-config')
    eg=yaml.safe_load(config['envoy-gateway.yaml'])
    eg['extensionApis']={'enableBackend':True,'enableEnvoyPatchPolicy':True}
    eg['extensionManager']={
        'hooks':{'xdsTranslator':{'translation':{x:{'includeAll':True} for x in ['listener','route','cluster','secret']},
            'post':['Translation','Cluster','Route']}},
        'service':{'fqdn':{'hostname':'ai-gateway-controller.envoy-ai-gateway-system.svc.cluster.local','port':1063}}}
    config['envoy-gateway.yaml']=yaml.safe_dump(eg)
    apply(yaml.safe_dump_all(docs))
    for ns, name in [('kube-system','traefik'),('envoy-ai-gateway-system','ai-gateway-controller'),('envoy-gateway-system','envoy-gateway')]:
        print(k('rollout','status','deployment/'+name,'-n',ns,'--timeout=145s'),flush=True)

if __name__=='__main__':
    verify_node()
    if sys.argv[1]=='install': install()
    elif sys.argv[1]=='upgrade': apply((root/'v1.6.3.yaml').read_text(encoding='utf8'))
    else: raise ValueError('unknown action')
