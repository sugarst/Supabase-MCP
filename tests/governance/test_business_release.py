import copy
import tempfile
import unittest
from pathlib import Path

from tools.business_release import Ledger, deployment_spec, digest, image_patch, run, isolation, check_live

A, B = ["registry/test@sha256:" + ch * 64 for ch in "ab"]


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.path = Path(temp.name) / "journal.db"
        self.ledger = self.connect()
        self.obj = dict(kind="Deployment", metadata=dict(name="target", uid="p", resourceVersion="9"),
                        spec=dict(replicas=1,strategy=dict(rollingUpdate=dict(maxSurge=1,maxUnavailable=0)),
                          template=dict(spec=dict(containers=[
                            dict(name="edge",image=A,volumeMounts=[
                                dict(name="edge",mountPath="/config",readOnly=True)]),
                            dict(name="app",image=A,
                                resources=dict(limits=dict(cpu="1",memory="512Mi")),
                                env=[dict(name="RateLimit__Enabled",value="true"),
                                     dict(name="RateLimit__MaxConcurrent",value="1"),
                                     dict(name="RateLimit__PermitsPerMinute",value="12"),
                                     dict(name="SecretsDirectory",value="/identity")])],
                            volumes=[dict(name="edge",configMap=dict(name="target-edge")),
                                     dict(name="keys",secret=dict(items=[
                                dict(key="Delegation__"+k,path="Delegation__"+k)
                                for k in ("Issuer","JwksUrl","ExchangeClient")]))]))))
        item = dict(deployment="target", container="app", image=A, contract=digest(1),
                    rights=digest(2), sdk=digest(3))
        item["spec"] = deployment_spec(self.obj, item)[0]
        self.state = dict(environment="lab", manifest=digest(4), revision=1, epoch=14,
                          active=digest(5), platform=digest(6),
                          services=dict(biz=item, other=dict(item, deployment="other")))
        self.state["isolation"]=isolation(self.state["services"])
        shared = dict(kind="Deployment",metadata=dict(name="generic"),spec=dict(template=dict(spec=dict(
            containers=[dict(name="generic",env=[
                dict(name="RateLimit__Enabled",value="true"),dict(name="RateLimit__MaxConcurrent",value="16"),
                dict(name="RateLimit__PermitsPerMinute",value="60")]),
                dict(name="postgrest",env=[dict(name="PGRST_DB_POOL",value="6")])]))))
        shared["spec"]["template"]["spec"]["volumes"] = [
            dict(name="keys",secret=dict(items=[dict(path="Audit__ConnectionString")]))]
        other = copy.deepcopy(self.obj)
        other["metadata"]["name"]="other"
        other["spec"]["template"]["spec"]["volumes"][0]["configMap"]["name"]="other-edge"
        self.state["services"]["other"]["spec"]=deployment_spec(other,self.state["services"]["other"])[0]
        self.objects = [self.obj,other,shared]
        template = (Path(__file__).resolve().parents[2]/"deploy/k3s/business/service.conf").read_text(encoding="utf8")
        for name in ("target","other"):
            self.objects.append(dict(kind="ConfigMap",metadata=dict(name=name+"-edge"),
                data={"locations.conf":template.replace("__SERVICE__",name),"nginx.conf":"proxy_next_upstream off;"}))
        self.ledger.migrate(self.state, "approved archive")
        self.plan = self.ledger.propose(self.state, "biz", B, "c"*40, "v2", digest(7))

    def connect(self):
        ledger = Ledger(self.path)
        self.addCleanup(ledger.db.close)
        return ledger

    def complete(self, plan):
        key = digest(plan)
        self.ledger.begin(plan, plan["before"], key, "review")
        self.assertEqual("active", self.ledger.reconcile(key, plan["after"], digest(8)))
        return self.ledger.head()["after"]

    def test_minimal_patch(self):
        ops = image_patch(self.plan, self.obj)
        self.assertEqual(["test"]*4 + ["replace"], [o["op"] for o in ops])
        self.assertEqual(dict(op="replace", path="/spec/template/spec/containers/1/image", value=B), ops[-1])
        self.obj["spec"]["template"]["spec"]["containers"][0]["image"] = B
        with self.assertRaises(ValueError):
            image_patch(self.plan, self.obj)

    def test_observations_and_approval_must_match(self):
        for key in ("active", "platform", "manifest", "epoch", "revision", "environment"):
            with self.subTest(key=key), self.assertRaises(ValueError):
                self.ledger.begin(self.plan, dict(self.state, **{key: 55}), digest(self.plan), "ok")
        for key in ("sdk", "contract", "rights", "image", "spec"):
            state = copy.deepcopy(self.state)
            state["services"]["other"][key] = digest(55)
            with self.subTest(key=key), self.assertRaises(ValueError):
                self.ledger.begin(self.plan, state, digest(self.plan), "ok")
        bad = copy.deepcopy(self.plan)
        bad["after"]["services"]["other"]["image"] = B
        for approval in (digest(bad), digest(0)):
            with self.assertRaises(ValueError):
                self.ledger.begin(bad, self.state, approval, "ok")

    def test_only_registered_immutable_targets(self):
        for svc, ref in [("platform", B), ("biz", "image:latest"), ("biz", A)]:
            with self.assertRaises(ValueError):
                self.ledger.propose(self.state, svc, ref, "a"*40, "v", digest(9))

    def test_pending_survives_restart_and_blocks_concurrent_writer(self):
        key = digest(self.plan)
        other = self.connect()
        self.ledger.begin(self.plan, self.state, key, "review")
        with self.assertRaises(ValueError):
            other.begin(self.plan, self.state, key, "duplicate")
        self.assertEqual("not-applied", other.reconcile(key, self.state))
        for state in [dict(self.state, epoch=15), self.plan["after"]]:
            with self.assertRaises(ValueError):
                other.reconcile(key, state)
        self.assertEqual("active", other.reconcile(key, self.plan["after"], digest(9)))
        self.assertEqual("active", self.ledger.reconcile(key, self.plan["after"]))
        with self.assertRaises(ValueError):
            other.begin(self.plan, self.state, key, "obsolete")

    def test_rollback_then_platform_with_stale_template_and_retirement(self):
        live = self.complete(self.plan)
        back = self.ledger.propose(live, "biz", A, "d"*40, "v1", digest(8), rollback=1)
        self.assertEqual(3, back["seq"])
        current = self.complete(back)
        candidate = dict(live, revision=2, manifest=digest(9), active=digest(10), epoch=15,
                         services={"biz": live["services"]["biz"]})
        candidate["isolation"]=isolation(candidate["services"])
        plan = self.ledger.platform(current, candidate, digest(11))
        result = self.complete(plan)
        self.assertEqual(["biz"], list(result["services"]))
        self.assertEqual(A, result["services"]["biz"]["image"])
        self.assertEqual(B, candidate["services"]["biz"]["image"])
        with self.assertRaises(ValueError):
            self.ledger.propose(result, "biz", B, "d"*40, "v2", digest(12), rollback=2)

    def test_platform_never_silently_reverts_active_image(self):
        live = self.complete(self.plan)
        next_state = dict(self.state, revision=2, manifest=digest(9), active=digest(10), epoch=15)
        plan = self.ledger.platform(live, next_state, digest(10))
        self.assertEqual(B, plan["after"]["services"]["biz"]["image"])
        next_state["services"]["biz"]["rights"] = digest(77)
        with self.assertRaises(ValueError):
            self.ledger.platform(live, next_state, digest(10))

    def test_shared_capacity_and_live_budget_are_mandatory(self):
        check_live(self.state,self.objects)
        with self.assertRaisesRegex(ValueError,"B15"):
            isolation(["a","b","c"])
        replacement = copy.deepcopy(self.state)
        replacement.update(revision=2,epoch=15,manifest=digest(51),active=digest(52))
        replacement["services"]["next"]=dict(replacement["services"].pop("other"),deployment="next")
        replacement["isolation"]=isolation(replacement["services"])
        with self.assertRaisesRegex(ValueError,"B15"):
            self.ledger.platform(self.state,replacement,digest(53))
        for change in (None,dict(self.state["isolation"],peak=0)):
            with self.assertRaisesRegex(ValueError,"B15"):
                self.ledger.propose(dict(self.state,isolation=change),"biz",B,"c"*40,"x",digest(9))
        for mutate in (
            lambda objs:objs.pop(),
            lambda objs:objs.extend([dict(kind="Pod",metadata=dict(labels=dict(app="target")))]*3),
            lambda objs:objs[-1]["data"].update({"locations.conf":"no limits"}),
            lambda objs:objs.append(dict(kind="HorizontalPodAutoscaler")),
            lambda objs:objs[2]["spec"]["template"]["spec"]["containers"][1]["env"][0].update(value="4"),
            lambda objs:objs[1]["spec"].update(replicas=2),
            lambda objs:objs[0]["spec"]["template"]["spec"]["containers"][1]["env"].append(
                dict(name="ratelimit__maxconcurrent",value="16"))):
            objects=[copy.deepcopy(o) for o in self.objects]
            mutate(objects)
            with self.assertRaisesRegex(ValueError,"B15"):
                run(self.ledger,dict(action="begin",observed=self.state,objects=objects,
                    deployment=self.obj,plan=self.plan,approvedId=digest(self.plan),approval="test"))
            self.assertIsNone(self.ledger.pending())

    def test_operator_protocol(self):
        candidate = dict(service="biz", image=B, commit="c"*40, version="v2", evidence=digest(7))
        proposed = run(self.ledger, dict(action="propose", observed=self.state, objects=self.objects, candidate=candidate))
        self.assertEqual(self.plan, proposed["plan"])
        request = dict(action="begin", observed=self.state, objects=self.objects, deployment=self.obj,
                       plan=self.plan, approvedId=proposed["id"], approval="review")
        result = run(self.ledger, request)
        self.assertEqual(B, result["patch"][-1]["value"])
        self.assertEqual(self.plan, run(self.ledger, dict(action="status"))["pending"])
        updated=copy.deepcopy(self.objects)
        updated[0]=copy.deepcopy(self.obj)
        updated[0]["spec"]["template"]["spec"]["containers"][1]["image"]=B
        self.assertEqual({"status": "active"}, run(self.ledger, dict(action="reconcile",
                         id=result["id"], observed=result["after"], objects=updated, receipt=digest(42))))
        self.assertIsNone(run(self.ledger, dict(action="status"))["pending"])
