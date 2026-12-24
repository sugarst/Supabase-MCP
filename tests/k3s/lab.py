"""Disposable k3s lab. No Docker, host mounts, shared secrets, public listeners or shared database."""
import base64, hashlib, io, json, os, pathlib, secrets, subprocess, sys, tarfile, time
from datetime import datetime, timedelta, timezone
import yaml
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from cryptography.x509.oid import NameOID

Path = pathlib.Path
out = Path("artifacts/p2lab")
if not __debug__:
    raise SystemExit("Run without Python optimization. Tests require assertions.")
images = {} if sys.argv[1:2]==["destroy"] else json.loads((out/"images.json").read_text(encoding="utf-8-sig"))
state = out/"owner.json"
if not os.getenv("KUBECONFIG") or not Path(os.environ["KUBECONFIG"]).is_file():
    raise SystemExit("Set KUBECONFIG to one explicit file")
action = sys.argv[1]
if action == 'prepare':
    if state.exists():
        raise SystemExit("Lab already exists")
    ns = "mcp-verify-" + secrets.token_hex(4)
else:
    ns = json.loads(state.read_text())["name"]
    if not ns.startswith("mcp-verify-"):
        raise SystemExit("Refusing non-lab namespace")

def k(*args, data=None, check=True):
    p = subprocess.run(["kubectl", "-n", ns, *args], input=data.encode() if isinstance(data,str) else data,
                       capture_output=True, timeout=100)
    if check and p.returncode:
        # Do not echo arbitrary kubectl output for Secret or SQL writes.
        if data is None or (isinstance(data,str) and data.startswith("--")):
            print(p.stderr.decode(errors="replace")[:300])
        if "node" in args:
            for line in p.stderr.decode(errors="replace").splitlines():
                if line.startswith(("AssertionError", "TypeError:", "    at file:", "  code:", "Error: internal port", "SyntaxError:")):
                    print(line[:120])
            for line in p.stdout.decode(errors="replace").splitlines():
                if line.startswith("PASS "): print(line[:120])
        if args[0]=="replace":
            import re
            fields=re.findall(r"(?:spec\.[\w.\[\]-]+|Not found|Required value|Forbidden|Invalid value|Conflict|must be unique|unknown field|cannot unmarshal|Unprocessable Entity|exceeded quota|resourceVersion)",p.stderr.decode(errors="replace"))
            print("Invalid deployment fields",fields[:20])
        raise RuntimeError(f"kubectl {args[0]} failed")
    return p.stdout.decode().strip()

def resource(kind, name, spec=None, **kw):
    api = {"Deployment":"apps/v1","NetworkPolicy":"networking.k8s.io/v1","Job":"batch/v1",
           "CronJob":"batch/v1"}.get(kind,"v1")
    obj = dict(apiVersion=api,kind=kind,metadata=dict(name=name,namespace=ns),**kw)
    if spec is not None:
        obj["spec"]=spec
    k("apply","--server-side","-f","-",data=json.dumps(obj))

def secret(name, values):
    resource("Secret",name,data={key:base64.b64encode(v.encode()).decode() for key,v in values.items()})

def read_secret(name):
    return {key:base64.b64decode(v).decode() for key,v in json.loads(k("get","secret",name,"-o","json"))["data"].items()}

def mount(container,name,path,kind="secret"):
    container.setdefault("volumeMounts",[]).append(dict(name=name,mountPath=path,readOnly=kind!="emptyDir"))
    container.setdefault("_vol",{})[name]={kind:({"secretName":name} if kind=="secret" else {} if kind=="emptyDir" else {"name":name})}

def container(name,image,command=None,env=None,keys=None,mem=192,cpu=30):
    c=dict(name=name,image=images[image],imagePullPolicy="IfNotPresent",
           resources=dict(requests=dict(cpu=f"{cpu}m",memory=f"{min(mem,128)}Mi"),
                          limits=dict(cpu="850m",memory=f"{mem}Mi")),
           securityContext=dict(allowPrivilegeEscalation=False,capabilities=dict(drop=["ALL"])),
           env=[dict(name=a,value=str(b)) for a,b in (env or {}).items()])
    if command: c["command"]=command
    if keys: c["envFrom"]=[dict(secretRef=dict(name=keys))]
    return c

def deploy(name, containers, ports, replicas=1, init=None, user=None):
    vol={}
    for c in containers+(init or []):
        vol.update(c.pop("_vol",{}))
    labels=dict(app=name)
    pod=dict(automountServiceAccountToken=False,enableServiceLinks=False,
             securityContext=dict(seccompProfile=dict(type="RuntimeDefault"),fsGroup=1654),
             containers=containers,volumes=[dict(name=n,**v) for n,v in vol.items()])
    if user: pod["securityContext"].update(runAsUser=user,runAsGroup=user,fsGroup=user)
    if os.getenv("LAB_PULL_SECRET"):
        pod["imagePullSecrets"]=[dict(name=os.environ["LAB_PULL_SECRET"])]
    if init: pod["initContainers"]=init
    if ports:
        resource("Service",name,dict(selector=labels,ports=[dict(name="p"+str(p),port=p,targetPort=q) for p,q in ports.items()]))
    resource("Deployment",name,dict(replicas=replicas,selector=dict(matchLabels=labels),
        template=dict(metadata=dict(labels=labels),spec=pod)))

def sql(query):
    return k("exec","-i","deploy/db","--","psql","-XqAt","-v","ON_ERROR_STOP=1","-U","postgres","-d","postgres",data=query)

def pki(leaves=("db","api","generic","order","gateway","delegation","client")):
    ca = None
    for name in ["ca", *leaves]:
        key = rsa.generate_private_key(public_exponent=65537,key_size=2048)
        issuer_name = "lab-" + secrets.token_hex(8) if name == "ca" else name
        cn=x509.Name([x509.NameAttribute(NameOID.COMMON_NAME,issuer_name)])
        now=datetime.now(timezone.utc)
        cert=(x509.CertificateBuilder().subject_name(cn).issuer_name(ca.subject if ca else cn)
              .public_key(key.public_key()).serial_number(x509.random_serial_number())
              .not_valid_before(now-timedelta(minutes=5)).not_valid_after(now+timedelta(days=3))
              .add_extension(x509.BasicConstraints(ca=not ca,path_length=None),critical=True)
              .add_extension(x509.SubjectAlternativeName([x509.DNSName(name)]),critical=False)
              .sign(root if ca else key,hashes.SHA256()))
        if not ca:
            ca,root=cert,key
            continue
        secret(name+"-tls",{"ca.crt":ca.public_bytes(serialization.Encoding.PEM).decode(),
             "tls.crt":cert.public_bytes(serialization.Encoding.PEM).decode(),
             "tls.key":key.private_bytes(serialization.Encoding.PEM,serialization.PrivateFormat.PKCS8,
                                          serialization.NoEncryption()).decode()})

def start():
    k("create","namespace",ns)
    state.write_text(json.dumps(dict(name=ns,uid=k("get","ns",ns,"-o","jsonpath={.metadata.uid}"))))
    print(ns,flush=True)
    resource("ResourceQuota","bounds",dict(hard={"requests.cpu":"950m","requests.memory":"3300Mi",
              "limits.memory":"5800Mi","pods":"19","services.nodeports":"0","services.loadbalancers":"0"}))
    resource("NetworkPolicy","isolate",dict(podSelector={},policyTypes=["Ingress","Egress"],
             ingress=[{"from":[{"podSelector":{}}]}],
             egress=[{"to":[{"podSelector":{}}]},
                     {"to":[{"namespaceSelector":{"matchLabels":{"kubernetes.io/metadata.name":"kube-system"}},
                       "podSelector":{"matchLabels":{"k8s-app":"kube-dns"}}}],
                      "ports":[{"protocol":p,"port":53} for p in ["TCP","UDP"]]}]))
def provision():
    if k("get","secret","bootstrap","--ignore-not-found","-o","name"):
        raise SystemExit("Refusing to regenerate an active lab's credentials")
    pki()
    s={name:secrets.token_hex(32) for name in "admin pg hs exchange workload audit correlation runtime seal authdb gateway read auditdb".split()}
    secret("bootstrap",s)
    db=container("db","db",["sh","-ec",'''export PATH=/usr/lib/postgresql/17/bin:/usr/lib/postgresql/15/bin:$PATH
    d=/work/db
    if [ ! -f "$d/PG_VERSION" ]; then
      umask 077
      printf '%s' "$PGPASSWORD" >/work/pw
      initdb -D "$d" -U postgres --pwfile=/work/pw --auth-host=scram-sha-256 --auth-local=trust --locale=C -E UTF8
      echo "hostssl all all 0.0.0.0/0 scram-sha-256" >> "$d/pg_hba.conf"
    fi
    cp /tls/tls.key /work/server.key
    chmod 600 /work/server.key
    exec postgres -D "$d" -c listen_addresses='*' -c ssl=on -c ssl_cert_file=/tls/tls.crt -c ssl_key_file=/work/server.key -c shared_buffers=32MB'''],
    keys="db-env",mem=480,cpu=80)
    secret("db-env",{"PGPASSWORD":s["pg"]})
    mount(db,"db-tls","/tls")
    mount(db,"work","/work","emptyDir")
    deploy("db",[db],{5432:5432},user=int(os.getenv("LAB_POSTGRES_UID","100")))
    # Reuse the synthetic realm fixture without running its Docker orchestration.
    realm=json.loads(subprocess.check_output(["node","--input-type=module","-e",
        "import {configuration} from './tests/p0/suite.mjs';let s='';for await(const c of process.stdin)s+=c;console.log(JSON.stringify(configuration(...JSON.parse(s))))"],
        input=json.dumps([s["admin"],s["exchange"]]).encode()))
    secret("realm",{"mcp-realm.json":json.dumps(realm)})
    kc=container("kc","kc",["/opt/keycloak/bin/kc.sh","start-dev","--import-realm"],dict(
        KC_HOSTNAME="https://api",KC_HTTP_ENABLED="true",JAVA_OPTS_KC_HEAP="-Xms64m -Xmx330m -XX:ActiveProcessorCount=2"),mem=900,cpu=130)
    mount(kc,"realm","/opt/keycloak/data/import")
    deploy("kc",[kc],{8080:8080})
    client=container("client","adapter",["node","-e","setInterval(()=>{},60000)"],dict(NODE_EXTRA_CA_CERTS="/tls/ca.crt"),mem=128)
    mount(client,"client-tls","/tls")
    deploy("client",[client],{})

if action!="prepare" and k("get","namespace",ns,"-o","jsonpath={.metadata.uid}")!=json.loads(state.read_text())["uid"]:
    raise SystemExit("Lab UID mismatch")
if action=="prepare": start()
if action=="provision": provision()
if action=="status":
    print(k("get","pods","-o","custom-columns=NAME:.metadata.name,READY:.status.containerStatuses[*].ready,ERROR:.status.containerStatuses[*].state.waiting.reason"))

def sidecar(name,locations):
    nginx = Path("deploy/k3s/phase2/nginx.conf").read_text()
    resource("ConfigMap",name+"-edge",data={"nginx.conf":nginx,"locations.conf":locations})
    c=container("edge","edge",["nginx","-c","/config/nginx.conf","-g","daemon off;"],mem=48,cpu=10)
    mount(c,name+"-tls","/tls")
    mount(c,name+"-edge","/config","configMap")
    return c

def node(source,values=None,pod="deploy/client"):
    return k("exec","-i",pod,"-c","client","--","node","--input-type=module","-",
             data="const input="+json.dumps(values)+";\n"+source)

def database():
    s=read_secret("bootstrap")
    def migration(name): return Path("docs/migrations/"+name+".sql").read_text(encoding="utf-8-sig")
    for m in ["000_local_seed","001_exposed_tables","002_readonly_role","003_rls_policies","005_read_only_launch",
              "optional/006_select_rows","optional/007_order_writes","009_tool_rbac","010_audit_events","011_audit_lifecycle",
              "012_identity_bindings","013_delegation_sessions","014_delegation_grants","015_delegation_lifecycle",
              "017_binding_recovery","018_workload_audit"]:
        if m=="010_audit_events":
            sql(f"create role mcp_gateway login noinherit password '{s['gateway']}'; grant authenticated to mcp_gateway;")
        print("Migration",m,flush=True)
        sql(migration(m))
    sql(f"""alter role mcp_readonly password '{s['read']}';
create role mcp_audit_login login password '{s['auditdb']}';
grant mcp_audit_writer to mcp_audit_login;
create role lab_identity login password '{s['runtime']}';
grant mcp_delegation_runtime to lab_identity;
create role auth_admin login password '{s['authdb']}';
alter schema auth owner to auth_admin;
alter function auth.uid() owner to auth_admin;
alter function auth.jwt() owner to auth_admin;
grant create on database postgres to auth_admin;
create role service_role nologin bypassrls;""")
    assert sql("select has_table_privilege('lab_identity','public.orders','SELECT') or has_table_privilege('authenticated','mcp_identity.credentials','SELECT')")=="f"

def foundation():
    s=read_secret("bootstrap")
    url="https://api/auth/v1"
    secret("auth-env",dict(GOTRUE_DB_DATABASE_URL="postgres://auth_admin:"+s["authdb"]+"@db:5432/postgres?search_path=auth&sslmode=require",
         GOTRUE_JWT_SECRET=s["hs"]))
    auth=container("auth","auth",env=dict(GOTRUE_API_HOST="0.0.0.0",GOTRUE_API_PORT="9999",
         API_EXTERNAL_URL=url,GOTRUE_SITE_URL="https://api",GOTRUE_DB_DRIVER="postgres",GOTRUE_JWT_ISSUER=url,
         GOTRUE_JWT_AUD="authenticated",GOTRUE_JWT_DEFAULT_GROUP_NAME="authenticated",
        GOTRUE_DB_MAX_POOL_SIZE="12",GOTRUE_DB_MAX_IDLE_POOL_SIZE="12",
        GOTRUE_DB_CONN_MAX_IDLE_TIME="5m",GOTRUE_DB_CONN_MAX_LIFETIME="30m",
        GOTRUE_EXTERNAL_EMAIL_ENABLED="true",GOTRUE_MAILER_AUTOCONFIRM="true"),keys="auth-env",mem=160)
    api=sidecar("api","""server {
 listen 8443 ssl;
 location /auth/v1/ {proxy_pass http://127.0.0.1:9999/;}
 location /realms/ {proxy_pass http://kc:8080;}
}""")
    deploy("api",[auth,api],{443:8443})
if action=="database": database(); foundation()
if action=="foundation": foundation()
if action=="probe":
    print(node("""for (const path of ['/realms/mcp','/auth/v1/health']) console.log(path,(await fetch('https://api'+path)).status)"""))

def conn(user,password):
    return f"Host=db;Database=postgres;Username={user};Password={password};SSL Mode=VerifyFull;Root Certificate=/tls/ca.crt"

def apps():
    s=read_secret("bootstrap")
    # The API in this fixture requires a syntactically valid publishable key. No shared project key is used.
    common=dict(SSL_CERT_FILE="/tls/ca.crt",DOTNET_PROCESSOR_COUNT="2",Logging__LogLevel__Default="Warning",
                RateLimit__PermitsPerMinute="300",RateLimit__MaxConcurrent="16",SecretsDirectory="/identity")
    anon="sb_publishable_"+secrets.token_hex(24)
    issuer="https://api/realms/mcp"
    secret("generic-env",dict(Supabase__AnonKey=anon,Database__ReadOnlyConnectionString=conn("mcp_readonly",s["read"]),
        Audit__ConnectionString=conn("mcp_audit_login",s["auditdb"]),Audit__CorrelationKey=s["correlation"],
        Audit__OrderIngressKey=s["audit"]))
    secret("order-env",dict(Audit__OrderIngressKey=s["audit"],Delegation__WorkloadKey=s["workload"]))
    secret("rest-env",dict(PGRST_DB_URI="postgres://mcp_gateway:"+s["gateway"]+"@db:5432/postgres?sslmode=require",
         PGRST_JWT_SECRET=s["hs"]))
    secret("adapter-env",dict(SEAL_KEY=s["seal"],EXCHANGE_SECRET=s["exchange"],WORKLOAD_KEY=s["workload"],
        ANON_KEY=anon,IDENTITY_DB=conn("lab_identity",s["runtime"])))
    generic=container("generic","generic",env=dict(**common,ASPNETCORE_URLS="http://127.0.0.1:8180;https://127.0.0.1:8082",
        Kestrel__Certificates__Default__Path="/tls/tls.crt",Kestrel__Certificates__Default__KeyPath="/tls/tls.key",
        Auth__Supabase__Issuer="https://api/auth/v1",Auth__Supabase__TokenValidation="AuthServer",Supabase__Url="https://api",
        Supabase__UsePostgrestSidecar="true",Features__Extended="true",Features__Crud__Write="false",
        Audit__Required="true"),mem=320,cpu=50)
    mount(generic,"generic-env","/identity")
    mount(generic,"generic-tls","/tls")
    rest=container("rest","postgrest",env=dict(PGRST_SERVER_HOST="127.0.0.1",PGRST_JWT_AUD="authenticated",
        PGRST_DB_SCHEMAS="public",PGRST_DB_POOL="4"),keys="rest-env",mem=150)
    edge=sidecar("generic",Path("deploy/k3s/phase2/generic.conf").read_text())
    bundle=package("generic")
    mount(generic,"work","/work","emptyDir")
    generic["command"]=["dotnet","/work/GenericMcp.Host.dll"]
    deploy("generic",[generic,rest,edge],{8443:8443,8444:8444},2,[bundle])
    resource("Service","delegation",dict(selector=dict(app="delegation"),ports=[
        dict(name="p8080",port=8080,targetPort=8080),dict(name="p8081",port=8081,targetPort=8081)]))
    order=container("order","order",env=dict(**common,ASPNETCORE_URLS="http://127.0.0.1:8181",
        Delegation__Issuer=issuer,Delegation__JwksUrl=issuer+"/protocol/openid-connect/certs",
        Delegation__Endpoint="https://order:8444/mcp",Delegation__CertificateDirectory="/tls",
        Delegation__ExchangeClient="exchange"),mem=260,cpu=50)
    mount(order,"order-env","/identity")
    mount(order,"order-tls","/tls")
    edge=sidecar("order",Path("deploy/k3s/phase2/order.conf").read_text())
    deploy("order",[order,edge],{8443:8443,8444:8444})
    jwks=node("console.log(JSON.stringify(await (await fetch('https://api/realms/mcp/protocol/openid-connect/certs')).json()))")
    route=Path("deploy/k3s/phase2/route.yaml").read_text().replace("__PUBLIC_JWKS__",jwks).replace(
        "https://id.example.invalid/realms/mcp",issuer).replace("https://mcp.example.invalid/mcp","https://gateway.test/mcp")
    resource("ConfigMap","routes",data={"route.yaml":route})
    secret("router-env",{"AIGW_MCP_SESSION_ENCRYPTION_SEED":secrets.token_hex(32),
                         "AIGW_FILE_ID_ENCRYPTION_SEED":secrets.token_hex(32)})
    router=container("router","router",["sh","-ec",'''d=/tmp/aigw-data/envoy-versions/1.40.2/bin
mkdir -p $d; ln -sf /bin-envoy $d/envoy; exec /bin-aigw run /config/route.yaml'''],
        env=dict(HOME="/tmp",AIGW_DATA_HOME="/tmp/aigw-data",GOMAXPROCS="2"),keys="router-env",mem=450,cpu=80)
    router["resources"]["limits"]["cpu"]="2500m"
    mount(router,"routes","/config","configMap")
    edge=sidecar("gateway",Path("deploy/k3s/phase2/gateway.conf").read_text())
    deploy("gateway",[router,edge],{8443:8443})

def package(folder):
    # Transfer only published binaries for disposable tests using the cached .NET runtime.
    # Production uses its own immutable image. No registry write or build daemon is required.
    buffer=io.BytesIO()
    with tarfile.open(fileobj=buffer,mode="w:gz") as archive:
        for path in sorted((out/folder).iterdir()):
            if path.suffix==".dll" or path.name.endswith((".deps.json",".runtimeconfig.json")):
                archive.add(path,arcname=path.name)
    blob=buffer.getvalue()
    digest=hashlib.sha256(blob).hexdigest()
    init=container("unpack","generic",["sh","-ec",
        f'cat /archive*/* >/work/payload; echo "{digest}  /work/payload" | sha256sum -c -; tar xzf /work/payload -C /work'],mem=96)
    mount(init,"work","/work","emptyDir")
    for i,start in enumerate(range(0,len(blob),600000)):
        name=folder+"-"+digest[:12]+"-"+str(i).zfill(2)
        resource("ConfigMap",name,binaryData={"part":base64.b64encode(blob[start:start+600000]).decode()})
        mount(init,name,"/archive"+str(i).zfill(2),"configMap")
    return init

def adapter():
    init=package("adapter")
    rules=Path("deploy/k3s/phase2/rules.json").read_text()
    env=dict(SSL_CERT_FILE="/tls/ca.crt",CERTIFICATE_DIRECTORY="/tls",SecretsDirectory="/identity",
        DOTNET_PROCESSOR_COUNT="2",Logging__LogLevel__Default="Warning",ISSUER="https://api/realms/mcp",
        RESOURCE="https://gateway.test/mcp",WEB_CLIENT="desktop",EXCHANGE_CLIENT="exchange",AUTH_URL="https://api/auth/v1",
        RULES=rules,GATEWAY="https://gateway:8443/mcp",GENERIC="https://generic:8443/mcp",
        Telemetry__Profile=os.getenv("LAB_PROFILE","false"),RENEW_SESSIONS="true",PERMITS_PER_MINUTE="300")
    d=container("delegation","generic",["dotnet","/work/GenericMcp.Delegation.Host.dll"],env=env,mem=230,cpu=50)
    mount(d,"work","/work","emptyDir")
    mount(d,"adapter-env","/identity")
    mount(d,"delegation-tls","/tls")
    d["readinessProbe"]=dict(httpGet=dict(path="/healthz",port=8081,scheme="HTTPS"),periodSeconds=5,timeoutSeconds=3)
    deploy("delegation",[d],{8080:8080,8081:8081},2,[init])

if action=="apps": apps(); adapter()
if action=="adapter": adapter()

def exercise():
    s=read_secret("bootstrap")
    users=[]
    for i in range(2):
        email=["alice","bob"][i]+"@example.com"
        user=node("""const post=path=>fetch('https://api/auth/v1/'+path,{method:'POST',
            headers:{'content-type':'application/json'},body:JSON.stringify(input)});
            await post('signup'); const res=await post('token?grant_type=password');
            const data=await res.json(); if(!res.ok)throw new TypeError('fixture login '+res.status);
            if(JSON.parse(Buffer.from(data.access_token.split('.')[0],'base64url')).alg!=='HS256')throw new TypeError('expected HS256');
            console.log(data.user.id)""",dict(email=email,password=s["admin"]))
        import uuid
        sub=str(uuid.UUID(user))
        order=str(uuid.uuid5(uuid.NAMESPACE_URL,sub))
        sql(f"insert into public.orders(id,user_id,status,amount) values ('{order}','{sub}','paid',{10+i}) on conflict do nothing;")
        token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
            dict(USER=["employee-a","employee-b"][i],PASSWORD=s["admin"],SCOPE="order.check" if i==0 else ""))
        users.append(dict(pilot=i==0,order=order,token=token,email=email))
    source=Path("tests/k3s/client.mjs").read_text()
    if action in ("direct","read","order"):
        src=source.split("for (const u of input.users)")[0]
        pod="deploy/client"
        if action=="direct":
            pod="deploy/generic"
            src=src.replace("https://delegation:8081","http://127.0.0.1:8180")
            for u in users:
                u["token"]=node("""const r=await fetch("https://api/auth/v1/token?grant_type=password",{
                    method:"POST",headers:{"content-type":"application/json"},body:JSON.stringify(input)});
                    if(!r.ok)throw new Error("direct login");
                    console.log((await r.json()).access_token)""",dict(email=u["email"],password=s["admin"]))
        steps=[int(v) for v in os.getenv("LAB_STEPS","1,4,8,16").split(",")]
        rounds=int(os.getenv("LAB_ROUNDS","4"))
        assert all(v in (1,4,8,16) for v in steps) and 1<=rounds<=6 and len(steps)<=4
        report=json.loads(node(src+Path("tests/k3s/bench.mjs").read_text(),
            dict(users=users,password=None if action=="direct" else s["admin"],mode=action,steps=steps,rounds=rounds),pod))
        report.update(namespace=ns,batch=os.environ.get("LAB_BATCH",""))
        print(json.dumps(report),flush=True)
        (out/(action+".json")).write_text(json.dumps(report))
        return
    if action=="load":
        print(node(source.split("for (const u of input.users)")[0]+Path("tests/k3s/load.mjs").read_text(),
            dict(users=users,password=s["admin"])))
        return
    if action=="contracts":
        shared=Path("tests/p0/entry-contract.mjs").read_text()
        code=source.split("for (const u of input.users)")[0]+shared+"""
        await verifyEntry(assert,async(path,body,opts={})=>{
            const r=await send(input,path,body,opts.method,
                {...(opts.anonymous?{authorization:''}:{}),...opts.headers});
            await r.arrayBuffer();
            return r.status;
        },{email:input.email,password:input.password});
        """
        node(code,dict(users[0],password=s["admin"]))
        print("PASS common entry contract")
        users.reverse()
    output=node(source,dict(users=users,password=s["admin"]))
    import re
    traces=re.findall(r"^TRACE ([0-9a-f]{32})$",output,re.M)
    assert len(set(traces))==len(traces)==4
    ids=",".join("'"+x+"'" for x in traces)
    assert sql(f"""select count(*) from (select trace_id from mcp_private.audit_events
        where trace_id in ({ids}) and phase='result' and outcome='ok'
        group by trace_id having count(*) filter(where service='order' and tool='check_order')=1
        and count(*) filter(where service='generic' and tool='get_orders')=1) x""")=="4"
    print("PASS exact 7/8, seven reads, CSV, RLS, amount/status, unavailable rows, four correlated traces")

if action in ("exercise","contracts","load","direct","read","order"): exercise()

def concurrency():
    seed=secrets.token_hex(16)
    subject=json.dumps(dict(principal=seed,account=seed,actor=seed,login=seed,id=seed,until=int(time.time())+300,
        sealed="synthetic",digest=seed,idle=300,lease=seed,generation=0))
    op=lambda name:f"mcp_identity.apply('{name}','{subject}')"
    assert sql(f"set role lab_identity;select {op('link')};select {op('issue')};")=="true\ntrue"
    results=k("exec","-i","deploy/db","--","sh","-ec",'''read -r query
for i in $(seq 1 10); do psql -XqAt -U postgres -v ON_ERROR_STOP=1 -c "$query" & done
wait''', data=f"set role lab_identity; select coalesce({op('consume')},'false') from generate_series(1,10);\n").splitlines()
    assert len(results)==100 and results.count("true")==1
    assert sql(f"set role lab_identity;select {op('claim')};select {op('claim')} is null;select {op('unlink')};select {op('rotate')} is null;")=="true\nt\ntrue\nt"
    print("PASS 1 of 100 grant consumptions, exclusive refresh, stale rotation denied after unlink")

def cross():
    addresses=json.loads(k("get","pods","-l","app=delegation","-o","json"))
    hosts=[pod["status"]["podIP"] for pod in addresses["items"] if not pod["metadata"].get("deletionTimestamp")
           and pod["status"].get("containerStatuses",[{}])[0].get("ready")]
    assert len(hosts)==2
    s=read_secret("bootstrap")
    token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
            dict(USER="employee-a",PASSWORD=s["admin"],SCOPE="order.check"))
    other=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
            dict(USER="employee-a",PASSWORD=s["admin"],SCOPE="order.check"))
    print(node(Path("tests/k3s/cross.mjs").read_text(),dict(hosts=hosts,token=token,other=other,password=s["admin"])))

if action=="cross": concurrency(); cross()

def restrict():
    # Ingress allow-list. Egress remains namespaced, with a DNS-only exception.
    edges={"db":[("api",5432),("generic",5432),("delegation",5432)],
           "kc":[("api",8080)],
           "api":[(n,8443) for n in ["generic","delegation","client","order"]],
           "generic":[("delegation",8443),("order",8444)],
           "gateway":[("delegation",8443)],
           "order":[("gateway",8443),("order",8444)],
           "delegation":[("client",8081),("gateway",8080),("order",8080)],
           "client":[]}
    for target,peers in edges.items():
        resource("NetworkPolicy",target,dict(podSelector=dict(matchLabels=dict(app=target)),policyTypes=["Ingress"],
                 ingress=[{"from":[{"podSelector":{"matchLabels":{"app":p}}}],"ports":[dict(port=port)]} for p,port in peers]))
    egress=[{"to":[{"podSelector":{}}]},
            {"to":[{"namespaceSelector":{"matchLabels":{"kubernetes.io/metadata.name":"kube-system"}},
                    "podSelector":{"matchLabels":{"k8s-app":"kube-dns"}}}],
             "ports":[{"protocol":p,"port":53} for p in ["TCP","UDP"]]}]
    others=dict(matchExpressions=[dict(key="app",operator="NotIn",values=["client","order"])])
    resource("NetworkPolicy","workloads",dict(podSelector=others,policyTypes=["Egress"],egress=egress))
    destinations=[{"to":[{"podSelector":{"matchLabels":{"app":name}}}],"ports":[dict(port=port)]}
                  for name,port in [("api",8443),("delegation",8081)]]
    resource("NetworkPolicy","client-egress",dict(podSelector=dict(matchLabels=dict(app="client")),
             policyTypes=["Egress"],egress=[egress[-1],*destinations]))
    order=[{"to":[{"podSelector":{"matchLabels":{"app":name}}}],"ports":[dict(port=port)]}
           for name,port in [("api",8443),("order",8444),("generic",8444),("delegation",8080)]]
    resource("NetworkPolicy","order-egress",dict(podSelector=dict(matchLabels=dict(app="order")),
             policyTypes=["Egress"],egress=[egress[-1],*order]))
    k("patch","networkpolicy","isolate","--type=merge","-p",'{"spec":{"ingress":[],"egress":[]}}')

def recover():
    s=read_secret("bootstrap")
    token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
            dict(USER="employee-a",PASSWORD=s["admin"],SCOPE="order.check"))
    values=dict(token=token,password=s["admin"],email="alice@example.com")
    source=Path("tests/k3s/client.mjs").read_text().split("for (const u of input.users)")[0]
    session=node(source+"""
    assert.equal((await send(input,'/link',{email:input.email,password:input.password})).status,204);
    await rpc(input,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'recovery',version:'1'}});
    const result=await rpc(input,'tools/list');
    assert.equal(result.tools.length,8);
    assert(input.session);
    console.log(input.session);""",values)
    values["session"]=session
    for target in ["delegation","gateway"]:
        k("rollout","restart","deploy/"+target)
        k("rollout","status","deploy/"+target,"--timeout=80s")
        time.sleep(8)
        print(node(source+"""
        const r=await rpc(input,'tools/list');
        assert.equal(r.tools.length,8);
        assert.equal((await tool(input,'generic__list_orders',{})).length,1);
        console.log('PASS session recovery');""",values),target,flush=True)
    node(source+"assert.equal((await send(input,'/link',null,'DELETE')).status,204)",values)

if action=="restrict": restrict()
if action=="recover": recover()

def setup_write(enabled):
    # Isolated namespace only. Do not change an external database or expose this route.
    state_text = str(enabled).lower()
    if enabled and sql("select to_regclass('mcp_private.order_operations') is null")=="t":
        sql(Path("docs/migrations/optional/016_atomic_order_writes.sql").read_text())
    if enabled:
        if sql("select to_regprocedure('public.mcp_order_receipt(text)') is null")=="t":
            sql(Path("docs/migrations/optional/019_order_receipt.sql").read_text())
        secret("confirm",{"Confirmation__Secret":secrets.token_hex(32)})
    def patch(name,body):
        k("patch","deployment",name,"--type=strategic","-p",json.dumps(dict(spec=dict(template=dict(spec=body)))))
    if enabled:
        patch("generic",dict(containers=[dict(name="generic",
                env=[dict(name="Confirmation__Secret",valueFrom=dict(secretKeyRef=dict(name="confirm",key="Confirmation__Secret")))])]))
    else:
        patch("generic",dict(containers=[dict(name="generic",
              env=[{"name":"Confirmation__Secret","$patch":"delete"}])]))
    for target in ["generic","delegation"]:
        keys=["Features__Crud__Write","Features__AtomicOrderWrites"] if target=="generic" else ["ENABLE_MRTR"]
        patch(target,dict(containers=[dict(name=target,env=[dict(name=key,value=state_text) for key in keys])]))
    route=json.loads(k("get","cm","routes","-o","json"))["data"]["route.yaml"]
    parts=list(yaml.safe_load_all(route))
    spec=parts[0]["spec"]
    tools=["insert_orders","update_orders","delete_orders","get_order_operation"]
    include=spec["backendRefs"][0]["toolSelector"]["include"]
    include[:]=[name for name in include if name not in tools]
    policy=spec["securityPolicy"]
    scopes=policy["oauth"]["protectedResourceMetadata"]["scopesSupported"]
    scopes[:]=[v for v in scopes if v!="generic.write"]
    rules=policy["authorization"]["rules"]
    rules[:]=[r for r in rules if "generic.write" not in r["source"]["jwt"]["scopes"]]
    if enabled:
        include.extend(tools)
        scopes.append("generic.write")
        rules.append(dict(action="Allow",source=dict(jwt=dict(scopes=["generic.write"])),
            target=dict(tools=[dict(backend="generic",tool=t) for t in tools]),
            cel='request.auth.jwt.claims["pilot"] == "enabled" && request.auth.jwt.claims["writer"] == "enabled"'))
    resource("ConfigMap","routes",data={"route.yaml":yaml.safe_dump_all(parts,sort_keys=False)})
    k("rollout","restart","deploy/gateway")
    for target in ["gateway","delegation","generic"]:
        k("rollout","status","deploy/"+target,"--timeout=85s")
    if not enabled:
        k("delete","secret","confirm","--ignore-not-found")
    time.sleep(6)

def tenants():
    # Trusted synthetic metadata only. A second row under the same subject must stay invisible.
    assert sql("select count(*) from auth.users where email in ('alice@example.com','bob@example.com')")=="2"
    assert sql("select count(*) from mcp_identity.sessions")=="0"
    sql("""begin;
    create or replace function auth.lab_claims(event jsonb) returns jsonb
    language sql stable set search_path=pg_catalog as $body$
      select jsonb_set(event,'{claims,tenant_id}',event#>'{claims,app_metadata,tenant_id}')
    $body$;
    revoke all on function auth.lab_claims(jsonb) from public;
    grant execute on function auth.lab_claims(jsonb) to auth_admin;
    update auth.users set raw_app_meta_data=raw_app_meta_data ||
        jsonb_build_object('tenant_id',case when email='alice@example.com' then 'north' else 'south' end);
    update public.orders o set tenant_id=u.raw_app_meta_data->>'tenant_id'
        from auth.users u where o.user_id=u.id and o.tenant_id is null;
    insert into public.orders(user_id,tenant_id,status,amount)
        select id,case when email='alice@example.com' then 'south' else 'north' end,'other_tenant',999
        from auth.users u where not exists(select from public.orders o where o.user_id=u.id and o.status='other_tenant');
    commit;""")
    k("set","env","deploy/api","-c","auth","GOTRUE_HOOK_CUSTOM_ACCESS_TOKEN_ENABLED=true",
        "GOTRUE_HOOK_CUSTOM_ACCESS_TOKEN_URI=pg-functions://postgres/auth/lab_claims")
    k("rollout","status","deploy/api","--timeout=90s")
    for _ in range(30):
        time.sleep(3)
        if node("""try {console.log((await fetch('https://api/auth/v1/health')).status)}catch{console.log(0)}""")=="200":
            break
    else: raise RuntimeError("Auth unavailable after enabling test tenants")
    exercise()
    print("PASS same subject rows under wrong tenant excluded")

if action=="tenants": tenants()

def gateway_handoff(write=False):
    # Force the ClusterIP to have exactly one backend at each step. Recycle all outbound
    # connection pools so a keep-alive connection to the old endpoint cannot mask a failure.
    s=read_secret("bootstrap")
    token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
               dict(USER="employee-a",PASSWORD=s["admin"],SCOPE="order.check generic.write" if write else "order.check"))
    user=dict(token=token,password=s["admin"],email="alice@example.com")
    source=Path("tests/k3s/client.mjs").read_text().split("for (const u of input.users)")[0]
    targets=["gateway","generic"] if write else ["gateway"]
    def select(target,value):
        k("patch","service",target,"--type=merge","-p",json.dumps({"spec":{"selector":{"handoff":value}}}))
        if not value: return
        for i in range(15):
            time.sleep(1)
            endpoints=json.loads(k("get","endpointslices","-l","kubernetes.io/service-name="+target,"-o","json"))
            ready=[e["targetRef"]["name"] for part in endpoints["items"] for e in part["endpoints"] if e["conditions"]["ready"]]
            if ready==[pods[target][value]]: return
        raise RuntimeError("Service selector did not converge")
    k("scale","deployment/gateway","--replicas=2")
    try:
        k("rollout","status","deployment/gateway","--timeout=80s")
        time.sleep(7)
        pods={}
        for target in targets:
            items=json.loads(k("get","pods","-l","app="+target,"-o","json"))["items"]
            pods[target]={str(i):v["metadata"]["name"] for i,v in enumerate(items) if not v["metadata"].get("deletionTimestamp")}
            assert sorted(pods[target])==["0","1"]
            for index,name in pods[target].items():
                k("label","pod",name,"handoff="+index,"--overwrite")
        if write:
            import uuid
            user["resource"]=str(uuid.uuid4())
            sql("""update public.mcp_exposed_tables set allow_write=true where table_name='orders';
                insert into mcp_private.tool_roles select 'https://api/auth/v1',id,'admin' from auth.users
                where email='alice@example.com' on conflict do nothing;""")
            writer=Path("tests/k3s/writes.mjs").read_text().split("const resource=")[0]
            resume=source+"const version='2026-07-28';async function write("+writer.split("async function write(")[1]
            call="const args={id:input.resource,status:'confirmed',amount:12},name='generic__insert_orders';"
        for step,index in enumerate(["0","1","0"] if write else ["0","1"]):
            for target in targets: select(target,index)
            k("rollout","restart","deployment/delegation")
            k("rollout","status","deployment/delegation","--timeout=80s")
            time.sleep(3)
            if write:
                if step==0:
                    user.update(json.loads(node(source+writer+call+"""
                    const r=await write(name,args);
                    assert(r.requestState);
                    console.log(JSON.stringify({state:r.requestState,session:input.session,op:operation(r)}));""",user)))
                elif step==1:
                    node(resume+call+"await write(name,args,input.state,true,true);",user)
                    for _ in range(8):
                        time.sleep(1)
                        if sql(f"select count(*) from mcp_private.order_operations where order_id='{user['resource']}'")=="1": break
                    else: raise RuntimeError("No receipt after dropping response")
                else:
                    node(resume+call+"""
                    const receipt=await tool(input,'generic__get_order_operation',{operationId:input.op});
                    assert(receipt.status==='committed'&&receipt.orderId===input.resource);
                    assert((await write(name,args,input.state)).isError);""",user)
                    assert sql(f"""select count(*) from mcp_private.order_operations o join public.orders r
                        on o.order_id=r.id where r.id='{user['resource']}' and r.status='confirmed'""")=="1"
                    print("PASS MRTR A prepare, B commit with discarded body, A replay denied, one receipt")
                continue
            if index=="0":
                user["session"]=node(source+"""
                assert.equal((await send(input,'/link',{email:input.email,password:input.password})).status,204);
                await rpc(input,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'handoff',version:'1'}});
                assert(input.session);
                console.log(input.session);""",user)
            else:
                print(node(source+"""
                // Drop the response after headers. Never repeat a mutating operation here.
                const stream=await send(input,'/mcp',{jsonrpc:'2.0',id:++id,method:'tools/list',params:{}},
                    'POST',{'mcp-session-id':input.session,'mcp-protocol-version':'2025-11-25'});
                assert.equal(stream.status,200);
                const mime=stream.headers.get('content-type').split(';')[0];
                assert(['application/json','text/event-stream'].includes(mime));
                const reader=stream.body.getReader();
                await reader.cancel();
                assert.equal((await reader.read()).done,true);
                console.log('PASS client cancelled',mime);
                const list=await rpc(input,'tools/list');
                assert.equal(list.tools.length,8);
                const rows=await tool(input,'generic__list_orders',{});
                assert.equal(rows.length,1);
                assert.equal((await tool(input,'order__check_order',{orderId:rows[0].id,expectedStatus:'paid'})).result,'match');
                console.log('PASS gateway A init -> B list, generic and order');""",user))
    finally:
        if write:
            sql("""update public.mcp_exposed_tables set allow_write=false where table_name='orders';
            delete from mcp_private.tool_roles where role_name='admin' and subject in
            (select id from auth.users where email='alice@example.com');""")
            if "resource" in user:
                sql(f"delete from public.orders where id='{user['resource']}' and status='confirmed'")
        for target in targets: select(target,None)
        k("scale","deployment/gateway","--replicas=1")
        node(source+"assert.equal((await send(input,'/link',null,'DELETE')).status,204);",user)

if action=="handoff": gateway_handoff()
if action=="write-handoff": gateway_handoff(True)

def writes():
    s=read_secret("bootstrap")
    token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
        dict(USER="employee-a",PASSWORD=s["admin"],SCOPE="order.check generic.write"))
    script=Path("tests/k3s/client.mjs").read_text().split("for (const u of input.users)")[0]
    before=int(sql("select count(*) from mcp_private.order_operations"))
    try:
        sql("""update public.mcp_exposed_tables set allow_write=true where table_name='orders';
            insert into mcp_private.tool_roles select 'https://api/auth/v1',id,'admin' from auth.users
              where email='alice@example.com' on conflict do nothing;""")
        data=dict(token=token,email="alice@example.com",password=s["admin"])
        result=node(script+Path("tests/k3s/writes.mjs").read_text(),data)
        import re
        ids=re.findall(r"^OP ([A-F0-9]{64})$",result,re.M)
        assert len(ids)==len(set(ids))==3
        refs=",".join("'"+v+"'" for v in ids)
        assert int(sql("select count(*) from mcp_private.order_operations"))==before+3
        assert sql(f"""select count(distinct o.operation_id) from mcp_private.order_operations o
            join mcp_private.audit_events a on a.confirmation_ref=o.operation_id and a.phase='intent'
            join mcp_private.audit_events r on r.call_id=a.call_id and r.service=a.service
            and r.phase='result' and r.outcome='ok' where a.service='generic' and a.tool=o.tool
            and o.operation_id in ({refs})""")=="3"
        assert sql(f"""set session authorization mcp_gateway; set role authenticated;
            select public.mcp_order_receipt('{ids[0]}')->>'status'""")=="unknown"
        print("PASS 3 current operations, cancellations, tamper, replay, conflict, actor-only receipts and audit")
    finally:
        sql("""update public.mcp_exposed_tables set allow_write=false where table_name='orders';
            delete from mcp_private.tool_roles where role_name='admin' and subject in
            (select id from auth.users where email='alice@example.com')""")

if action=="write-setup": setup_write(True)
if action=="writes": writes()
if action=="readonly": setup_write(False)

if action=="preview":
    preview=subprocess.check_output(["kubectl","kustomize","deploy/k3s/phase2"])
    manifests=list(yaml.safe_load_all(preview))
    for obj in manifests:
        obj["metadata"]["name"]="preview-"+obj["metadata"]["name"]
    print(k("create","--dry-run=server","-f","-",data=json.dumps(dict(apiVersion="v1",kind="List",items=manifests))))
if action=="lifecycle":
    sql(Path("docs/migrations/015_delegation_lifecycle.sql").read_text())

def refresh_and_fail_closed():
    def lifetime(seconds):
        expiry_setting = f"GOTRUE_JWT_EXP={seconds}"
        k("set","env","deploy/api","-c","auth",expiry_setting)
        k("rollout","status","deploy/api","--timeout=80s")
        for _ in range(18):
            time.sleep(3)
            if node("""try { console.log((await fetch("https://api/auth/v1/health")).status) }
                       catch { console.log(0) }""")=="200":
                return
        raise RuntimeError("Auth startup deadline")
    s=read_secret("bootstrap")
    source=Path("tests/k3s/client.mjs").read_text().split("for (const u of input.users)")[0]
    try:
        lifetime(75)
        token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
            dict(USER="employee-a",PASSWORD=s["admin"],SCOPE="order.check"))
        data=dict(token=token,email="alice@example.com",password=s["admin"])
        node(source+"assert.equal((await send(input,'/link',{email:input.email,password:input.password})).status,204);",data)
        time.sleep(19)
        init="""const r=await send(input,'/mcp',{jsonrpc:'2.0',method:'initialize',id:1,params:{
            protocolVersion:'2025-11-25',clientInfo:{name:'refresh',version:'1'},capabilities:{}}});
            return r.status;"""
        print(node(source+"""const invoke=async()=>{"""+init+"""};
            const responses=await Promise.all(Array.from({length:4},invoke));
            assert(responses.every(v=>v===200),'refresh '+responses.join(','));
            console.log('PASS concurrent real Auth refresh');""",data))
        assert sql("select count(*) from mcp_identity.credentials where generation=1")=="1"
        try:
            sql("revoke execute on function mcp_identity.apply(text,jsonb) from mcp_delegation_runtime;")
            node(source+"const request=async()=>{"+init+"}; assert.equal(await request(),503);",data)
        finally:
            sql("grant execute on function mcp_identity.apply(text,jsonb) to mcp_delegation_runtime;")
        time.sleep(6)
        node(source+"const request=async()=>{"+init+"}; assert.equal(await request(),200);"+
            "assert.equal((await send(input,'/link',null,'DELETE')).status,204);",data)
        print("PASS identity store failure closed and restored")
    finally:
        lifetime(3600)

if action=="refresh": refresh_and_fail_closed()

def review_realm():
    # Only the disposable Keycloak H2 instance is restarted. No external realm access.
    realm=json.loads(read_secret("realm")["mcp-realm.json"])
    if any(v["clientId"]=="review-mcp" for v in realm["clients"]):
        raise SystemExit("Review realm already provisioned")
    realm["clientScopes"].append(dict(realm["clientScopes"][0],name="review.read"))
    by_id={v["clientId"]:v for v in realm["clients"]}
    for key in ["desktop","exchange"]:
        by_id[key]["optionalClientScopes"].append("review.read")
    realm["clients"].append(dict(by_id["order-mcp"],clientId="review-mcp"))
    audience=json.loads(json.dumps(by_id["exchange"]["protocolMappers"][-1]).replace("order-mcp","review-mcp"))
    by_id["exchange"]["protocolMappers"].append(audience)
    secret("realm",{"mcp-realm.json":json.dumps(realm)})
    k("scale","deployment/gateway","--replicas=1")
    k("rollout","restart","deploy/kc")
    # Use a separate synthetic trust root for the new workload. Keep all private keys in the lab.
    review_certificates()

def review_certificates():
    pki(["review"])
    review=read_secret("review-tls")
    for name in ["gateway","delegation","generic"]:
        values=read_secret(name+"-tls")
        values["ca.crt"]=read_secret("client-tls")["ca.crt"]+review["ca.crt"]
        secret(name+"-tls",values)
    review["ca.crt"]=values["ca.crt"]
    secret("review-tls",review)
    env=read_secret("adapter-env")
    env["REVIEW_WORKLOAD_KEY"]=secrets.token_hex(32)
    secret("adapter-env",env)
    secret("review-env",{"WORKLOAD":env["REVIEW_WORKLOAD_KEY"],"AUDIT":secrets.token_hex(32)})
if action=="review-realm": review_realm()
if action=="review-certs": review_certificates()

def configure_review(enabled):
    base=Path("deploy/k3s/phase2")
    rules=json.loads((base/"rules.json").read_text())
    for _ in range(55):
        if node("console.log((await fetch('https://api/realms/mcp')).status)")=="200":
            break
        time.sleep(4)
    else:
        raise RuntimeError("Keycloak did not become ready")
    public=node("console.log(JSON.stringify(await (await fetch('https://api/realms/mcp/protocol/openid-connect/certs')).json()))")
    route=(base/"route.yaml").read_text().replace("__PUBLIC_JWKS__",public).replace(
        "https://id.example.invalid/realms/mcp","https://api/realms/mcp").replace("https://mcp.example.invalid/mcp","https://gateway.test/mcp")
    conf=(base/"gateway.conf").read_text()
    generic=(base/"generic.conf").read_text()
    credentials=read_secret("generic-env")
    if enabled:
        sql("insert into mcp_private.audit_workloads values('review','visible') on conflict do nothing")
        credentials.update(Audit__Workloads__review__Key=read_secret("review-env")["AUDIT"],
                           Audit__Workloads__review__Tool="visible")
        generic=generic.replace(" listen 8444 ssl;",''' listen 8444 ssl;
 location = /internal/review-audit {
   if ($ssl_client_s_dn != "CN=review") { return 403; }
   proxy_ssl_name generic;
   proxy_pass https://127.0.0.1:8082;
 }''')
        for name,port,peer in [("review",8443,"gateway"),("api",8443,"review"),("delegation",8080,"review"),("generic",8444,"review")]:
            resource("NetworkPolicy",name+"-review",dict(podSelector=dict(matchLabels=dict(app=name)),
                policyTypes=["Ingress"],ingress=[{"from":[{"podSelector":{"matchLabels":{"app":peer}}}],"ports":[dict(port=port)]}]))
        resource("ConfigMap","review-test",data={"review.mjs":Path("tests/k3s/review.mjs").read_text()})
        c=container("review","adapter",["node","/fixture/review.mjs"],env=dict(NODE_EXTRA_CA_CERTS="/tls/ca.crt"),keys="review-env",mem=128)
        mount(c,"review-test","/fixture","configMap")
        mount(c,"review-tls","/tls")
        # Deploy only once both final delegation Pod addresses are known.
        rules.append(dict(service="review",audience="review-mcp",scope="review.read",tool="review__visible",target="get_orders",**{"from":"item"}))
        conf+="""\nserver {
 listen 127.0.0.1:1982;
 location = /mcp {proxy_pass https://review:8443;}
}
"""
        parts=list(yaml.safe_load_all(route))
        spec=parts[0]["spec"]
        spec["backendRefs"].append(dict(name="review",group="gateway.envoyproxy.io",kind="Backend",path="/mcp",
            forwardHeaders=[dict(name="X-Review-Token",backendHeader="Authorization")],toolSelector=dict(include=["visible"])))
        spec["securityPolicy"]["authorization"]["rules"].append(dict(action="Allow",
            source=dict(jwt=dict(scopes=["review.read"])),target=dict(tools=[dict(backend="review",tool="visible")]),
            cel='request.auth.jwt.claims["pilot"] == "enabled"'))
        parts.append(dict(apiVersion="gateway.envoyproxy.io/v1alpha1",kind="Backend",
            metadata=dict(name="review",namespace="default"),spec=dict(endpoints=[dict(ip=dict(address="127.0.0.1",port=1982))])))
        route=yaml.safe_dump_all(parts,sort_keys=False)
    resource("ConfigMap","routes",data={"route.yaml":route})
    resource("ConfigMap","gateway-edge",data={"nginx.conf":(base/"nginx.conf").read_text(),"locations.conf":conf})
    if not enabled:
        sql("delete from mcp_private.audit_workloads where service='review'")
        for key in ("Audit__Workloads__review__Key","Audit__Workloads__review__Tool"): credentials.pop(key,None)
        auth=read_secret("adapter-env")
        auth.pop("REVIEW_WORKLOAD_KEY",None)
        secret("adapter-env",auth)
        for name in ("gateway","delegation","generic"):
            tls=read_secret(name+"-tls")
            tls["ca.crt"]=read_secret("client-tls")["ca.crt"]
            secret(name+"-tls",tls)
    secret("generic-env",credentials)
    sidecar("generic",generic)
    k("set","env","deploy/delegation","RULES="+json.dumps(rules))
    k("rollout","status","deploy/delegation","--timeout=85s")
    if enabled:
        peers=[item["status"]["podIP"] for item in json.loads(k("get","pods","-l","app=delegation","-o","json"))["items"]
               if not item["metadata"].get("deletionTimestamp")]
        assert len(peers)==2
        c["env"].append(dict(name="PEERS",value=",".join(peers)))
        deploy("review",[c],{8443:8443})
    for target in ["generic","gateway","order"]:
        k("rollout","restart","deploy/"+target)
        k("rollout","status","deploy/"+target,"--timeout=85s")
    time.sleep(6)
    if not enabled:
        k("delete","deploy/review","svc/review","networkpolicy/review-review","networkpolicy/api-review",
          "networkpolicy/delegation-review","networkpolicy/generic-review","secret/review-env","secret/review-tls","--ignore-not-found=true")

def verify_review():
    s=read_secret("bootstrap")
    token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
               dict(USER="employee-a",PASSWORD=s["admin"],SCOPE="order.check review.read"))
    orders=sql("select o.id from public.orders o join auth.users u on u.id=o.user_id where o.status='paid' order by u.email").splitlines()
    assert len(orders)==2
    source=Path("tests/k3s/client.mjs").read_text().split("for (const u of input.users)")[0]
    traces=json.loads(node(source+"""
    assert.equal((await send(input,'/link',{email:input.email,password:input.password})).status,204);
    try {
        await rpc(input,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'review',version:'1'}});
        const names=(await rpc(input,'tools/list')).tools.map(t=>t.name);
        assert(names.length===9 && names.includes('review__visible'),'catalog '+names.length);
        const own=await tool(input,'review__visible',{item:input.orders[0]});
        assert(own.visible,'own order');
        const other=await tool(input,'review__visible',{item:input.orders[1]});
        assert(!other.visible,'cross-user disclosure');
        console.log(JSON.stringify([own.trace,other.trace]));
    } finally { await send(input,'/link',null,'DELETE'); }""",
        dict(email="alice@example.com",password=s["admin"],orders=orders,token=token)))
    import re
    assert len(set(traces))==2
    for trace in traces:
        assert re.fullmatch("[0-9a-f]{32}",trace)
        assert sql(f"""select string_agg(service||'.'||tool,',' order by service)
            from mcp_private.audit_events where trace_id='{trace}' and outcome='ok'""")=="generic.get_orders,review.visible"
    assert "PASS single-use 100" in k("logs","deploy/review","--tail=100")
    print("PASS 9 tools, 100 simultaneous redemptions on two peers, one lookup, owner isolation and both audit traces")

if action=="review-on": configure_review(True)
if action=="review-off": configure_review(False)
if action=="review": verify_review()

def refresh_candidate(name="delegation"):
    folder="adapter" if name=="delegation" else "generic"
    binary=package(folder)
    volumes=binary.pop("_vol")
    current=json.loads(k("get","deploy",name,"-o","json"))["spec"]["template"]["spec"]
    keep=[v for v in current["volumes"] if v["name"] in (folder+"-env",name+"-tls",name+"-edge")]
    pod=dict(initContainers=[binary],volumes=keep+[dict(name=n,**v) for n,v in volumes.items()])
    k("patch","deploy",name,"--type=merge","-p",json.dumps(dict(spec=dict(template=dict(spec=pod)))))
    k("rollout","status","deploy/"+name,"--timeout=85s")

if action=="upgrade": refresh_candidate()
if action=="upgrade-generic": refresh_candidate("generic")
if action=="destroy":
    import re
    if len(sys.argv)!=3 or sys.argv[2]!=ns or not re.fullmatch(r"mcp-verify-[0-9a-f]{8}",ns):
        raise SystemExit("Specify the current lab namespace explicitly")
    print(k("delete","namespace",ns,"--wait=true","--timeout=80s"))
    state.unlink()

def boundaries():
    # An ordinary client should not even open a TCP connection to any internal service.
    print(node("""import {connect} from 'node:net';
    import assert from 'node:assert/strict';
    const reachable=await Promise.all([['delegation',8080],['generic',8443],['generic',8444],['order',8443],['gateway',8443],['db',5432]]
       .map(([host,port])=>new Promise((resolve,reject)=>{
         const s=connect(port,host,()=>{s.destroy(); console.error('Error: internal port reachable '+host);resolve(host)});
         s.on('error',err=>err.code==='ENOTFOUND'?reject(err):resolve());
         s.setTimeout(3000,()=>{s.destroy();resolve()});
       })));
    assert.equal((await fetch('https://delegation:8081/healthz')).status,204);
    assert(!reachable.some(Boolean),'internal port reachable');
    console.log('PASS client restricted to public port');"""))
    actor=secrets.token_hex(24)
    query=f"select mcp_identity.apply('quota',jsonb_build_object('actor','{actor}','limit',2));"
    # Run all calls in one statement sequence so the same database counts separate requests.
    assert sql("set role lab_identity;"+query*3)=="true\ntrue\nfalse"
    assert sql("set role mcp_delegation_maintenance; select mcp_identity.cleanup();")==""
    print("PASS quota and maintenance")

def order_rollout():
    def instances():
        items=json.loads(k("get","pods","-l","app in (generic,delegation,gateway)","-o","json"))["items"]
        return sorted(p["metadata"]["uid"] for p in items if "deletionTimestamp" not in p["metadata"])
    before=instances()
    assert len(before)>=5
    k("rollout","restart","deployment/order")
    k("rollout","status","deployment/order","--timeout=80s")
    time.sleep(6)
    exercise()
    k("rollout","undo","deployment/order")
    k("rollout","status","deployment/order","--timeout=80s")
    time.sleep(6)
    exercise()
    assert instances()==before
    print("PASS isolated Order rollout and rollback without public service Pod replacements")

if action=="boundaries": boundaries()
if action=="order-rollout": order_rollout()

if action=="reload-edges":
    resource("Service","generic",dict(selector=dict(app="generic"),
        ports=[dict(name="p"+str(p),port=p,targetPort=p) for p in (8443,8444)]))
    restrict()
    for name in ["generic","order"]:
        sidecar(name,Path("deploy/k3s/phase2/"+name+".conf").read_text())
        k("rollout","restart","deploy/"+name)
        k("rollout","status","deploy/"+name,"--timeout=85s")
    time.sleep(6)

def phases():
    import re
    samples={}
    for line in k("logs","-l","app=delegation","-c","delegation","--tail=-1","--since=120s").splitlines():
        item=re.fullmatch(r"mcp_phase ([a-z._]+) (\d+)",line.strip())
        if item:
            samples.setdefault(item[1],[]).append(int(item[2])/1000)
    for label,values in sorted(samples.items()):
        values.sort()
        print(label,len(values),"median ms",round(values[len(values)//2],2),
              "p95 ms",round(values[(95*len(values)-1)//100],2))
    print("Generic tool mean + max (ms)",sql("""select count(*),round(avg(duration_ms),2),max(duration_ms)
        from mcp_private.audit_events where occurred_at>=now()-interval '120 seconds' and tool='list_orders'"""))

if action=="phases": phases()

def baseline_client(enabled):
    # Loopback sidecar only, no second Service, ingress rule, TLS credential or kube token.
    client=container("client","adapter",["node","-e","setInterval(()=>{},60000)"],mem=128,cpu=15) if enabled else {
        "name":"client","$patch":"delete"}
    patch=dict(spec=dict(template=dict(spec=dict(containers=[client]))))
    k("patch","deploy","generic","--type=strategic","-p",json.dumps(patch))
    k("rollout","status","deploy/generic","--timeout=85s")
    time.sleep(5)

if action=="bench-on": baseline_client(True)
if action=="bench-off": baseline_client(False)

if action=="auth-bench":
    secret_values=read_secret("bootstrap")
    def connections():
        return int(sql("select sessions from pg_stat_database where datname=current_database()"))
    before=connections()
    print(node("""import assert from 'node:assert/strict';
    const root='https://api/auth/v1';
    const login=await fetch(root+'/token?grant_type=password',{method:'POST',headers:{'content-type':'application/json'},
        body:JSON.stringify(input)});
    assert.equal(login.status,200);
    const {access_token}=await login.json();
    for(const c of [1,4,8]) {
        const times=[];
        const run=async()=>{
            for(let i=0;i<3;i++){
                const start=performance.now();
                const r=await fetch(root+'/user',{headers:{authorization:'Bearer '+access_token}});
                assert.equal(r.status,200);
                assert((await r.json()).id);
                times.push(Math.ceil(performance.now()-start));
            }
        };
        await Promise.all(Array.from({length:c},run));
        console.log('auth user',c,'p95',times.sort((a,b)=>a-b)[Math.ceil(times.length*.95)-1]);
    }""",dict(email="alice@example.com",password=secret_values["admin"])))
    time.sleep(2)
    print("New DB sessions including setup and probe:",connections()-before)

if action=="pool-edges":
    for name in ("order","gateway"):
        sidecar(name,Path("deploy/k3s/phase2/"+name+".conf").read_text())
        k("rollout","restart","deploy/"+name)
        k("rollout","status","deploy/"+name,"--timeout=90s")
    time.sleep(6)

SOAK_SECONDS={"smoke":90,"30m":1800,"8h":28800,"24h":86400}

def start_soak(stage):
    duration=SOAK_SECONDS[stage]
    name="soak-"+stage
    previous={"30m":"smoke","8h":"smoke","24h":"8h"}.get(stage)
    if previous:
        assert k("get","job","soak-"+previous,"-o","jsonpath={.status.succeeded}")=="1"
        subprocess.run(["node","tests/k3s/gate.mjs"],check=True)
        for mode in ("direct","read","order"):
            record=json.loads((out/(mode+".json")).read_text())
            assert record["namespace"]==ns and record["batch"]
        assert k("get","cronjob","delegation-cleanup","-o","jsonpath={.status.lastSuccessfulTime}")
    assert sql("select count(*) from public.mcp_exposed_tables where allow_write")=="0"
    assert sql("select count(*) from public.orders where status='other_tenant'")=="2"
    assert not k("get","job",name,"--ignore-not-found","-o","name")
    fixtures=[]
    for i,local in enumerate(["alice","bob"]):
        email=local+"@example.com"
        order=sql(f"""select o.id from public.orders o join auth.users u on o.user_id=u.id
            where u.email='{email}' and o.tenant_id=u.raw_app_meta_data->>'tenant_id' and o.status='paid'""")
        assert len(order)==36
        fixtures.append(dict(name=["employee-a","employee-b"][i],email=email,order=order,amount=10+i,pilot=i==0))
    secret("soak-login",{"FIXTURE_PASSWORD":read_secret("bootstrap")["admin"],"FIXTURES":json.dumps(fixtures)})
    login=Path("tests/p0/login.mjs").read_text()
    login=login.replace("const {USER,PASSWORD,SCOPE}=process.env;","export async function login(USER,PASSWORD,SCOPE){")
    login=login.replace("process.stdout.write((await response.json()).access_token);","return response.json();\n}")
    client=Path("tests/k3s/client.mjs").read_text().split("for (const u of input.users)")[0]
    resource("ConfigMap",name,data={"login.mjs":login,"client.mjs":client+"export {send,rpc,tool};",
              "soak.mjs":Path("tests/k3s/soak.mjs").read_text(),"ca.crt":read_secret("client-tls")["ca.crt"]})
    c=container("probe","adapter",["node","/source/soak.mjs"],
        dict(DURATION_SECONDS=duration,NODE_EXTRA_CA_CERTS="/source/ca.crt"),"soak-login",128,10)
    c["resources"]["limits"]["cpu"]="250m"
    c["volumeMounts"]=[dict(name="source",mountPath="/source",readOnly=True)]
    pod=dict(restartPolicy="Never",automountServiceAccountToken=False,enableServiceLinks=False,
        securityContext=dict(runAsUser=1654,runAsNonRoot=True,seccompProfile=dict(type="RuntimeDefault")),
        containers=[c],volumes=[dict(name="source",configMap=dict(name=name))])
    if os.getenv("LAB_PULL_SECRET"):
        pod["imagePullSecrets"]=[dict(name=os.environ["LAB_PULL_SECRET"])]
    resource("Job",name,dict(backoffLimit=0,activeDeadlineSeconds=duration+180,
        template=dict(metadata=dict(labels=dict(app="client",test="soak")),spec=pod)))
    print("Started",name)

if action=="soak": start_soak(sys.argv[2])

def inspector():
    import re
    import threading
    import queue
    s=read_secret("bootstrap")
    ca=read_secret("client-tls")["ca.crt"]
    source=Path("tests/k3s/client.mjs").read_text().split("for (const u of input.users)")[0]
    with subprocess.Popen(["kubectl","-n",ns,"port-forward","--address=127.0.0.1","svc/delegation",":8081"],
                          stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,text=True) as tunnel:
        try:
            ready=queue.Queue()
            threading.Thread(target=lambda:ready.put(tunnel.stdout.readline()),daemon=True).start()
            port=int(re.search(r"127\.0\.0\.1:(\d+)",ready.get(timeout=25)).group(1))
            for i,local in enumerate(("alice","bob")):
                token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
                    dict(USER=["employee-a","employee-b"][i],PASSWORD=s["admin"],SCOPE="" if i else "order.check"))
                values=dict(email=local+"@example.com",password=s["admin"],token=token)
                node(source+"assert.equal((await send(input,'/link',{email:input.email,password:input.password})).status,204)",values)
                try:
                    def invoke(*args):
                        p=subprocess.run(["node","tests/k3s/inspector.mjs"],capture_output=True,timeout=35,
                            input=json.dumps(dict(port=port,ca=ca,token=token,args=args)).encode(),
                            env={key:value for key,value in os.environ.items() if key.upper() in
                                 ("PATH","SYSTEMROOT","APPDATA","TEMP","TMP","USERPROFILE","LOCALAPPDATA")})
                        if p.returncode:
                            categories=re.findall(r"ENOTFOUND|ECONNREFUSED|HTTP \d+|CERT_[A-Z_]+|fetch failed|TypeError|ERR_[A-Z_]+|unauthorized|Unknown option",p.stderr.decode(errors="replace"))
                            raise RuntimeError(f"Inspector exit {p.returncode}, categories {categories[:3]}")
                        return p.stdout.decode().replace('\\"','"')
                    catalog=invoke("--method","tools/list")
                    names=set(re.findall(r"(?:order|generic)__[a-z_]+",catalog))
                    expected={"generic__"+x for x in ("list_tables","list_views","describe_table","get_orders",
                        "list_orders","count_orders","export_orders_csv")}
                    if not i: expected.add("order__check_order")
                    assert names==expected,len(names)
                    listing=invoke("--method","tools/call","--tool-name","generic__list_orders")
                    order=sql(f"select o.id from public.orders o join auth.users u on o.user_id=u.id where u.email='{local}@example.com' and o.status='paid'")
                    assert len(order)==36 and order in listing and len(re.findall(r'"id"\s*:',listing))==1
                    export=invoke("--method","tools/call","--tool-name","generic__export_orders_csv")
                    foreign=sql(f"select id from public.orders where id<>'{order}'")
                    assert order in export and not any(item in export for item in foreign.splitlines())
                    if not i:
                        result=invoke("--method","tools/call","--tool-name","order__check_order","--tool-arg","orderId="+order,"expectedStatus=paid")
                        assert re.search(r'"result"\s*:\s*"match"',result)
                    print("PASS MCP Inspector CLI catalog and owned read",len(names),flush=True)
                finally:
                    node(source+"assert.equal((await send(input,'/link',null,'DELETE')).status,204)",values)
        finally:
            tunnel.terminate()

if action=="inspector": inspector()

def dependency_faults():
    pki(["alert-sink","invalid-name"])
    c=container("receiver","adapter",["node","--input-type=module","-e","""
        import {readFileSync} from 'node:fs';
        import {createServer} from 'node:https';
        createServer({key:readFileSync('/tls/tls.key'),cert:readFileSync('/tls/tls.crt')},async(req,res)=>{
            if(req.method!=='POST'||req.url!=='/events')return res.writeHead(404).end();
            try {
                let body='';
                for await(const piece of req){body+=piece;if(body.length>120)throw new Error();}
                const {test,event}=JSON.parse(body);
                if(!['identity','tls'].includes(test)||!['firing','resolved'].includes(event))throw new Error();
                console.log(test,event);
                res.writeHead(204).end();
            }catch{res.writeHead(400).end();}
        }).listen(8443);"""],mem=80,cpu=10)
    mount(c,"alert-sink-tls","/tls")
    for src,dst in [("client","alert-sink"),("alert-sink","client")]:
        ingress=src=="alert-sink"
        resource("NetworkPolicy",src+"-events",dict(podSelector=dict(matchLabels=dict(app=src)),
            policyTypes=["Ingress" if ingress else "Egress"],
            **{("ingress" if ingress else "egress"):[{("from" if ingress else "to"):[
                {"podSelector":{"matchLabels":{"app":dst}}}],"ports":[dict(port=8443)]}]}))
    deploy("alert-sink",[c],{8443:8443})
    k("rollout","status","deploy/alert-sink","--timeout=65s")
    s=read_secret("bootstrap")
    token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
               dict(USER="employee-a",PASSWORD=s["admin"],SCOPE="order.check"))
    data=dict(token=token,email="alice@example.com",password=s["admin"],ca=read_secret("alert-sink-tls")["ca.crt"])
    src=Path("tests/k3s/client.mjs").read_text().split("for (const u of input.users)")[0]
    node(src+"assert.equal((await send(input,'/link',{email:input.email,password:input.password})).status,204)",data)
    def check(test,expected):
        actual=node(src+Path("tests/k3s/probe.mjs").read_text(),dict(data,test=test))
        assert actual==expected,actual
    def certificate(name):
        vol=dict(name="api-tls",secret=dict(secretName=name))
        k("patch","deploy/api","--type=strategic","-p",json.dumps(dict(spec=dict(template=dict(spec=dict(volumes=[vol]))))))
        k("rollout","status","deploy/api","--timeout=90s")
        for _ in range(24):
            time.sleep(3)
            # Prove the replacement server is actually presenting the nominated certificate.
            ready=node("""import {connect} from 'node:tls';
                const s=connect({host:'api',port:443,servername:input.name,ca:input.ca},()=>{
                    console.log(s.authorized?'ok':'bad');s.end();});
                s.on('error',()=>console.log('wait'));""",
                dict(name=name.removesuffix("-tls"),ca=read_secret(name)["ca.crt"]))
            if ready=="ok": return
        raise RuntimeError("Temporary certificate rollout failed")
    try:
        try:
            k("patch","svc/kc","--type=merge","-p",'{"spec":{"selector":{"unavailable":"yes"}}}')
            time.sleep(5)
            check("identity","firing")
        finally:
            k("patch","svc/kc","--type=merge","-p",'{"spec":{"selector":{"unavailable":null}}}')
        time.sleep(5)
        check("identity","resolved")
        try:
            certificate("invalid-name-tls")
            check("tls","firing")
        finally:
            certificate("api-tls")
        check("tls","resolved")
        assert k("logs","deploy/alert-sink","--tail=4").splitlines()==[
            "identity firing","identity resolved","tls firing","tls resolved"]
        print("PASS no data on IdP and TLS failure, recovery and four HTTPS notifications delivered")
    finally:
        node(src+"assert.equal((await send(input,'/link',null,'DELETE')).status,204)",data)

if action=="faults": dependency_faults()

def maintenance():
    if not k("get","secret","maintenance-env","--ignore-not-found","-o","name"):
        password=secrets.token_hex(32)
        sql(f"""create role lab_cleanup login password '{password}';
            grant mcp_delegation_maintenance to lab_cleanup;""")
        secret("maintenance-env",dict(PGHOST="db",PGDATABASE="postgres",PGUSER="lab_cleanup",PGPASSWORD=password))
    resource("ConfigMap","identity-db-ca",data={"ca.crt":read_secret("db-tls")["ca.crt"]})
    job,policy=yaml.safe_load_all(Path("deploy/k3s/phase2/cleanup.yaml").read_text())
    resource("NetworkPolicy","maintenance-db",dict(podSelector=dict(matchLabels=dict(app="db")),policyTypes=["Ingress"],
        ingress=[{"from":[{"podSelector":{"matchLabels":{"app":"delegation-cleanup"}}}],"ports":[dict(port=5432)]}]))
    policy["spec"]["egress"].append({"to":[{"podSelector":{"matchLabels":{"app":"db"}}}],"ports":[dict(port=5432)]})
    resource("NetworkPolicy","delegation-cleanup",policy["spec"])
    spec=job["spec"]
    spec["suspend"]=False
    pod=spec["jobTemplate"]["spec"]["template"]["spec"]
    pod["containers"][0]["image"]=images["db"]
    pod["containers"][0]["imagePullPolicy"]="IfNotPresent"
    if os.getenv("LAB_PULL_SECRET"): pod["imagePullSecrets"]=[dict(name=os.environ["LAB_PULL_SECRET"])]
    resource("CronJob","delegation-cleanup",spec)
    run="maintenance-"+secrets.token_hex(4)
    k("create","job",run,"--from=cronjob/delegation-cleanup")
    k("wait","job/"+run,"--for=condition=complete","--timeout=65s")
    print("PASS scheduled maintenance configuration and TLS-restricted login")

if action=="maintenance": maintenance()

def monitor(stage):
    seconds=SOAK_SECONDS[stage]
    name="soak-"+stage
    uid=json.loads(state.read_text())["uid"]
    over=0
    checks=0
    deadline=time.monotonic()+seconds+600
    high=[0,0]
    while time.monotonic()<deadline:
        assert k("get","ns",ns,"-o","jsonpath={.metadata.uid}")==uid
        job=json.loads(k("get","job",name,"-o","json"))
        assert job["spec"]["activeDeadlineSeconds"]==seconds+180
        if job["status"].get("failed"):
            raise RuntimeError("Soak failed, inspect numeric log")
        if job["status"].get("succeeded")==1:
            rows=k("logs","job/"+name,"--tail=-1").splitlines()
            assert rows[-1].startswith("PASS ")
            records=[json.loads(line.split(" ",1)[1]) for line in rows if line.startswith(("WINDOW ","PASS "))]
            last=records[-1]
            assert last["seconds"]>=seconds and last["calls"]>=seconds*.95
            assert sum(r["read"]["n"]+r["order"]["n"] for r in records)==last["calls"]
            for route,limit in [("read",500),("order",2000)]:
                last[route]=dict(n=sum(r[route]["n"] for r in records),
                    max_window_p95=max(r[route]["p95"] for r in records if r[route]["n"]>=10))
                assert last[route]["max_window_p95"]<=limit
            print(name,"complete",json.dumps(last),flush=True)
            (out/(name+".json")).write_text(json.dumps(last))
            return
        lines=k("top","nodes","--no-headers",check=False).splitlines()
        if lines:
            cpu=max(int(row.split()[2].rstrip("%")) for row in lines)
            mem=max(int(row.split()[4].rstrip("%")) for row in lines)
            high=[max(high[0],cpu),max(high[1],mem)]
            over=over+1 if cpu>=85 or mem>=90 else 0
        else: over+=1
        if over>=3:
            # This lab is disposable. Suspend only its own Job, never a cluster service.
            k("patch","job",name,"--type=merge","-p",'{"spec":{"suspend":true}}')
            raise RuntimeError("Node pressure or missing metrics; lab probe suspended")
        if checks%30==0:
            print(name,"checks",checks,"peak cpu and memory %",high,flush=True)
        checks+=1
        time.sleep(60 if seconds>90 else 5)
    raise RuntimeError("Job monitoring deadline")

if action=="monitor": monitor(sys.argv[2])

if action=="defaults":
    assert not k("get","pods","-l","test=soak","--field-selector=status.phase=Running","-o","name")
    assert sql("select count(*) from public.mcp_exposed_tables where allow_write")=="0"
    k("set","env","deploy/delegation","RENEW_SESSIONS=false","PERMITS_PER_MINUTE=60","Telemetry__Profile=false")
    k("rollout","status","deploy/delegation","--timeout=90s")
    exercise()
    concurrency()
    cross()
    boundaries()
    import re
    for name in ("delegation","gateway","generic","order"):
        lines=k("logs","-l","app="+name,"--all-containers=true","--tail=500")
        assert not re.search(r"(?i)bearer\s+\S{12,}|eyJ[\w-]{8,}\.[\w-]+\.|password\s*[:=]\s*\S{6,}|BEGIN [A-Z ]*PRIVATE KEY",lines)
    print("PASS short sessions, read-only access and recent log sample")

def account_fixture():
    s=read_secret("bootstrap")
    token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
        dict(USER="employee-a",PASSWORD=s["admin"],SCOPE="order.check"))
    return dict(email="alice@example.com",password=s["admin"],token=token)

def entry(source,data):
    helpers=Path("tests/k3s/client.mjs").read_text().split("for (const u of input.users)")[0]
    return node(helpers+"""const link=async(reverify=false)=> (await send(input,'/link',
        {email:input.email,password:input.password,reverify})).status;
        const init=async()=> (await send(input,'/mcp',{jsonrpc:'2.0',id:1,method:'initialize',
            params:{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'recovery',version:'1'}}})).status;
        const unlink=async()=> (await send(input,'/link',null,'DELETE')).status;
        """+source,data)

def auth_outage():
    data=account_fixture()
    def port(value):
        k("set","env","deploy/api","--containers=auth","GOTRUE_API_PORT="+str(value))
        k("rollout","status","deploy/api","--timeout=90s")
        for _ in range(20):
            time.sleep(2)
            status=node("""for (const path of ['/realms/mcp','/auth/v1/health'])
                console.log(await fetch('https://api'+path,{signal:AbortSignal.timeout(3000)})
                    .then(r=>r.status,()=>0))""")
            if status.split()==["200","200" if value==9999 else "502"]: return
        raise RuntimeError("Unexpected Auth and Keycloak health")
    try:
        entry("assert.equal(await link(),204);assert.equal(await init(),200)",data)
        try:
            port(9998)
            entry("""const r=await send(input,'/mcp',{jsonrpc:'2.0',id:1,method:'initialize',
                params:{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'outage',version:'1'}}});
                assert.equal(r.status,503);assert.equal(await r.text(),'');""",data)
        finally:
            port(9999)
        entry("assert.equal(await init(),200)",data)
    finally:
        entry("await unlink()",data)
    print("PASS Auth-only failure closed, Keycloak healthy and original login recovered")

if action=="auth-down": auth_outage()

def recovery():
    data=account_fixture()
    def tenant(value):
        sql(f"""update auth.users set raw_app_meta_data=jsonb_set(raw_app_meta_data,'{{tenant_id}}','"{value}"')
            where email='alice@example.com'""")
    try:
        entry("assert.equal(await link(),204);assert.equal(await init(),200)",data)
        other=account_fixture()
        other["email"]="bob@example.com"
        entry("assert.equal(await link(true),409)",other)
        # Expired sessions must not permanently strand the original principal.
        sql("update mcp_identity.sessions set expires=now()-interval '1 minute'; select mcp_identity.cleanup()")
        tenant("changed")
        entry("assert.equal(await link(),409);assert.equal(await link(true),204);assert.equal(await init(),200)",data)
        tenant("north")
        entry("assert.equal(await init(),403);assert.equal(await link(),409);assert.equal(await link(true),204)",data)
        assert sql("select count(*) from mcp_identity.binding_events where event='suspended'")!="0"
        # Model a refresh holder dying after dispatch. Do not retry its refresh credential.
        sql("update mcp_identity.sessions set refreshing=gen_random_uuid(), refresh_started=now()-interval '40 seconds'")
        entry("assert.equal(await init(),403);assert.equal(await link(),204);assert.equal(await init(),200)",data)
        assert sql("select count(*) from mcp_identity.binding_events where event='refresh_abandoned'")!="0"
        print("PASS expired rebind, account conflict, tenant suspension, abandoned refresh recovery")
    finally:
        tenant("north")
        entry("await unlink()",data)

if action=="recovery": recovery()

def write_failures():
    import uuid
    s=read_secret("bootstrap")
    token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
        dict(USER="employee-a",PASSWORD=s["admin"],SCOPE="order.check generic.write"))
    user=dict(token=token,password=s["admin"],email="alice@example.com")
    shared=Path("tests/k3s/client.mjs").read_text().split("for (const u of input.users)")[0]
    writer=Path("tests/k3s/writes.mjs").read_text().split("const resource=")[0]
    resume=shared+"const version='2026-07-28';async function write("+writer.split("async function write(")[1]
    call="const args={id:input.resource,status:'created',amount:12},name='generic__insert_orders';"
    grant="""insert into mcp_private.tool_roles select 'https://api/auth/v1',id,'admin' from auth.users
        where email='alice@example.com' on conflict do nothing;"""
    revoke="""delete from mcp_private.tool_roles where role_name='admin' and subject in
        (select id from auth.users where email='alice@example.com');"""
    try:
        sql("update public.mcp_exposed_tables set allow_write=true where table_name='orders';"+grant)
        for disable,restore in [(revoke,grant),
                ("revoke mcp_audit_writer from mcp_audit_login","grant mcp_audit_writer to mcp_audit_login"),
                ("update public.mcp_exposed_tables set allow_write=false","update public.mcp_exposed_tables set allow_write=true where table_name='orders'")]:
            user["resource"]=str(uuid.uuid4())
            user.update(json.loads(node(shared+writer+call+"""
                const r=await write(name,args);
                assert(r.requestState);
                console.log(JSON.stringify({state:r.requestState,session:input.session}));""",user)))
            try:
                sql(disable)
                node(resume+call+"assert((await write(name,args,input.state)).isError,'write did not fail closed');",user)
                assert sql(f"""select count(*) from public.orders where id='{user['resource']}'""")=="0"
                assert sql(f"""select count(*) from mcp_private.order_operations where order_id='{user['resource']}'""")=="0"
            finally:
                sql(restore)
                entry("await unlink()",user)
        print("PASS role withdrawal, missing intent audit and write switch between rounds; no DML or receipt")
    finally:
        sql("update public.mcp_exposed_tables set allow_write=false;"+revoke)
        entry("await unlink()",user)

if action=="write-failures": write_failures()

def revoked_table():
    data=account_fixture()
    try:
        data["session"]=entry("""
            assert.equal(await link(),204);
            await rpc(input,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'roles',version:'1'}});
            assert.equal((await tool(input,'generic__list_orders',{})).length,1);
            console.log(input.session);
        """,data)
        sql("update public.mcp_exposed_tables set exposed=false where table_name='orders'")
        entry("""
            const result=await rpc(input,'tools/call',{name:'generic__list_orders',arguments:{}});
            assert(result.isError,'table withdrawal did not take effect');
        """,data)
    finally:
        sql("update public.mcp_exposed_tables set exposed=true where table_name='orders'")
        entry("await unlink()",data)
    print("PASS cached tool rejected after table removal")

if action=="withdraw": revoked_table()

def key_rotation():
    auth=read_secret("adapter-env")
    original=auth["SEAL_KEY"]
    replacement=secrets.token_hex(32)
    data=account_fixture()
    def roll(current,previous):
        secret("adapter-env",dict(auth,SEAL_KEY=current,PREVIOUS_SEAL_KEY=previous))
        k("rollout","restart","deploy/delegation")
        k("rollout","status","deploy/delegation","--timeout=100s")
    try:
        entry("assert.equal(await link(),204);assert.equal(await init(),200)",data)
        assert sql("""set role lab_identity;
            select mcp_identity.apply('keys','{"ids":[]}')""")=="false"
        # Preload on every replica before making the new writer active.
        roll(original,replacement)
        roll(replacement,original)
        entry("assert.equal(await init(),200);assert.equal(await unlink(),204);assert.equal(await link(),204)",data)
        roll(original,replacement)
        entry("assert.equal(await init(),200)",data)
    finally:
        entry("await unlink()",data)
        assert sql("select count(*) from mcp_identity.credentials")=="0"
        secret("adapter-env",auth)
        k("rollout","restart","deploy/delegation")
        k("rollout","status","deploy/delegation","--timeout=100s")
    print("PASS key pre-load, active key rotation and rollback, invalid key ring denied")

if action=="keys": key_rotation()

def release_rehearsal():
    # Apply the rendered deployment specs to the disposable lab only. Fixture services retain their ClusterIPs.
    base=list(yaml.safe_load_all(subprocess.check_output(["kubectl","kustomize","deploy/k3s/phase2"])))
    names=("generic","order","gateway","delegation")
    assert len(base)==19
    assert sql("select count(*) from public.mcp_exposed_tables where allow_write")=="0"
    snapshots={}
    def replace(name,spec):
        live=json.loads(k("get","deploy",name,"-o","json"))
        desired=dict(apiVersion="apps/v1",kind="Deployment",metadata=dict(
            name=name,namespace=ns,resourceVersion=live["metadata"]["resourceVersion"]),spec=spec)
        k("replace","--dry-run=server","-f","-",data=json.dumps(desired))
        k("replace","-f","-",data=json.dumps(desired))
        k("rollout","status","deploy/"+name,"--timeout=120s")
        print("Ready",name,flush=True)
    def add_fixture_env(c,old):
        # Keep the template defaults for quotas, feature switches and short sessions.
        allow={"DOTNET_PROCESSOR_COUNT","ISSUER","RESOURCE","WEB_CLIENT","EXCHANGE_CLIENT","AUTH_URL",
               "Auth__Supabase__Issuer","Supabase__Url","Delegation__Issuer","Delegation__JwksUrl","Delegation__ExchangeClient"}
        for field in old.get("env",[]):
            if field["name"] in allow: c.setdefault("env",[]).append(field)
    for obj in base:
        if obj["kind"]!="ConfigMap": continue
        if obj["metadata"]["name"].startswith("routes-"):
            obj["data"]["route.yaml"]=json.loads(k("get","cm","routes","-o","json"))["data"]["route.yaml"]
        resource("ConfigMap",obj["metadata"]["name"],data=obj["data"])
    try:
        for name in names:
            spec=next(o["spec"] for o in base if o["kind"]=="Deployment" and o["metadata"]["name"]==name)
            old=json.loads(k("get","deploy",name,"-o","json"))["spec"]
            snapshots[name]=old
            fixture=old["template"]["spec"]
            pod=spec["template"]["spec"]
            pod["imagePullSecrets"]=fixture.get("imagePullSecrets",[])
            pod["terminationGracePeriodSeconds"]=8
            if name in ("generic","delegation"):
                pod["initContainers"]=json.loads(json.dumps(fixture["initContainers"]))
                for init in pod["initContainers"]:
                    init["securityContext"]["runAsUser"]=1654
                mounts={v["name"] for init in pod["initContainers"] for v in init["volumeMounts"]}
                pod["volumes"].extend(v for v in fixture["volumes"] if v["name"] in mounts)
            for c in pod["containers"]:
                key=c["name"]
                alias={"gateway":"router","postgrest":"rest"}.get(key,key)
                actual=next(item for item in fixture["containers"] if item["name"]==alias)
                c["image"]=actual["image"]
                c["imagePullPolicy"]="IfNotPresent"
                c["resources"]=actual["resources"]
                c["securityContext"]["runAsUser"]=1654
                if key in ("generic","delegation"):
                    c["command"]=actual["command"]
                    c["volumeMounts"].append(dict(name="work",mountPath="/work",readOnly=True))
                add_fixture_env(c,actual)
            replace(name,spec)
        exercise()
        cross()
        boundaries()
        print("PASS four Kustomize deployment templates with lab overlays",flush=True)
    finally:
        for name in reversed(snapshots):
            replace(name,snapshots[name])
        exercise()
        print("PASS rollback to original isolated configuration")

if action=="release": release_rehearsal()

def live_authorization():
    # Duplicate ownership and missing tenant cases supplement the two paid rows and wrong-tenant rows.
    data=account_fixture()
    sql("""insert into public.orders(user_id,tenant_id,status,amount)
        select id, null, 'no_tenant', 999 from auth.users where email='alice@example.com'
        union all select id, 'north', 'other_owner', 999 from auth.users where email='bob@example.com'""")
    try:
        exercise()
    finally:
        sql("delete from public.orders where status in ('no_tenant','other_owner')")
    # Keycloak sign-out must affect the already-linked token at the next request.
    login=Path("tests/p0/login.mjs").read_text().replace("process.stdout.write((await response.json()).access_token);",
        "process.stdout.write(JSON.stringify(await response.json()));")
    pair=json.loads(node("Object.assign(process.env,input);\n"+login,
        dict(USER="employee-a",PASSWORD=data["password"],SCOPE="order.check")))
    auth=dict(data,token=pair["access_token"],refresh=pair["refresh_token"])
    try:
        entry("""
            assert.equal(await link(),204);
            assert.equal(await init(),200);
            const logout=await fetch('https://api/realms/mcp/protocol/openid-connect/logout',{
              method:'POST',redirect:'error',body:new URLSearchParams({client_id:'desktop',refresh_token:input.refresh})});
            assert(logout.ok,'logout '+logout.status);
            assert([401,403].includes(await init()),'token accepted after logout');
        """,auth)
    finally:
        entry("assert.equal(await link(),204);await unlink()",data)
    print("PASS same tenant foreign owner, absent tenant, revocation at IdP with original bearer")

if action=="live-auth": live_authorization()

def session_swap():
    first=account_fixture()
    token=node("Object.assign(process.env,input);\n"+Path("tests/p0/login.mjs").read_text(),
        dict(USER="employee-b",PASSWORD=first["password"],SCOPE=""))
    second=dict(token=token,email="bob@example.com",password=first["password"])
    try:
        for user in (first,second):
            user["session"]=entry("""
                assert.equal(await link(),204);
                await rpc(input,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'sessions',version:'1'}});
                assert(input.session);
                console.log(input.session);
            """,user)
        for user,other in ((first,second),(second,first)):
            entry("""
                const r=await send(input,'/mcp',{jsonrpc:'2.0',id:1,method:'tools/list',params:{}},'POST',
                    {'mcp-session-id':input.foreign,'mcp-protocol-version':'2025-11-25'});
                assert([400,401,403,404].includes(r.status),'wrong session HTTP '+r.status);
                const list=await rpc(input,'tools/list');
                assert.equal(list.tools.length,input.count);
            """,dict(user,foreign=other["session"],count=8 if user is first else 7))
    finally:
        for user in (first,second): entry("await unlink()",user)
    print("PASS wrong session rejected in both directions")

if action=="sessions": session_swap()

def order_unavailable():
    data=account_fixture()
    try:
        data["session"]=entry("""
            assert.equal(await link(),204);
            await rpc(input,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'outage',version:'1'}});
            assert.equal((await rpc(input,'tools/list')).tools.length,8);
            console.log(input.session);
        """,data)
        k("scale","deploy/order","--replicas=0")
        k("wait","pod","-l","app=order","--for=delete","--timeout=70s",check=False)
        assert not k("get","pods","-l","app=order","-o","name")
        entry(r"""
            const rows=await tool(input,'generic__list_orders',{});
            assert.equal(rows.length,1);
            const r=await send(input,'/mcp',{jsonrpc:'2.0',id:2,method:'tools/call',
                params:{name:'order__check_order',arguments:{orderId:rows[0].id,expectedStatus:'paid'}}},'POST',
                {'mcp-session-id':input.session,'mcp-protocol-version':'2025-11-25'});
            const text=await r.text();
            assert(!text.includes(rows[0].id)&&!text.includes(input.token));
            assert(r.status>=500 || (r.status===200 && /"error"|"isError"\s*:\s*true/.test(text)));
        """,data)
    finally:
        k("scale","deploy/order","--replicas=1")
        k("rollout","status","deploy/order","--timeout=90s")
        time.sleep(6)
        entry("await unlink()",data)
    exercise()
    print("PASS generic reads during Order outage, safe failure and restored checks")

if action=="order-down": order_unavailable()

def quota_across_replicas():
    data=account_fixture()
    hosts=[p["status"]["podIP"] for p in json.loads(k("get","pods","-l","app=delegation","-o","json"))["items"]
           if not p["metadata"].get("deletionTimestamp")]
    assert len(hosts)==2
    try:
        data["session"]=entry("""
            assert.equal(await link(),204);
            await rpc(input,'initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'quota',version:'1'}});
            console.log(input.session);
        """,data)
        assert sql("select count(*) from mcp_identity.sessions")=="1"
        limit=int(k("get","deploy","delegation","-o",'jsonpath={.spec.template.spec.containers[0].env[?(@.name=="PERMITS_PER_MINUTE")].value}'))
        if int(sql("select floor(extract(epoch from now()))::int % 60"))>48: time.sleep(12)
        sql(f"""insert into mcp_identity.quotas(actor,minute,hits)
            select b.actor,floor(extract(epoch from now())/60),{limit-1} from mcp_identity.bindings b
            join mcp_identity.sessions s on s.binding=b.id
            on conflict(actor) do update set minute=excluded.minute,hits=excluded.hits""")
        source=Path("tests/k3s/cross.mjs").read_text().split("const login=")[0].replace(
            "headers:{host:", "headers:{'mcp-session-id':input.session,'mcp-protocol-version':'2025-11-25',host:")
        node(source+"""
            const call={jsonrpc:'2.0',id:2,method:'tools/call',params:{name:'generic__list_orders',arguments:{}}};
            assert.equal(await send(0,'/mcp',call),200);
            assert.equal(await send(1,'/mcp',call),429);
        """,dict(data,hosts=hosts))
    finally:
        sql("delete from mcp_identity.quotas where actor in (select actor from mcp_identity.bindings)")
        entry("await unlink()",data)
    print("PASS shared quota with two calls at the preseeded boundary")

if action=="quota": quota_across_replicas()
