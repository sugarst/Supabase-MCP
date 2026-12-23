"""Standard CRD upgrade drill on an independent Traefik node, before EG takes traffic."""
import subprocess as sp
from cluster import verify_node, apply, k, chart, root, json, sys

verify_node()
apply((root/'v1.5.1.yaml').read_text(encoding='utf8'))
apply(chart('traefik',root/'traefik.tgz','--namespace kube-system --set image.repository=rancher/mirrored-library-traefik,image.tag=3.7.19,providers.kubernetesGateway.enabled=true,providers.kubernetesIngress.enabled=false,providers.kubernetesCRD.enabled=false,gateway.enabled=false,gatewayClass.name=traefik-gateway,service.spec.type=NodePort,ports.web.nodePort=30080,ingressClass.enabled=false'))
print(k('rollout','status','deployment/traefik','-n','kube-system','--timeout=120s'))
# The comparison exercise uses synthetic routes only. No example resources are imported.
apply("""apiVersion: v1
kind: Namespace
metadata: {name: envoy-gateway-system}
---
apiVersion: gateway.networking.k8s.io/v1
kind: Gateway
metadata: {namespace: envoy-gateway-system, name: outer}
spec:
  gatewayClassName: traefik-gateway
  listeners:
    - {name: web, protocol: HTTP, port: 8000}
---
apiVersion: gateway.networking.k8s.io/v1
kind: HTTPRoute
metadata: {namespace: envoy-gateway-system, name: mcp-lab}
spec:
  parentRefs: [{name: outer}]
  rules:
    - matches: [{path: {type: Exact, value: /mcp}}]
      backendRefs: [{name: sentinel, port: 8080}]
""")

def probe(action):
    sp.run([sys.executable,'tests/p0/sentinels.py',action],check=True)
    routes=json.loads(k('get','httproute','-n','envoy-gateway-system','-o','json'))['items']
    return {r['metadata']['name']:(r['metadata']['uid'],r['spec']) for r in routes}

original=probe('install')
for version in ['v1.6.1','v1.6.3']:
    apply((root/(version+'.yaml')).read_text(encoding='utf8'))
    if probe('verify')!=original: raise RuntimeError('Route identity or configuration changed')
    print('PASS',version,'preserved all HTTPRoute UIDs and specs',flush=True)
