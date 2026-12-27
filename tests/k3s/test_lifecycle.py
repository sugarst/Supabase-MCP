import json
import tempfile
import unittest
from pathlib import Path

from lifecycle_contract import inspect, sha


class Bundles(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.case = dict(version=1, service="example", scope="example.check", isolation="read-v1",
                         revisions=[1, 12, 77], rule={"expected":"changed"}, tools=[])
        self.sdk = dict(workload=dict(service="example", scope="example.check"), samples={}, tools=[])
        self.add_tool("check", "sku", "get_stock_items")
        self.sdk["tools"][0]["inputSchema"]["properties"]["units"] = {"type":"integer", "maximum":100}
        self.case["tools"][0]["arguments"]["units"] = 2
        self.sdk["samples"]["check"]["arguments"]["units"] = 2
        self.a = dict(image="registry.invalid/approved/app@sha256:"+"c"*64, commit="a"*40, lock="e"*64,
                      files={"Example.Host.dll":"sha256:"+"1"*64, "Example.Domain.dll":"sha256:"+"2"*64})
        self.b = dict(self.a, image="registry.invalid/approved/app@sha256:"+"d"*64, commit="b"*40,
                      files={**self.a["files"], "Example.Domain.dll":"sha256:"+"3"*64})
        self.task = dict(specVersion="1.2", taskId="EX-1", changeClass="R", base=self.a["commit"],
                         service="example", tool="example__check", allowedFiles=["Example.Domain/Policy.cs"],
                         capabilities=[{"from":"sku","to":"id","target":"get_stock_items","maxCalls":1}])
        self.result = dict(status="PASS", code=0, taskId="EX-1", commit=self.b["commit"],
                           changes=self.task["allowedFiles"].copy(), reason=None)

    def add_tool(self, name, source, target):
        self.case["tools"].append({"name":name,"from":source,"target":target,"arguments":{},
                                   "expected":"visible","missing":"not_visible"})
        self.sdk["tools"].append(dict(name=name, annotations=dict(readOnlyHint=True),
            inputSchema=dict(type="object", required=[source], properties={source:dict(type="string",format="uuid")})))
        self.sdk["samples"][name] = dict(arguments={source:"x"}, lookup=dict(name=target, arguments=dict(id="x")))

    def emit(self):
        def save(key, obj):
            raw = json.dumps(obj).encode()
            (self.root / (key + ".json")).write_bytes(raw)
            return sha(raw)
        save("acceptance", self.case)
        snapshot = save("sdk", self.sdk)
        save("a", dict(snapshot=snapshot, **self.a))
        if self.case["rule"] is not None:
            save("b", dict(snapshot=snapshot, **self.b))
            task = save("task", dict(snapshot=snapshot, **self.task))
            save("verify", dict(snapshot=snapshot, taskHash=task, **self.result))

    def test_accepts_different_names_arguments_and_nonconsecutive_revisions(self):
        self.emit()
        data, _ = inspect(self.root)
        self.assertEqual(data["registry"]["releases"][1], {"revision":12, "services":["order","example"]})
        self.assertEqual(inspect(self.root, data["sha256"])[0], data)

    def test_dual_tool_registration_without_rule(self):
        self.add_tool("other", "orderId", "get_orders")
        self.case["rule"] = None
        self.emit()
        self.assertEqual(len(inspect(self.root)[0]["registry"]["registrations"][0]["tools"]), 2)

    def test_dual_requires_explicit_target(self):
        self.add_tool("other", "orderId", "get_orders")
        self.emit()
        with self.assertRaisesRegex(ValueError, "tool expected"):
            inspect(self.root)

    def dual(self):
        self.add_tool("other", "orderId", "get_orders")
        self.case["tools"].reverse()
        self.case["tools"][1]["arguments"].clear()
        del self.sdk["tools"][0]["inputSchema"]["properties"]["units"]
        del self.sdk["samples"]["check"]["arguments"]["units"]
        self.case["rule"]["tool"] = "example__check"
        self.task.update(allowedFiles=["Example_check.Domain/Policy.cs"])
        self.result["changes"] = self.task["allowedFiles"].copy()
        for proof in (self.a, self.b):
            files = proof["files"]
            files["Example_check.Domain.dll"] = files.pop("Example.Domain.dll")
            files["Example_other.Domain.dll"] = "sha256:" + "4"*64

    def test_dual_distinct_domains_without_rule(self):
        self.dual()
        self.case["rule"] = None
        self.emit()
        self.assertEqual(len(inspect(self.root)[0]["builds"]), 1)

    def test_dual_by_name_in_either_position(self):
        self.dual()
        for _ in range(2):
            self.emit()
            self.assertEqual(inspect(self.root)[0]["case"]["rule"]["tool"], "example__check")
            self.case["tools"].reverse()

    def test_dual_rejects_peer_and_downgrade(self):
        self.dual()
        cases = [(self.task, "specVersion", "1.0"), (self.task, "specVersion", "1.1"),
                 (self.task, "tool", "example__other"),
                 (self.case["rule"], "tool", "example__other"), (self.case["rule"], "tool", "other__check"),
                 (self.task, "allowedFiles", self.result["changes"] + ["Example_other.Domain/Policy.cs"]),
                 (self.result, "changes", ["Example_other.Domain/Policy.cs"]),
                 (self.task["capabilities"][0], "from", "orderId"),
                 (self.sdk["samples"]["other"]["lookup"], "name", "get_stock_items"),
                 (self.a["files"], "Example_other.Domain.dll", "sha256:" + "9"*64),
                 (self.b["files"], "Example.Host.dll", "sha256:" + "8"*64),
                 (self.b["files"], "Example_check.Domain.dll", self.a["files"]["Example_check.Domain.dll"])]
        for obj, key, value in cases:
            with self.subTest(key=key, value=value):
                prior = obj[key]
                try:
                    obj[key] = value
                    self.emit()
                    with self.assertRaises(ValueError):
                        inspect(self.root)
                finally:
                    obj[key] = prior

    def test_bound_raw_bytes_and_no_uploaded_script(self):
        self.emit()
        approved = inspect(self.root)[0]["sha256"]
        with (self.root / "acceptance.json").open("ab") as stream:
            stream.write(b"\n")
        with self.assertRaisesRegex(ValueError, "approval"):
            inspect(self.root, approved)
        (self.root / "extra.py").write_text("raise SystemExit()")
        with self.assertRaisesRegex(ValueError, "unexpected"):
            inspect(self.root)

    def test_duplicate_key_and_wrong_task_hash(self):
        self.emit()
        (self.root / "acceptance.json").write_bytes(b'{"a":1,"a":2}')
        with self.assertRaisesRegex(ValueError, "duplicate"):
            inspect(self.root)
        self.emit()
        with (self.root / "task.json").open("ab") as stream:
            stream.write(b" ")
        with self.assertRaisesRegex(ValueError, "CLI"):
            inspect(self.root)

    def test_disallow_drift(self):
        cases = [(self.case,"isolation","unlimited"), (self.case,"service","order"),
                 (self.case,"revisions",[1,3,2]), (self.case,"scope","generic.read"),
                 (self.case["tools"][0], "target","arbitrary"), (self.case["tools"][0],"from","bad/path"),
                 (self.sdk["samples"]["check"]["lookup"]["arguments"],"id","wrong"),
                 (self.sdk["tools"][0]["annotations"],"readOnlyHint",False),
                 (self.case["rule"],"expected","visible"), (self.case["tools"][0],"arguments",{"sku":1}),
                 (self.case["tools"][0],"arguments",{"units":101}), (self.task["capabilities"][0],"maxCalls",2),
                 (self.task,"base","f"*40), (self.result,"changes",["Example.Host/Program.cs"]),
                 (self.result,"status","PATCH_ONLY"), (self.result,"code",False),
                 (self.b,"lock","f"*64), (self.b,"image",self.a["image"]), (self.a,"image","repo:latest"),
                 (self.b["files"],"Example.Host.dll","sha256:"+"4"*64)]
        for obj,key,value in cases:
            with self.subTest(key=key, value=value):
                prior = obj[key]
                try:
                    obj[key] = value
                    self.emit()
                    with self.assertRaises(ValueError):
                        inspect(self.root)
                finally:
                    obj[key] = prior
