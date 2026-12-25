"""Protected runner library for image-only releases. Never import business code.

The operator supplies verified observations, approval digests and a durable,
access-controlled SQLite database per environment. No registry or cluster credentials.
"""
import copy
import hashlib
import json
import re
import sqlite3
from pathlib import Path


def encode(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), allow_nan=False, ensure_ascii=False)


def digest(value):
    return hashlib.sha256(encode(value).encode()).hexdigest()


def require(condition, message):
    if not condition:
        raise ValueError(message)


def check_digest(value):
    require(isinstance(value, str) and re.fullmatch("[0-9a-f]{64}", value), "expected sha256")


def check_image(value):
    require(re.fullmatch(r"[^\s@]+@sha256:[0-9a-f]{64}", value), "immutable image required")


POLICY = json.loads((Path(__file__).resolve().parents[1]/"catalog/business/isolation.v1.json").read_bytes())


UNIT = json.loads((Path(__file__).resolve().parents[1]/"catalog/business/isolation.tool-v1.json").read_bytes())


def is_unit(name):
    return re.fullmatch("[a-z][a-z0-9]{0,18}unit[12]", name) is not None


def isolation(services):
    names = sorted(services)
    w = POLICY["workload"]
    units = [n for n in names if is_unit(n)]
    require(len(names) == len(set(names)) and all(n[:-1]+("2" if n.endswith("1") else "1") in units for n in units)
            and UNIT["strategy"] == "Recreate" and UNIT["maxSurge"] == 0 and UNIT["replicas"] == 1
            and UNIT["maxConcurrent"] == 1 and UNIT["permitsPerMinute"] == 6, "B15 tool isolation profile")
    pods = (len(names)-len(units))*(w["replicas"]+w["maxSurge"])
    peak = pods*w["maxConcurrent"] + len(units)*UNIT["maxConcurrent"]
    rate = pods*w["permitsPerMinute"] + 2*len(units)*UNIT["permitsPerMinute"]
    require(POLICY["version"] == 1 and POLICY["reserved"] > 0 and POLICY["reservedPerMinute"] > 0
            and peak+POLICY["reserved"] <= min(POLICY["pool"], POLICY["genericConcurrency"])
            and rate+POLICY["reservedPerMinute"] <= POLICY["genericPerMinute"],
            "B15 shared capacity exceeded")
    return dict(policy=copy.deepcopy(POLICY), services=names, peak=peak,
                **(dict(units=units, unit=copy.deepcopy(UNIT), rate=rate) if units else {}))


def _env(container, key, expected):
    entries = [e for e in container["env"] if e["name"].replace(":","__").lower() == key.lower()]
    require(entries == [dict(name=key, value=str(expected))], "B15 environment drift: "+key)


def _app(spec, name):
    matches = [c for c in spec["template"]["spec"]["containers"] if c["name"] == name]
    require(len(matches)==1, "B15 ambiguous container")
    return matches[0]


def check_workload(spec, name):
    w = UNIT if is_unit(name) else POLICY["workload"]
    strategy = spec.get("strategy", {})
    require(spec.get("replicas")==w["replicas"] and (strategy == {"type":w["strategy"]} if is_unit(name) else
            strategy.get("type","RollingUpdate")=="RollingUpdate"
            and strategy.get("rollingUpdate")==dict(maxSurge=w["maxSurge"],maxUnavailable=0)),
            "B15 replica or surge drift")
    pod = spec["template"]["spec"]
    app = _app(spec,name)
    require(not any(app.get(k) for k in ("args","command","envFrom")) and not pod.get("initContainers")
            and len(pod["containers"])==2 and app["resources"]["limits"]==dict(cpu=w["cpu"],memory=w["memory"]),
            "B15 resource limits or overrides")
    _env(app,"RateLimit__Enabled","true")
    _env(app,"RateLimit__MaxConcurrent",w["maxConcurrent"])
    _env(app,"RateLimit__PermitsPerMinute",w["permitsPerMinute"])
    _env(app,"SecretsDirectory","/identity")
    keys = [v["secret"].get("items") for v in pod["volumes"] if v["name"]=="keys"]
    require(keys == [[dict(key="Delegation__"+k,path="Delegation__"+k) for k in
                     ("Issuer","JwksUrl","ExchangeClient")]],"B15 unbounded secret projection")


def check_live(state, objects):
    """Trusted collector supplies the full rollout snapshot. Never trust a candidate's declared cap."""
    check_state(state)
    deployments = [o for o in objects if o["kind"]=="Deployment"]
    require(not any(o["kind"]=="HorizontalPodAutoscaler" for o in objects), "B15 unbudgeted autoscaling")
    registered = {item["deployment"] for item in state["services"].values()}
    for obj in deployments:
        if obj["metadata"]["name"] in registered:
            continue
        for c in obj["spec"]["template"]["spec"]["containers"]:
            require(not any(e["name"].lower()=="delegation__workloadkey" for e in c.get("env",[])),
                    "B15 unregistered business deployment")
    def spec(name):
        targets = [o for o in deployments if o["metadata"]["name"]==name]
        require(len(targets)==1,"B15 missing or ambiguous deployment: "+name)
        return targets[0]
    shared = spec("generic")["spec"]
    _env(_app(shared,"postgrest"),"PGRST_DB_POOL",POLICY["pool"])
    generic = _app(shared,"generic")
    _env(generic,"RateLimit__Enabled","true")
    _env(generic,"RateLimit__MaxConcurrent",POLICY["genericConcurrency"])
    _env(generic,"RateLimit__PermitsPerMinute",POLICY["genericPerMinute"])
    keysets = [v["secret"].get("items",[]) for v in shared["template"]["spec"]["volumes"] if v["name"]=="keys"]
    require(len(keysets)==1 and keysets[0] and all("ratelimit" not in k["path"].lower() for k in keysets[0]),
            "B15 unbounded Generic secret projection")
    for item in state["services"].values():
        target = spec(item["deployment"])
        check_workload(target["spec"],item["container"])
        running = [o for o in objects if o["kind"]=="Pod" and
                   o["metadata"].get("labels",{}).get("app")==item["deployment"]]
        if running:
            w = UNIT if is_unit(item["deployment"]) else POLICY["workload"]
            require(len(running)<=w["replicas"]+w["maxSurge"],"B15 excess live Pods including drain")
            for pod in running:
                check_workload(dict(target["spec"],template=pod),item["container"])
        pod = target["spec"]["template"]["spec"]
        edge = _app(target["spec"],"edge")
        require(any(m.get("readOnly") and m["name"]=="edge" and m["mountPath"]=="/config"
                    for m in edge.get("volumeMounts",[])), "B15 edge mount")
        names = [v["configMap"]["name"] for v in pod["volumes"] if v["name"]=="edge"]
        proxies = [o["data"] for o in objects if o["kind"]=="ConfigMap" and o["metadata"]["name"] in names]
        require(len(names)==len(proxies)==1, "B15 missing workload proxy")
        name = item["deployment"]
        template = Path(__file__).resolve().parents[1]/"deploy/k3s/business/service.conf"
        prefix = template.read_text(encoding="utf8").replace("__SERVICE__",name).split("__AUDIT_LOCATIONS__")[0]
        require(proxies[0]["locations.conf"].startswith(prefix) and
                "proxy_next_upstream off;" in proxies[0]["nginx.conf"],"B15 workload proxy drift")
        actual,_,image = deployment_spec(target,item)
        require(actual==item["spec"] and image==item["image"],"B15 live service drift")


def check_state(state):
    require(encode(state.get("isolation"))==encode(isolation(state["services"])), "B15 isolation evidence mismatch")
    require(set(state) == {"isolation", "environment", "revision", "epoch", "manifest", "active", "platform", "services"},
            "incomplete platform observation")
    require(isinstance(state["environment"], str) and re.fullmatch("[a-z][a-z0-9-]{0,47}", state["environment"]) and
            type(state["revision"]) is int and state["revision"] > 0, "environment or revision")
    epoch = state["epoch"]
    require(epoch is None or type(epoch) is int and epoch >= 0, "epoch")
    for field in ("manifest", "active", "platform"):
        check_digest(state[field])
    seen = {"generic", "delegation", "gateway", "edge", "postgrest"}
    for name, item in state["services"].items():
        require(set(item) == {"deployment", "container", "image", "contract", "rights", "sdk", "spec"},
                "incomplete service observation")
        require(re.fullmatch("[a-z][a-z0-9]{0,23}", name) and item["deployment"] and item["container"]
                and item["deployment"] not in seen,
                "one workload per registered business service")
        require(name == item["deployment"] == item["container"] or not any(is_unit(n) for n in (name,item["deployment"],item["container"])), "B15 unit identity drift")
        seen.add(item["deployment"])
        for key in ("contract", "rights", "sdk", "spec"):
            check_digest(item[key])
        check_image(item["image"])


def deployment_spec(deployment, item):
    require(deployment["kind"] == "Deployment" and deployment["metadata"]["name"] == item["deployment"],
            "deployment mismatch")
    spec = copy.deepcopy(deployment["spec"])
    containers = spec["template"]["spec"]["containers"]
    indices = [i for i, c in enumerate(containers) if c["name"] == item["container"]]
    require(len(indices) == 1, "ambiguous application container")
    index = indices[0]
    image = containers[index].pop("image")
    return digest(spec), index, image


def image_patch(plan, deployment):
    require(plan["kind"] in ("release", "rollback"), "not a rule plan")
    name = plan["service"]
    item = plan["before"]["services"][name]
    check_state(plan["before"])
    check_workload(deployment["spec"],item["container"])
    spec, index, image = deployment_spec(deployment, item)
    require(spec == item["spec"] and image == item["image"], "live deployment drift")
    path = f"/spec/template/spec/containers/{index}/"
    return [dict(op="test", path="/metadata/" + key, value=deployment["metadata"][key])
            for key in ("uid", "resourceVersion")] + [
        dict(op="test", path=path + "name", value=item["container"]),
        dict(op="test", path=path + "image", value=image),
        dict(op="replace", path=path + "image", value=plan["after"]["services"][name]["image"])]


class Ledger:
    def __init__(self, path):
        self.db = sqlite3.connect(path)
        self.db.execute("""CREATE TABLE IF NOT EXISTS journal(
            seq INTEGER PRIMARY KEY, id TEXT UNIQUE NOT NULL, body TEXT NOT NULL,
            approval TEXT NOT NULL, receipt TEXT)""")

    def pending(self):
        row = self.db.execute("SELECT id, body FROM journal WHERE receipt IS NULL").fetchone()
        if row:
            plan = json.loads(row[1])
            require(row[0] == digest(plan), "damaged journal")
            return plan

    def head(self):
        row = self.db.execute("SELECT id,body,receipt FROM journal ORDER BY seq DESC LIMIT 1").fetchone()
        if not row:
            return None
        key, body, receipt = row
        plan = json.loads(body)
        require(digest(plan) == key and receipt, "pending or inconsistent plan: reconcile first")
        return plan

    def migrate(self, verified, approval):
        check_state(verified)
        require(approval and not self.head(), "initial migration only")
        plan = dict(seq=1, kind="migration", after=verified, previous=None)
        with self.db:
            self.db.execute("INSERT INTO journal VALUES(1,?,?,?,?)",
                            (digest(plan), encode(plan), approval, digest(verified)))

    def propose(self, observed, service, image, commit, version, evidence, rollback=None):
        head = self.head()
        check_state(observed)
        require(head and head["after"] == observed, "platform or business drift")
        require(service in observed["services"], "unregistered business service")
        check_image(image)
        check_digest(evidence)
        require(re.fullmatch("[a-f0-9]{40}", commit) and version.strip(), "source or version")
        after = copy.deepcopy(observed)
        target = after["services"][service]
        require(target["image"].split("@")[1] != image.split("@")[1], "same image")
        target["image"] = image
        if rollback is not None:
            row = self.db.execute("SELECT body,id FROM journal WHERE seq=? AND receipt IS NOT NULL",
                                  (rollback,)).fetchone()
            require(row and digest(json.loads(row[0])) == row[1], "unknown rollback")
            prior = json.loads(row[0])["after"]
            require(prior["services"].get(service) == target and prior["active"] == observed["active"]
                    and prior["epoch"] == observed["epoch"] and prior["manifest"] == observed["manifest"],
                    "incompatible rollback")
        return dict(seq=head["seq"] + 1, kind="rollback" if rollback is not None else "release",
                    previous=digest(head), before=observed, after=after, service=service, commit=commit,
                    version=version, evidence=evidence, rollback=rollback)

    def platform(self, observed, candidate, evidence):
        """Compose only retained compatible services. Explicitly review the resulting plan."""
        head = self.head()
        check_state(observed)
        require(head and head["after"] == observed, "stale platform base")
        check_state(candidate)
        # Old and new service sets can coexist until the predecessor drains.
        isolation(set(observed["services"]) | set(candidate["services"]))
        check_digest(evidence)
        require(candidate["environment"] == observed["environment"] and
                candidate["revision"] > observed["revision"] and candidate["manifest"] != observed["manifest"],
                "expected a new platform revision")
        require(observed["active"] != candidate["active"], "expected a new policy digest")
        if observed["epoch"] is not None:
            require(candidate["epoch"] is not None and candidate["epoch"] > observed["epoch"], "epoch regression")
        after = copy.deepcopy(candidate)
        for name, item in after["services"].items():
            prior = observed["services"].get(name)
            if prior:
                for key in ("deployment", "container", "contract", "rights", "sdk"):
                    require(prior[key] == item[key], "incompatible platform: require separate migration")
                item["image"] = prior["image"]
        return dict(seq=head["seq"] + 1, kind="platform", previous=digest(head), before=observed,
                    after=after, candidate=candidate, evidence=evidence)

    def begin(self, plan, observed, approved_id, approval):
        """Recompute under a write lock. Return only the approved, persisted plan."""
        with self.db:
            self.db.execute("BEGIN IMMEDIATE")
            if plan["kind"] == "platform":
                expected = self.platform(observed, plan["candidate"], plan["evidence"])
            else:
                service = plan["service"]
                expected = self.propose(observed, service, plan["after"]["services"][service]["image"],
                                        plan["commit"], plan["version"], plan["evidence"], plan["rollback"])
            require(approval and digest(expected) == approved_id == digest(plan), "approval or plan mismatch")
            self.db.execute("INSERT INTO journal VALUES(?,?,?,?,NULL)",
                            (expected["seq"], approved_id, encode(expected), approval))
        return expected

    def reconcile(self, key, observed, receipt=None):
        """Never retry writes automatically. A post-deploy probe receipt is mandatory."""
        with self.db:
            self.db.execute("BEGIN IMMEDIATE")
            row = self.db.execute("SELECT id,body,receipt FROM journal ORDER BY seq DESC LIMIT 1").fetchone()
            require(row and row[0] == key, "stale plan")
            plan = json.loads(row[1])
            require(digest(plan) == key, "damaged journal")
            if not row[2] and observed == plan["before"]:
                return "not-applied"
            require(observed == plan["after"], "conflict: freeze and investigate")
            if not row[2]:
                check_digest(receipt)
                self.db.execute("UPDATE journal SET receipt=? WHERE id=?", (receipt, key))
            return "active"


def unique(pairs):
    result = dict(pairs)
    require(len(result) == len(pairs), "duplicate key")
    return result


def run(ledger, request):
    """Trusted operator protocol. Only begin emits a patch, never an activation command."""
    action = request["action"]
    if action == "status":
        pending = ledger.pending()
        return {"pending": pending, "active": None if pending else ledger.head()}
    observed = request["observed"]
    check_live(observed,request.get("objects",[]))
    if action == "migrate":
        ledger.migrate(observed, request["approval"])
        return ledger.head()
    if action == "platform":
        check_live(request["candidate"]["candidate"],request.get("candidateObjects",[]))
    if action in ("propose", "platform"):
        operation = ledger.propose if action == "propose" else ledger.platform
        plan = operation(observed, **request["candidate"])
        return {"plan": plan, "id": digest(plan)}
    if action == "begin":
        plan = request["plan"]
        if plan["kind"] != "platform":
            require(request["deployment"] in request["objects"],"B15 target must match live snapshot")
        if plan["kind"]=="platform":
            check_live(plan["candidate"],request.get("candidateObjects",[]))
        # Validate the live object before opening a pending entry.
        patch = None if plan["kind"] == "platform" else image_patch(plan, request["deployment"])
        approved = ledger.begin(plan, observed, request["approvedId"], request["approval"])
        return {"id": digest(approved), "after": approved["after"], "patch": patch}
    if action == "reconcile":
        return {"status": ledger.reconcile(request["id"], observed, request.get("receipt"))}
    raise ValueError("unsupported operator action")


if __name__ == "__main__":
    import sys
    from contextlib import closing

    if len(sys.argv) != 2:
        raise SystemExit("business_release.py protected-journal.db < trusted-request.json")
    try:
        request = json.load(sys.stdin, object_pairs_hook=unique)
        ledger = Ledger(sys.argv[1])
        with closing(ledger.db):
            print(encode(run(ledger, request)))
    except (KeyError, TypeError, ValueError, sqlite3.Error) as error:
        raise SystemExit("BLOCKED: " + str(error)) from None
