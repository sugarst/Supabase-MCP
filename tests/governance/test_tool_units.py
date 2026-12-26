"""Offline v2 bundle, budget and target-selection tests. No cluster credentials."""
import copy
import json
from pathlib import Path
import sys
import tempfile
import unittest

from tools.business_release import Ledger, check_workload, digest, isolation

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "k3s"))
from lifecycle_contract import inspect, sha


def encoded(value):
    return json.dumps(value).encode()


def bundle(selected):
    files = {}
    case = dict(version=2, service="example", isolation="tool-v1", revisions=[1, 42, 55], tools=[], rule=None)
    files["acceptance.json"] = case
    for i, name in enumerate(["first", "second"], 1):
        unit = f"exampleunit{i}"
        arg = name + "Id"
        lookup = ["get_orders", "get_stock_items"][i-1]
        identifier = f"11111111-1111-4111-8111-11111111111{i}"
        case["tools"].append({"unit":unit, "name":name, "from":arg, "target":lookup, "arguments":{},
                              "expected":"known", "missing":"not_visible"})
        schema = dict(type="object", required=[arg], properties={arg:dict(type="string", format="uuid")})
        sdk = dict(workload=dict(service=unit, scope=unit+".check"),
                   tools=[dict(name=name, annotations=dict(readOnlyHint=True), inputSchema=schema)],
                   samples={name:dict(arguments={arg:identifier}, lookup=dict(name=lookup, arguments=dict(id=identifier)))})
        files[unit+".sdk.json"] = sdk
        snap = sha(encoded(sdk))
        base = dict(snapshot=snap, lock="f"*64, commit=str(i)*40,
                    image="registry.invalid/test@sha256:"+str(i)*64,
                    files={name+".Host.dll":"sha256:"+"d"*64, name+".Domain.dll":"sha256:"+"e"*64})
        files[unit+".a.json"] = base
        if selected == i:
            tool = unit+"__"+name
            case["rule"] = dict(tool=tool, expected="different")
            candidate = copy.deepcopy(base)
            candidate.update(commit="a"*40, image="registry.invalid/test@sha256:"+"a"*64)
            candidate["files"][name+".Domain.dll"] = "sha256:"+"b"*64
            files[unit+".b.json"] = candidate
            task = dict(specVersion="1.0", taskId="R1", service=unit, tool=tool, base=base["commit"],
                        changeClass="R", snapshot=snap, allowedFiles=[name+".Domain/Policy.cs"],
                        capabilities=[{"from":arg, "to":"id", "target":lookup, "maxCalls":1}])
            files["task.json"] = task
            files["verify.json"] = dict(code=0, status="PASS", taskId="R1", reason=None,
                                        taskHash=sha(encoded(task)), commit=candidate["commit"],
                                        changes=task["allowedFiles"].copy(), snapshot=snap)
    return files


class Units(unittest.TestCase):
    def verify(self, files):
        with tempfile.TemporaryDirectory() as d:
            for key, value in files.items():
                (Path(d)/key).write_bytes(encoded(value))
            return inspect(d)[0]

    def test_either_tool_by_name_or_registration_only(self):
        for selected in (1, 2, None):
            files = bundle(selected)
            files["acceptance.json"]["tools"].reverse()
            data = self.verify(files)
            self.assertEqual(len(data["registry"]["registrations"]), 2)
            for i in (1, 2):
                self.assertEqual(len(data["workloads"][f"exampleunit{i}"]), 2 if i==selected else 1)

    def test_no_shared_image_wrong_scope_cross_unit_or_extra_build(self):
        for change in [
            lambda f: f["acceptance.json"].update(isolation="read-v1"),
            lambda f: f["acceptance.json"]["tools"][0].update(unit="exampleunit2"),
            lambda f: f["acceptance.json"]["rule"].update(tool="exampleunit2__first"),
            lambda f: f["exampleunit1.sdk.json"]["workload"].update(scope="exampleunit2.check"),
            lambda f: f["exampleunit2.a.json"].update(image=f["exampleunit1.a.json"]["image"]),
            lambda f: f["task.json"].update(service="exampleunit1"),
            lambda f: f["task.json"]["allowedFiles"].append("second.Tests/Extra.cs"),
            lambda f: f.update({"exampleunit1.b.json":f["exampleunit1.a.json"]}),
            lambda f: f.pop("exampleunit1.sdk.json")
        ]:
            with self.subTest(line=change.__code__.co_firstlineno):
                files = bundle(2)
                change(files)
                files["verify.json"]["taskHash"] = sha(encoded(files["task.json"]))
                with self.assertRaises(ValueError):
                    self.verify(files)

    def test_tool_capacity_and_surplus_workload(self):
        units = ["exampleunit1", "exampleunit2"]
        budget = isolation(units+["order"])
        self.assertEqual((budget["peak"],budget["rate"]), (4,48))
        for invalid in [units+["order","inventory"], units[:1], units+units, ["firstunit1","secondunit2"]]:
            with self.assertRaises(ValueError):
                isolation(invalid)

    def test_reverting_one_unit_preserves_a_later_peer_release(self):
        def image(v):
            return "registry.invalid/test@sha256:"+digest(v)

        def item(name):
            return dict(deployment=name, container=name, image=image(name), sdk=digest(name),
                        spec=digest(1), contract=digest(2), rights=digest(3))

        names = ["exampleunit1","exampleunit2","order"]
        base = dict(environment="test", manifest=digest(4), active=digest(5), revision=4, epoch=2,
                    platform=digest(6), services={n:item(n) for n in names}, isolation=isolation(names))
        with tempfile.TemporaryDirectory() as d:
            ledger = Ledger(Path(d)/"units.db")
            try:
                ledger.migrate(base, "approved")
                state = base
                for target, version, rollback in [(names[0],"v2",None),(names[1],"v3",None),(names[0],names[0],1)]:
                    plan = ledger.propose(state,target,image(version),"a"*40,version,digest(7),rollback=rollback)
                    wrong = copy.deepcopy(plan)
                    wrong["after"]["services"]["order"]["image"] = image("unexpected")
                    with self.assertRaises(ValueError):
                        ledger.begin(wrong,state,digest(wrong),"approval")
                    ledger.begin(plan,state,digest(plan),"approval")
                    state = plan["after"]
                    self.assertEqual(ledger.reconcile(digest(plan),state,digest(8)), "active")
                expected = copy.deepcopy(base)
                expected["services"][names[1]]["image"] = image("v3")
                self.assertEqual(state,expected)
            finally:
                ledger.db.close()

    def test_recreate_and_limits_are_mandatory(self):
        name = "exampleunit1"
        settings = {"RateLimit__Enabled":"true", "RateLimit__PermitsPerMinute":"6",
                    "RateLimit__MaxConcurrent":"1", "SecretsDirectory":"/identity"}
        app = dict(name=name, resources=dict(limits=dict(cpu="500m",memory="256Mi")),
                   env=[dict(name=k,value=v) for k,v in settings.items()])
        keys = [dict(key="Delegation__"+k,path="Delegation__"+k) for k in ("Issuer","JwksUrl","ExchangeClient")]
        pod = dict(containers=[app,dict(name="edge")],volumes=[dict(name="keys",secret=dict(items=keys))])
        spec = dict(replicas=1,strategy=dict(type="Recreate"),template=dict(spec=pod))
        check_workload(spec, name)
        for changes in [dict(replicas=2),dict(strategy=dict(type="RollingUpdate")),
                        dict(strategy=dict(type="Recreate",rollingUpdate=dict(maxSurge=1)))]:
            with self.assertRaises(ValueError):
                check_workload(dict(spec,**changes),name)
        for key, value in [("cpu","1"),("memory","512Mi")]:
            with self.assertRaises(ValueError):
                bad = copy.deepcopy(spec)
                bad["template"]["spec"]["containers"][0]["resources"]["limits"][key] = value
                check_workload(bad,name)
        app["env"][1]["value"] = "12"
        with self.assertRaises(ValueError):
            check_workload(spec,name)
