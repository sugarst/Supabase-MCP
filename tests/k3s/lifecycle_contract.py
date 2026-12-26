"""Offline verifier for protected F4 test inputs. Never import code from a business bundle."""
import hashlib
import json
import re
from pathlib import Path

RESERVED = set(("generic gateway delegation entry cleanup routes nginx route policies kustomization "
                "postgrest edge constructor order inventory client db auth api adapter kc router relay").split())
TARGETS = {"get_orders", "get_stock_items"}
HEX = "[0-9a-f]{64}"


def require(ok, message):
    if not ok:
        raise ValueError(message)


def sha(raw):
    return hashlib.sha256(raw).hexdigest()


def parse(raw):
    def unique(pairs):
        data = dict(pairs)
        require(len(data) == len(pairs), "duplicate JSON key")
        return data
    return json.loads(raw.decode("utf-8"), object_pairs_hook=unique,
                      parse_constant=lambda _: require(False, "non-finite number"))


def fields(obj, keys):
    require(isinstance(obj, dict) and set(obj) == set(keys.split()), "expected fields: " + keys)


def match(pattern, value):
    return isinstance(value, str) and re.fullmatch(pattern, value) is not None


def vectors(case, sdk):
    fields(case, "version service scope isolation revisions tools rule")
    name = case["service"]
    require(type(case["version"]) is int and case["version"] == 1, "unknown version")
    require(match("[a-z][a-z0-9]{0,23}", name) and name not in RESERVED, "invalid service")
    require(case["scope"] == name + ".check" and case["isolation"] == "read-v1", "invalid scope or budget")
    rev = case["revisions"]
    require(isinstance(rev, list) and len(rev) == 3 and all(type(r) is int for r in rev)
            and 1 == rev[0] < rev[1] < rev[2] <= 2147483647, "need baseline, activation and retirement")
    tools = case["tools"]
    require(isinstance(tools, list) and 1 <= len(tools) <= 2, "F4 supports one or two tools")
    require(sdk["workload"] == {"service": name, "scope": case["scope"]}, "SDK workload mismatch")
    names = [t["name"] for t in tools]
    require(len(set(names)) == len(names) == len(sdk["tools"]) and
            set(names) == set(sdk["samples"]) == {t["name"] for t in sdk["tools"]}, "tool set drift")
    for t in tools:
        fields(t, "name from target arguments expected missing")
        local, source, target = t["name"], t["from"], t["target"]
        require(match("[a-z][a-z0-9_]{0,63}", local) and "__" not in local, "invalid tool")
        require(match("[a-zA-Z][a-zA-Z0-9_]{0,63}", source) and source != "constructor"
                and target in TARGETS, "unapproved data fixture")
        require(all(match("[a-z][a-z0-9_]{0,63}", t[k]) for k in ("expected", "missing"))
                and t["expected"] != t["missing"], "invalid visible/missing expectations")
        item, = [x for x in sdk["tools"] if x["name"] == local]
        schema = item["inputSchema"]
        props = schema["properties"]
        args = t["arguments"]
        require(item["annotations"]["readOnlyHint"] is True and schema["type"] == "object"
                and props[source].get("type") == "string" and props[source].get("format") == "uuid"
                and source in schema["required"], "bound UUID required")
        require(isinstance(args, dict) and source not in args and set(args) | {source} == set(props)
                and set(schema["required"]) <= set(props), "supply only non-UUID fixture arguments")
        for key, value in args.items():
            spec = props[key]
            require(match("[a-zA-Z][a-zA-Z0-9_]{0,63}", key) and key != "constructor" and
                    spec["type"] == "integer" and type(value) is int and
                    1 <= value <= 2147483647 and spec.get("minimum", 1) <= value <= spec.get("maximum", 2147483647),
                    "unsupported fixture argument")
        sample = sdk["samples"][local]
        require(set(sample["arguments"]) == set(props) and
                sample["lookup"] == {"name": target, "arguments": {"id": sample["arguments"][source]}},
                "SDK nested lookup drift")
    if case["rule"] is not None:
        fields(case["rule"], "expected" if len(tools) == 1 else "tool expected")
        if len(tools) == 2:
            require(len({t["from"].lower() for t in tools}) == 2 and all(not t["arguments"] for t in tools),
                    "dual R needs one distinct UUID binding per tool")
        selected = rule_target(case)
        value = case["rule"]["expected"]
        require(match("[a-z][a-z0-9_]{0,63}", value) and value not in
                (selected["expected"], selected["missing"]), "R probe must distinguish A and B")


def rule_target(case):
    if len(case["tools"]) == 1:
        return case["tools"][0]
    for tool in case["tools"]:
        if case["service"] + "__" + tool["name"] == case["rule"]["tool"]:
            return tool
    raise ValueError("rule must select one registered tool")


def proof(p, snapshot, case):
    fields(p, "commit image lock snapshot files")
    require(match("[0-9a-f]{40}", p["commit"]) and match(HEX, p["lock"]) and
            p["snapshot"] == snapshot, "invalid proof binding")
    require(match(r"[a-zA-Z0-9._:-]+/[a-zA-Z0-9_./:-]+@sha256:" + HEX, p["image"]),
            "immutable image required")
    files = p["files"]
    require(isinstance(files, dict) and all(match(r"[A-Za-z0-9][A-Za-z0-9_.-]*", key)
            and match("sha256:" + HEX, value) for key, value in files.items()), "invalid file inventory")
    domains = [f for f in files if f.endswith(".Domain.dll")]
    if len(case["tools"]) == 2 and (case["rule"] is not None or len(domains) != 1):
        hosts = [f for f in files if f.endswith(".Host.dll")]
        require(len(hosts) == 1, "ambiguous host")
        stem = hosts[0].removesuffix(".Host.dll")
        require(match("[A-Za-z][A-Za-z0-9_]*", stem) and
                set(domains) == {stem + "_" + t["name"] + ".Domain.dll" for t in case["tools"]},
                "one domain assembly per tool required")
        if case["rule"] is None:
            return None
        return stem + "_" + rule_target(case)["name"] + ".Domain.dll"
    require(len(domains) == 1 and domains[0].replace(".Domain.dll", ".Host.dll") in files,
            "missing host or ambiguous domain")
    return domains[0]


def rule(case, a, b, task, raw, result, domain):
    fields(task, "specVersion taskId changeClass base service tool snapshot allowedFiles capabilities")
    fields(result, "status code changes reason taskId taskHash commit snapshot")
    tool = rule_target(case)
    multi = len(case["tools"]) == 2
    require(a["commit"] != b["commit"] and a["image"].split("@")[1] != b["image"].split("@")[1]
            and a["lock"] == b["lock"], "R must change commit and digest, keeping lock")
    require(a["files"].keys() == b["files"].keys() and
            [k for k in a["files"] if a["files"][k] != b["files"][k]] == [domain],
            "only the domain assembly may change")
    require(task["specVersion"] == ("1.1" if multi else "1.0") and task["changeClass"] == "R" and task["base"] == a["commit"]
            and task["service"] == case["service"] and task["tool"] == case["service"] + "__" + tool["name"]
            and task["capabilities"] == [{"target": tool["target"], "from": tool["from"], "to": "id", "maxCalls": 1}]
            and type(task["capabilities"][0]["maxCalls"]) is int, "wrong task or lookup")
    require(result["status"] == "PASS" and type(result["code"]) is int and result["code"] == 0
            and result["commit"] == b["commit"] and task["snapshot"] == result["snapshot"] == a["snapshot"]
            and result["taskId"] == task["taskId"] and result["taskHash"] == sha(raw), "unbound CLI report")
    changes = result["changes"]
    stem = re.escape(domain.removesuffix(".Domain.dll"))
    source = stem + (r"\.Domain" if multi else r"\.(Domain|Tests)") + r"/[A-Za-z][A-Za-z0-9_]*\.cs"
    require(match("[A-Za-z0-9_-]{1,64}", task["taskId"]) and isinstance(changes, list) and isinstance(task["allowedFiles"], list) and
            len(set(changes)) == len(changes) and set(changes) <= set(task["allowedFiles"])
            and any(match(stem + r"\.Domain/\w+\.cs", f) for f in changes)
            and len(set(task["allowedFiles"])) == len(task["allowedFiles"])
            and all(match(source, f) for f in task["allowedFiles"]),
            "unapproved source change")


def inspect_units(case, load, raw):
    """A logical service owns a pair of fixed slots. Each is a complete single-tool proof."""
    fields(case, "version service isolation revisions tools rule")
    name, tools = case["service"], case["tools"]
    require(type(case["version"]) is int and case["isolation"] == "tool-v1" and
            match("[a-z][a-z0-9]{0,18}", name) and name not in RESERVED, "invalid tool profile")
    require(isinstance(tools, list) and len(tools) == 2 and
            {t["unit"] for t in tools} == {name+"unit1", name+"unit2"} and
            len({t["name"] for t in tools}) == 2, "expected two independent slots")
    selected = None
    if case["rule"] is not None:
        fields(case["rule"], "tool expected")
        selected = case["rule"]["tool"]
        require(selected in [t["unit"]+"__"+t["name"] for t in tools], "unknown unit rule")
    workloads, registrations, images = {}, [], set()
    for t in tools:
        unit = t["unit"]
        local = {k:v for k,v in t.items() if k != "unit"}
        change = selected == unit+"__"+t["name"]
        single = dict(version=1, service=unit, scope=unit+".check", isolation="read-v1",
                      revisions=case["revisions"], tools=[local],
                      rule={"expected":case["rule"]["expected"]} if change else None)
        info, reg = inspect_workload(single, load, raw, unit+".")
        for build in info:
            image = build["image"].split("@")[1]
            require(image not in images, "shared unit image")
            images.add(image)
        workloads[unit] = info
        registrations.append(reg)
    return workloads, registrations


def inspect_workload(case, load, raw, prefix):
    sdk = load(prefix + "sdk.json")
    vectors(case, sdk)
    snapshot = sha(raw[prefix + "sdk.json"])
    a = load(prefix + "a.json")
    domain = proof(a, snapshot, case)
    builds = [a]
    if case["rule"] is not None:
        b, task, result = load(prefix + "b.json"), load("task.json"), load("verify.json")
        proof(b, snapshot, case)
        if prefix:
            require(all(".Domain/" in path for path in task["allowedFiles"]), "only tool domain may change")
        rule(case, a, b, task, raw["task.json"], result, domain)
        builds.append(b)
    reg = dict(service=case["service"], scope=case["scope"], snapshotSha256=snapshot,
               tools=[{key: t[key] for key in ("name", "from", "target")} for t in case["tools"]])
    return builds, reg


def inspect(folder, approved=None):
    folder = Path(folder)
    raw = {}
    def load(file):
        path = folder / file
        require(path.is_file() and not path.is_symlink() and path.stat().st_size <= 1048576, "invalid " + file)
        raw[file] = path.read_bytes()
        return parse(raw[file])

    case = load("acceptance.json")
    if case["version"] == 2:
        workloads, registrations = inspect_units(case, load, raw)
    else:
        builds, reg = inspect_workload(case, load, raw, "")
        workloads, registrations = {case["service"]:builds}, [reg]
    require(set(raw) == {p.name for p in folder.iterdir()}, "unexpected input files")
    hashes = {key: sha(data) for key, data in raw.items()}
    digest = sha(json.dumps(hashes, sort_keys=True, separators=(",", ":")).encode())
    require(approved is None or digest == approved, "input differs from approval")
    registry = dict(version=1, registrations=registrations, releases=[
        dict(revision=r, services=["order", *workloads] if i == 1 else ["order"])
        for i, r in enumerate(case["revisions"])])
    # Keep v1 staged data compatible with existing consumers.
    proof_data = dict(workloads=workloads) if case["version"] == 2 else dict(builds=builds)
    return dict(case=case, registry=registry, sha256=digest, hashes=hashes, **proof_data), raw
