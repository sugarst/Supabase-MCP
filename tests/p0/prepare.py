"""Fetch pinned public artifacts. Do not use the local kubeconfig or Helm release store."""
from concurrent.futures import ThreadPoolExecutor
from hashlib import file_digest
import json
from pathlib import Path
import subprocess
import tarfile

out = Path('artifacts/p0')
out.mkdir(parents=True, exist_ok=True)
ar = Path('artifacts/phase2')
ar.mkdir(parents=True, exist_ok=True)
gh = 'https://github.com/'
k3s = gh + 'k3s-io/k3s/releases/download/v1.36.7%2Bk3s1/'
eg = gh + 'envoyproxy/gateway/releases/download/v1.10.0/'
api = gh + 'kubernetes-sigs/gateway-api/releases/download/'
router = gh + 'theagentrouter/agent-router/releases/download/v1.3.0/'
files = {
    'k3s': (k3s+'k3s','4fb5ac92de0e3a374e84120d2b4b593aa70e2b48a15a5f75fe5b609bf056122f'),
    'k3s-airgap-images-amd64.tar.zst': (k3s+'k3s-airgap-images-amd64.tar.zst','c7b8304be598b57acfe2a992b84e0e51c683ce17f0a609d694405d202689d4a0'),
    'traefik.tgz': ('https://traefik.github.io/charts/traefik/traefik-43.3.0.tgz','a63ec2d7ab0668a5b1b40271e7e9cf33ff873ab67f3f32f708ccf1165cf84ef0'),
    'envoy-gateway-crds.yaml': (eg+'envoy-gateway-crds.yaml','c3cdee42c9224968d2d3174da16cdb3260711b15355be651fe7b25031e4006b5'),
    'install.yaml': (eg+'install.yaml','f87f4d59b983aa760da52a2a0002c612028106fe69beefdf3d30cfb03905944e'),
    'v1.5.1.yaml': (api+'v1.5.1/standard-install.yaml','751002b3b91a87f7ae3bd2517c79a47a8d7ed6702901808a1cf9bd97d284f9b8'),
    'v1.6.1.yaml': (api+'v1.6.1/standard-install.yaml','24d931f22abd8e40c973264319ead7cfa09d0fb7716b7ab1ee2ff174cb063a73'),
    'v1.6.3.yaml': (api+'v1.6.3/standard-install.yaml','356c2b8e286a964dc20995435659ad1095386329974793af10bbfe3eff977fe5'),
    'ai-gateway-helm-v1.3.0.tgz': (router+'ai-gateway-helm-v1.3.0.tgz','9d6eb13de016ca51b4dd924ee9802ea64c278ebf7354823f6ff6e9789aa061aa'),
    'ai-gateway-crds-helm-v1.3.0.tgz': (router+'ai-gateway-crds-helm-v1.3.0.tgz','e8d185bb732a179e6ba6e9e61cd9c5cae766d7ea828b7c330785ec3b113a5951')
}
images = {
    'ai-gateway-controller:v1.3.0': '6ca2e7a1e7e07c14fa3ec2e87bb24b385e87e4a589e56ae3a94e18e6ec7c7c55',
    'ai-gateway-extproc:v1.3.0': 'd87808ca2ab017cd840057bb20f18d7f80ccb9960747a153fcf6f9ee6941bc6f',
    'gateway:v1.10.0': '0c25582d1cf22e7b3fcd303de9302cce20c98ed4e298da9dea84ad9fa7d319c5',
    'envoy:distroless-v1.40.2': '16e0d4dac937ffa34103aa6ba1013dc2030b9de2a249273c8d23c7c5c2989664'
}

def fetch(path, url, digest):
    def valid():
        if not path.exists(): return False
        with path.open('rb') as f: return file_digest(f,'sha256').hexdigest()==digest
    if not valid():
        subprocess.run(['curl.exe','-fsSL','--retry','3','--max-time','300','--proto','=https',
                        url,'-o',str(path)],check=True)
    if not valid(): raise ValueError('Digest mismatch for '+path.name)
    return path

def image(ref):
    name, tag = ref.split(':')
    base='https://mirror.gcr.io/v2/envoyproxy/'+name+'/'
    def blob(digest,kind='blobs'):
        return fetch(out/'blobs/sha256'/digest,base+kind+'/sha256:'+digest,digest)
    sha=images[ref]
    manifest=blob(sha,'manifests')
    spec=json.loads(manifest.read_bytes())
    layers=[manifest]+[blob(i['digest'].split(':')[1]) for i in [spec['config'],*spec['layers']]]
    index=out/(name+'.json')
    index.write_text(json.dumps({'schemaVersion':2,'manifests':[{
        'mediaType':spec['mediaType'],'size':manifest.stat().st_size,'digest':'sha256:'+sha,
        'platform':{'architecture':'amd64','os':'linux'},
        'annotations':{'io.containerd.image.name':'docker.io/envoyproxy/'+ref,'org.opencontainers.image.ref.name':tag}}]}))
    with tarfile.open(out/(name+'.tar'),'w') as tar:
        tar.add(index,arcname='index.json')
        tar.add(out/'oci-layout',arcname='oci-layout')
        for path in layers: tar.add(path,arcname=path.relative_to(out).as_posix())

if __name__=='__main__':
    (out/'blobs/sha256').mkdir(parents=True,exist_ok=True)
    (out/'oci-layout').write_text('{"imageLayoutVersion":"1.0.0"}')
    with ThreadPoolExecutor(5) as pool:
        list(pool.map(lambda f: fetch((ar if f.startswith('ai-gateway') else out)/f,*files[f]),files))
    # Images can share content-addressed layers. Only one writer per blob.
    for ref in images: image(ref)
    print('Verified lab distribution, charts, CRDs, OCI manifests and layers')
