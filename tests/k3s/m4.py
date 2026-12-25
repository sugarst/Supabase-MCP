"""M4 discovery on an isolated namespace. Reuse pinned images and overlay one verified publish."""
import argparse
import base64
import copy
import json
import time
from pathlib import Path

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import rsa
import yaml

import lab
import m0
import m1
import m2
import m3

OUT = Path("artifacts/m4")
RESOURCE = m3.ORIGIN + "/mcp"
INTERNAL = "https://gateway.internal/mcp"
SIGNER = "https://delegation.internal"


def realm(config):
    m3.realm(config)
    for client in config["clients"]:
        for mapper in client.get("protocolMappers", []):
            settings = mapper["config"]
            if settings.get("included.custom.audience") == "https://gateway.test/mcp":
                settings["included.custom.audience"] = RESOURCE
    native = copy.deepcopy(config["clients"][0])
    native.update(clientId="mcp-native", redirectUris=["http://127.0.0.1:18763/callback"],
                  defaultClientScopes=[], optionalClientScopes=["generic.read", "order.check"])
    native["attributes"]["access.token.lifespan"] = "40"
    config["clients"].append(native)


def configure(items, *, immutable=False, reuse_signer=False):
    assert lab.ns.startswith("mcp-verify-m4-")
    m3.configure(items)
    if immutable:
        app, = [c for o in items if o["kind"] == "Deployment"
                for c in o["spec"]["template"]["spec"]["containers"] if c["name"] == "delegation"]
    else:
        app = m1.overlay(items)
    if reuse_signer:
        private = serialization.load_pem_private_key(
            lab.read_secret("internal-signing")["GATEWAY_SIGNING_PEM"].encode(), password=None)
    else:
        private = rsa.generate_private_key(public_exponent=65537, key_size=3072)
        lab.secret("internal-signing", {"GATEWAY_SIGNING_PEM": private.private_bytes(
            serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()).decode()})
    app["envFrom"].append(dict(secretRef=dict(name="internal-signing")))
    settings = dict(OAUTH_DISCOVERY_ENABLED="true", OAUTH_ADDITIONAL_CLIENTS="mcp-native",
                    GATEWAY_TOKEN_ISSUER=SIGNER, GATEWAY_TOKEN_AUDIENCE=INTERNAL, GATEWAY_SIGNING_KID="lab-1")
    for entry in app["env"]:
        if entry["name"] == "PAT_ENVIRONMENT":
            entry["value"] = "m4-isolated"
    app["env"].extend(dict(name=k, value=v) for k, v in settings.items())
    n = private.public_key().public_numbers().n
    public = dict(kty="RSA", use="sig", alg="RS256", kid="lab-1", e="AQAB",
                  n=base64.urlsafe_b64encode(n.to_bytes(384, "big")).decode().rstrip("="))
    data, = [obj["data"] for obj in items if obj["kind"] == "ConfigMap" and "route.yaml" in obj["data"]]
    route = data["route.yaml"]
    assert route.count(m0.ISSUER) == 1 and route.count("https://gateway.test/mcp") == 2
    docs = list(yaml.safe_load_all(route.replace(m0.ISSUER, SIGNER).replace("https://gateway.test/mcp", INTERNAL)))
    jwks, = [o["data"] for o in docs if o and o["kind"] == "ConfigMap" and "jwks" in o["data"]]
    jwks["jwks"] = json.dumps({"keys": [public]})
    data["route.yaml"] = yaml.safe_dump_all(docs, sort_keys=False, width=100000)


def client_source():
    def read(file):
        return Path(file).read_text(encoding="utf-8")
    shared = read("tests/k3s/client.mjs").split("for (const u of input.users)")[0]
    helpers = read("tests/k3s/m0-client.mjs").split("async function execute()")[0]
    native = read("tools/workbuddy/native.mjs").split("export async function nativeLogin", 1)[1]
    return (shared + helpers + read("tools/workbuddy/oauth.mjs") + "export async function nativeLogin" +
            native + read("tests/k3s/m4-client.mjs"))


def verify(*, immutable=False):
    assert lab.ns.startswith("mcp-verify-m4-")
    evidence = OUT / "native.json"
    evidence.write_text('{"status":"pending"}')
    images = m0.runtime_images(m0.IMAGES | {"inventory"} if immutable else None)
    digest = images["delegation"] if immutable else m1.assembly_digest()
    gateway_trust()
    m2.replicas(digest, immutable=immutable)
    quiet = int(lab.sql("""select greatest(0,ceil(62-extract(epoch from
        (clock_timestamp()-max(received_at)))))::integer from mcp_private.audit_events"""))
    assert 0 <= quiet <= 62
    if quiet:
        time.sleep(quiet)
    result = json.loads(lab.node(client_source(), dict(password=lab.read_secret("bootstrap")["admin"], orders=m0.orders())))
    assert "failed" not in result, (result.get("failed"), result.get("line"))
    m0.check_audit(result.pop("traces"), 4)
    assert result == dict(anonymous=401, restricted=7, insufficientScope=403, full=8, expired=401, renewed=200,
                          sessionEnded=403, loggedOut=401, rls=True, cancelled=True)
    print("PASS M4 OAuth", result)
    result.update(namespace=lab.ns, runtimeImages=images, assemblySha256=None if immutable else digest, businessTraces=4)
    evidence.write_text(json.dumps(result, indent=2), encoding="utf-8")


def gateway_trust():
    # Kustomize appends the content hash. Follow the actual Pod volume, not the generator's base name.
    deployment = json.loads(lab.k("get", "deployment", "gateway", "-o", "json"))
    pod = deployment["spec"]["template"]["spec"]
    mount, = [m["name"] for c in pod["containers"] if c["name"] == "gateway"
              for m in c["volumeMounts"] if m["mountPath"] == "/config"]
    name, = [v["configMap"]["name"] for v in pod["volumes"] if v["name"] == mount]
    config = json.loads(lab.k("get", "configmap", name, "-o", "json"))["data"]["route.yaml"]
    docs = list(yaml.safe_load_all(config))
    auth, = [d["spec"]["securityPolicy"]["oauth"] for d in docs if d and d["kind"] == "MCPRoute"]
    assert auth["issuer"] == SIGNER and auth["audiences"] == [INTERNAL]
    assert auth["protectedResourceMetadata"]["resource"] == INTERNAL
    name = auth["jwks"]["localJWKS"]["valueRef"]["name"]
    keys, = [json.loads(d["data"]["jwks"])["keys"] for d in docs
             if d and d["kind"] == "ConfigMap" and d["metadata"]["name"] == name]
    key, = keys
    assert set(key) == {"alg", "kid", "kty", "use", "n", "e"}
    assert key["kid"] == "lab-1" and key["alg"] == "RS256" and key["use"] == "sig"
    assert m0.ISSUER not in config and RESOURCE not in config
    return key["n"]


def rollback():
    # Discovery can stop while the router still trusts only internal tokens.
    assert lab.ns.startswith("mcp-verify-m4-")
    before = gateway_trust()
    images = m0.runtime_images()
    script = client_source().split("async function authorize(login)")[0] + """
    requireOk((await request(base+'/.well-known/oauth-protected-resource/mcp')).status === 404, 'disabled');
    const owner = {token:(await login(desktop,'employee-a','order.check')).access_token};
    await start(owner,userA);
    requireOk((await rpc(owner,'tools/list')).tools.length===8,'oauth-directory');
    requireOk((await tool(owner,'generic__count_orders',{})).count===1,'oauth-rls');
    requireOk((await send(owner,'/session',undefined,'DELETE')).status===204,'oauth-close');
    console.log('verified');
    """

    def switch(value):
        lab.k("set", "env", "deploy/delegation", "-c", "delegation", "OAUTH_DISCOVERY_ENABLED=" + value)
        lab.k("rollout", "status", "deploy/delegation", "--timeout=90s")
        m2.replicas(m1.assembly_digest())
        assert m0.runtime_images() == images and gateway_trust() == before

    try:
        switch("false")
        assert lab.node(script, dict(password=lab.read_secret("bootstrap")["admin"], orders=m0.orders())) == "verified"
    finally:
        switch("true")
    assert lab.node("console.log((await fetch('https://delegation:8081/.well-known/oauth-protected-resource/mcp')).status)") == "200"
    result = dict(namespace=lab.ns, discovery=[404, 200], oauthTools=8, gatewayTrustUnchanged=True,
                  runtimeImages=images, assemblySha256=m1.assembly_digest())
    (OUT / "rollback.json").write_text(json.dumps(result, indent=2))
    print("PASS discovery rollback and re-enable, internal JWKS unchanged, desktop OAuth and RLS")


def report():
    # The same directory may contain old evidence. Accept only this run and its current published assembly.
    assert lab.ns.startswith("mcp-verify-m4-")
    images = m0.runtime_images()
    digest = m1.assembly_digest()
    m2.replicas(digest)
    gateway_trust()
    record = dict(namespace=lab.ns, assemblySha256=digest, runtimeImages=images, mode="lightweight")
    for stage in ("checks", "regression", "native", "browser", "rollback"):
        data = json.loads((OUT / (stage + ".json")).read_bytes())
        assert data.pop("namespace") == lab.ns, stage
        if stage != "checks":
            assert data.pop("assemblySha256") == digest and data.pop("runtimeImages") == images, stage
        record[stage] = data
    assert record["checks"]["passed"] == ["empty", "upgrade", "governed"]
    assert record["regression"]["recovery"] == "verified"
    assert record["native"]["renewed"] == 200 and record["native"]["businessTraces"] == 4
    assert record["browser"]["lifecycle"] and record["rollback"]["gatewayTrustUnchanged"]
    (OUT / "acceptance.json").write_text(json.dumps(record, indent=2), encoding="utf-8")
    print("PASS same-run evidence", lab.ns, digest)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("action", choices=["prepare", "provision", "database", "checks", "deploy",
                                           "fixtures", "regression", "verify", "browser", "rollback", "report", "destroy"])
    parser.add_argument("name", nargs="?")
    args = parser.parse_args()
    m0.attach(args.action, args.name, "m4")
    m1.OUT = m3.OUT = OUT
    if args.action == "provision":
        lab.provision(realm)
    elif args.action == "database":
        m0.initialize(m1.ROUTES + "\n location /resources/ {proxy_pass http://kc:8080;}\n", m3.install)
    elif args.action == "checks":
        m1.database_checks()
    elif args.action == "deploy":
        m0.deploy(configure, json.loads((OUT / "template-images.json").read_bytes()), RESOURCE)
    elif args.action == "fixtures":
        m0.fixtures()
        m0.restrict()
    elif args.action == "regression":
        m2.verify(OUT / "regression.json")
    elif args.action == "verify":
        verify()
    elif args.action == "browser":
        m3.browser()
    elif args.action == "rollback":
        rollback()
    elif args.action == "report":
        report()
    elif args.action == "destroy":
        lab.k("delete", "ns", lab.ns, "--wait=true", "--timeout=90s")
        lab.state.unlink()
        print("PASS removed M4 namespace")


if __name__ == "__main__":
    main()
