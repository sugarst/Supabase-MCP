"""UID-bound, synthetic approvals only. No business-supplied code or SQL is executed by the runner."""
import json
import os
import re
import secrets
import subprocess
import time
from pathlib import Path

import governed as g
import lifecycle_concurrency
import partner
from governed import OUT, Ledger, check_head, digest, image_patch, lab, load_plan, m0, m1, m3, m4, read


class Trial:
    def __init__(self, data):
        self.data = data
        self.case = data["case"]
        group = self.case["service"]
        self.workloads = data.get("workloads") or {group:data["builds"]}
        self.names = list(self.workloads)
        self.name = next((name for name, builds in self.workloads.items() if len(builds)==2), self.names[0])
        self.tools = {t.get("unit", group) + "__" + t["name"]: t for t in self.case["tools"]}
        self.first, self.active, self.last = self.case["revisions"]
        self.builds = self.workloads[self.name]
        self.baseline = None
        self.receipts = {}
        self.traces = {}

    def record(self, stage, value):
        with (OUT / ("receipt-" + stage + ".json")).open("x", encoding="utf8") as stream:
            json.dump(value, stream, indent=2)
        self.receipts[stage] = value
        print("PASS", stage, flush=True)

    def verify_events(self, events):
        for event in events:
            trace, kind = event["trace"], event["kind"]
            assert re.fullmatch("[0-9a-f]{32}", trace) and kind in ("control", *self.tools)
            if trace in self.traces:
                assert self.traces[trace] == kind
                continue
            if kind == "control":
                m0.check_audit([trace], 1)
            else:
                self.audit(trace, self.tools[kind])
            self.traces[trace] = kind

    def audit(self, trace, tool):
        # Only identifiers accepted by lifecycle_contract and a validated hex trace enter this query.
        assert re.fullmatch("[0-9a-f]{32}", trace)
        assert lab.sql(f"""select count(*)=3 and count(distinct call_id)=3 and
            bool_and(phase='result' and outcome='ok' and actor_ref is not null)
            and count(*) filter(where service='generic' and tool='internal/capabilities')=1
            and count(*) filter(where service='generic' and tool='{tool["target"]}')=1
            and count(*) filter(where service='{tool.get('unit', self.name)}' and tool='{tool["name"]}')=1
            from mcp_private.audit_events where trace_id='{trace}'""") == "t"

    def client(self, stage, state, steps, handler):
        probe = dict(stage=stage, contract=self.case, baseline=self.baseline)
        result = g.client(state, partner.replicas(), steps, handler, "lifecycle-client.mjs", probe=probe)
        metrics = result["metrics"]
        events = metrics["events"]
        assert metrics["stage"] == stage and len({e["trace"] for e in events}) == len(events)
        assert all(self.traces[e["trace"]] == e["kind"] for e in events)
        return metrics

    def observe(self, index):
        return g.observe(self.active, self.builds[index]["image"], target=self.name)

    def verify(self, stage, revision):
        active = revision == self.active
        release = load_plan(revision)
        head = check_head(release)
        images = m0.runtime_images(m0.IMAGES | (set(self.names) if active else set()))
        rows = json.loads(lab.k("get", "pods", "-l", "app=order", "-o", "json"))["items"]
        order, = rows
        control = [order["metadata"]["uid"], [c["restartCount"] for c in order["status"]["containerStatuses"]],
                   digest(json.loads(lab.k("get", "deploy/order", "-o", "json"))["spec"])]
        if self.baseline is not None:
            before = self.receipts["before"]
            assert control == before["control"] and head["projection"] == before["head"]["projection"]
            assert before["images"] == {k:v for k,v in images.items() if k not in self.names}

        def checked(_, events, context):
            assert [e["kind"] for e in events] == ["control"] + (
                [name for name in self.tools for _ in range(2)] if active else [])
            self.verify_events(events)

        metrics = self.client(stage, release["state"], ("checked",), checked)
        if self.baseline is None:
            self.baseline = metrics["tools"]
            assert not any(t.startswith(self.name + "__") for t in self.baseline)
        count = len(self.tools)
        assert metrics["blocked"] == (count * (count + 6) if active else count)
        assert metrics["tools"] == sorted(self.baseline + (list(self.tools) if active else []))
        self.record(stage, dict(head=head, images=images, control=control, **metrics))

    def refresh_boundary(self):
        # Synthetic M4 only. The lab uses an 80s GoTrue token, a 60s renewal lead
        # and an 8h renewable desktop session. Never inspect token or grant contents.
        assert lab.ns.startswith("mcp-verify-m4-") and read("owner.json")["name"] == lab.ns
        baseline = self.observe(0)[0]
        evidence = {}
        cleanup = """drop trigger if exists lab_refresh_delay on mcp_identity.grants;
            drop function if exists mcp_identity.lab_refresh_delay();"""
        armed = False

        def handle(stage, events, context):
            nonlocal armed
            if stage == "arm":
                assert not events and lab.sql("select count(*) from mcp_identity.sessions") == "1"
                assert lab.sql("select generation from mcp_identity.credentials") == "0"
                # Only delay the issue transaction. No edits to clocks, TTLs, grants,
                # provider settings, leases or revocation state. Bound delay to <3s.
                lab.sql("""begin;
                    create function mcp_identity.lab_refresh_delay() returns trigger language plpgsql
                    set search_path = pg_catalog as $delay$
                    declare seconds double precision;
                    begin
                      select extract(epoch from expires - interval '8 hours' + interval '20.6 seconds' - clock_timestamp())
                        into strict seconds from mcp_identity.sessions where id=new.session_id;
                      if seconds <= 0.6 or seconds > 3 then raise exception 'missed refresh boundary'; end if;
                      perform pg_sleep(seconds);
                      return new;
                    end; $delay$;
                    create trigger lab_refresh_delay after insert on mcp_identity.grants
                    for each row execute function mcp_identity.lab_refresh_delay();
                    commit;""")
                armed = True
                lab.sql("""select pg_sleep(least(20,greatest(0,extract(epoch from
                    expires - interval '8 hours' + interval '18 seconds' - clock_timestamp()))))
                    from mcp_identity.sessions""")
            elif stage == "crossed":
                lab.sql(cleanup)
                armed = False
                # apply('issue') stamps idle_until from the pre-insert timestamp.
                # The first call is the only consumed grant in this fresh session.
                timing = lab.sql("""select json_build_object(
                    'issuedMs',floor(extract(epoch from (s.idle_until-make_interval(secs=>s.idle_seconds)-boundary))*1000),
                    'consumedMs',floor(extract(epoch from (g.consumed_at-boundary))*1000),
                    'generation',c.generation)
                    from mcp_identity.sessions s join mcp_identity.credentials c on c.session_id=s.id
                    join mcp_identity.grants g on g.session_id=s.id
                    cross join lateral (select s.expires-interval '8 hours'+interval '20 seconds' as boundary) t
                    where g.consumed_at is not null""")
                evidence.update(json.loads(timing))
                assert -3000 < evidence["issuedMs"] < 0 < evidence["consumedMs"] and evidence["generation"] == 0
                assert len(events) == 1
            elif stage == "renewed":
                assert len(events) == 2
                evidence["nextGeneration"] = int(lab.sql("select generation from mcp_identity.credentials"))
                assert evidence["nextGeneration"] == 1
            else:
                assert stage == "logged-out" and len(events) == 5
                assert lab.sql("""select (select count(*) from mcp_identity.sessions)
                    + (select count(*) from mcp_identity.credentials)
                    + (select count(*) from mcp_identity.grants)""") == "0"
                self.verify_events(events)

        try:
            metrics = self.client("refresh", baseline, ("arm","crossed","renewed","logged-out"), handle)
        finally:
            if armed:
                lab.sql(cleanup)
        assert metrics["hiddenPairs"] == 3 and [e["kind"] for e in metrics["events"]] == ["control"] * 5
        assert metrics["blocked"] == 2 and metrics["logout"] == 204
        assert self.observe(0)[0] == baseline
        self.record("refresh", dict(**evidence, platform=baseline["platform"], **metrics))

    def fault(self):
        # Mutation is limited to the selected unit in the attached, disposable namespace.
        assert lab.ns.startswith("mcp-verify-m4-") and read("owner.json")["name"] == lab.ns
        target = self.case["rule"]["tool"]
        peer, = set(self.tools) - {target}
        assert self.name == self.tools[target]["unit"] and self.name in self.names
        baseline, app, _ = self.observe(0)
        assert self.name in baseline["isolation"]["units"]
        assert baseline["platform"] == self.receipts["refresh"]["platform"]
        uid = app["metadata"]["uid"]
        deployment = "deployment/" + self.name
        selector = "app=" + self.name
        pods = []

        def current():
            rows = json.loads(lab.k("get", "pods", "-l", selector, "-o", "json"))["items"]
            row, = rows
            assert not row["metadata"].get("deletionTimestamp")
            pods.append(row["metadata"]["uid"])
            return row["metadata"]["name"]

        def scale(old, new):
            live = json.loads(lab.k("get", deployment, "-o", "json"))
            assert live["metadata"]["uid"] == uid and live["spec"]["replicas"] == old
            patch = [dict(op="test", path="/metadata/uid", value=uid),
                     dict(op="test", path="/metadata/resourceVersion", value=live["metadata"]["resourceVersion"]),
                     dict(op="replace", path="/spec/replicas", value=new)]
            lab.k("patch", deployment, "--type=json", "-p", json.dumps(patch))

        def ready():
            lab.k("rollout", "status", deployment, "--timeout=60s")
            current()
            assert self.observe(0)[0] == baseline

        def successes():
            return int(lab.sql(f"""select count(*) from mcp_private.audit_events
                where service='{self.name}' and tool='{self.tools[target]["name"]}'
                and phase='result' and outcome='ok'"""))

        window = {}
        stopped = False

        def handle(stage, events, context):
            nonlocal stopped
            if stage == "replace":
                pod = current()
                window["start"] = time.time_ns()//1000000
                lab.k("delete", "pod/"+pod, "--wait=true", "--timeout=45s")
                ready()
                window["end"] = time.time_ns()//1000000
            elif stage == "stop":
                scale(1, 0)
                stopped = True
                lab.k("wait", "--for=delete", "pods", "-l", selector, "--timeout=45s")
                assert not lab.k("get", "pods", "-l", selector, "-o", "name")
                window["beforeCount"] = successes()
                assert window["beforeCount"] >= 2
                window["offline"] = time.time_ns()//1000000
            elif stage == "resume":
                assert not lab.k("get", "pods", "-l", selector, "-o", "name")
                window["afterCount"] = successes()
                assert window["afterCount"] == window["beforeCount"]
                window["resume"] = time.time_ns()//1000000
                scale(0, 1)
                stopped = False
                ready()
            else:
                assert stage == "recovered"
                self.verify_events(events)

        try:
            metrics = self.client("fault", baseline, ("replace","stop","resume","recovered"), handle)
        finally:
            if stopped:
                scale(0, 1)
        assert len(set(pods)) == len(pods) == 3
        sample, = metrics["samples"]
        assert window["start"] <= sample["start"] <= sample["start"]+sample["elapsed"] <= window["end"]
        assert [e["kind"] for e in metrics["events"]] == [target,"control",peer,target]+["control",peer]*20+[target,peer]
        assert metrics["blocked"] == 8 and len(metrics["failures"]) == 4
        assert all(status in (200,500,502,503,504) for status in metrics["failures"])
        p95 = {}
        for key, limit in (("generic",500),("order",2000),("peer",2000)):
            values = metrics["latency"][key]
            assert len(values) == 20 and all(type(v) is int and v>=0 for v in values)
            p95[key] = sorted(values)[18]
            assert p95[key] <= limit, (key,p95[key])
        assert self.observe(0)[0] == baseline
        self.record("fault", dict(target=target, peer=peer, pods=pods, window=window, p95=p95,
                                  platform=baseline["platform"], isolation=baseline["isolation"], **metrics))

    def rollout(self):
        ledger = Ledger(OUT / "rules.db")
        initial, _, _ = self.observe(0)
        if "fault" in self.receipts:
            assert initial["platform"] == self.receipts["fault"]["platform"]
        assert not ledger.pending() and not ledger.head()
        ledger.migrate(initial, "isolated-baseline-" + lab.ns)
        start_seq = ledger.head()["seq"]
        windows = []
        current = 0

        def handle(stage, events, context):
            nonlocal current
            if stage.startswith("apply-"):
                phase = stage.removeprefix("apply-")
                index, plan, approved, patch = context.pop(phase)
                assert not events and current != index
                check_head(load_plan(self.active))
                before = time.time_ns() // 1000000
                lab.k("patch", "deployment/" + self.name, "--type=json", "-p", json.dumps(patch))
                lab.k("rollout", "status", "deployment/" + self.name, "--timeout=90s")
                after = time.time_ns() // 1000000
                windows.append(dict(phase=phase, seq=plan["seq"], start=before, end=after, plan=digest(plan)))
                current = index
                assert self.observe(index)[0] == approved["after"]
                return
            self.verify_events(events)
            state, _, _ = self.observe(current)
            outstanding = ledger.pending()
            if outstanding:
                assert ledger.reconcile(digest(outstanding), state, digest(events)) == "active"
            if stage == "verified":
                return
            index = 1 if stage == "promote" else 0
            build = self.builds[index]
            plan = ledger.propose(state, self.name, build["image"], build["commit"], stage, digest(build),
                                  rollback=start_seq if not index else None)
            live, target, _ = self.observe(current)
            approved = ledger.begin(plan, live, digest(plan), "isolated-" + stage)
            context[stage] = index, plan, approved, image_patch(approved, target)

        steps = ("promote", "apply-promote", "rollback", "apply-rollback", "verified")
        metrics = self.client("roll", initial, steps, handle)
        assert not ledger.pending() and ledger.head()["kind"] == "rollback" and ledger.head()["after"] == initial
        assert [w["phase"] for w in windows] == ["promote", "rollback"]
        for window in windows:
            sample, = [s for s in metrics["samples"] if s["phase"] == "during-" + window["phase"]]
            assert window["start"] <= sample["start"] <= sample["start"] + sample["elapsed"] <= window["end"]
        target = self.case["rule"].get("tool", next(iter(self.tools)))
        kinds, results, permissions = [], [], []
        for phase in ("promote", "rollback", "verified"):
            kinds.append("control")
            for name, tool in self.tools.items():
                kinds.extend([name, name])
                changed = name == target and phase == "rollback"
                results.extend([self.case["rule"]["expected"] if changed else tool["expected"], tool["missing"]])
                denied = ["generic__" + tool["target"]] + [other for other in self.tools if other != name]
                permissions.append(dict(phase=phase, visible=[name], denied=denied))
            if phase != "verified":
                kinds.append("control")
                for name, tool in self.tools.items():
                    if name != target:
                        kinds.append(name)
                        results.append(tool["expected"])
        assert metrics["results"] == results and [e["kind"] for e in metrics["events"]] == kinds
        assert metrics["permissions"] == permissions and metrics["blocked"] == sum(len(p["denied"]) for p in permissions)
        assert metrics["revoked"] == [401] * len(self.tools)
        self.record("roll", dict(windows=windows, platform=initial["platform"], epoch=initial["epoch"], **metrics))

    def withdraw(self):
        state = load_plan(self.active)["state"]
        assert self.observe(0)[0]["active"] == state["active"]

        def retire(_, events, context):
            assert [e["kind"] for e in events] == list(self.tools)
            self.verify_events(events)
            partner.deploy(self.last, self.names, active=False)
            return dict(pods=partner.replicas(), active=check_head(load_plan(self.last))["active"])

        metrics = self.client("withdraw", state, ("retire",), retire)
        assert len(metrics["old"]) == len(self.tools) and all(s in (401, 403) for s in metrics["old"])
        assert metrics["stale"] == 409
        self.record("withdraw", metrics)

    def drain(self):
        release = load_plan(self.last)
        check_head(release)
        assert self.receipts["withdraw"]["stale"] == 409

        def objects(plan):
            return {(o["kind"].lower(), o["metadata"]["name"]) for o in g.render(plan)}

        removed = objects(load_plan(self.active)) - objects(release)
        assert {(k, name) for k in ("deployment","service","networkpolicy") for name in self.names} <= removed
        assert all(kind=="configmap" or name in self.names for kind,name in removed)
        assert sorted((t["service"], t["tool"]) for t in release["plan"]["retired"]) == sorted(
            (t.get("unit", self.name), t["name"]) for t in self.tools.values())
        deployments = ["deployment/" + name for name in self.names]
        lab.k("delete", *deployments, "--cascade=foreground", "--wait=true")
        for name in self.names:
            assert not lab.k("get", "pods", "-l", "app=" + name, "-o", "name")
        retired = [k+"/"+n for k,n in sorted(removed) if k != "deployment"]
        retired.extend("secret/"+name+suffix for name in self.names for suffix in ("-env", "-proof", "-tls"))
        lab.k("delete", *retired, "--ignore-not-found")
        assert not lab.k("get", *deployments, *retired, "--ignore-not-found", "-o", "name")
        policy = json.loads(lab.k("get", "networkpolicy/api", "-o", "json"))
        assert not any(src.get("podSelector", {}).get("matchLabels", {}).get("app") in self.names
                       for rule in policy["spec"]["ingress"] for src in rule.get("from", []))
        lab.sql((OUT / f"r{self.last}/after-drain.sql").read_text())
        for name in self.names:
            assert lab.sql(f"select count(*) from mcp_private.audit_workloads where service='{name}'") == "0"
        retained = 0
        for trace, kind in self.traces.items():
            if kind != "control":
                self.audit(trace, self.tools[kind])
                retained += 1
        self.record("drain", dict(removed=len(deployments) + len(retired), retained=retained, remainingPairs=0))

    def history(self):
        releases = json.loads(lab.sql("""select json_agg(t order by revision) from (
            select revision, release_id, previous_id, manifest_sha256, plan_sha256, policy_sha256,
                generic_sha256, source_commit, retired_at is not null as retired
            from mcp_private.catalog_releases where environment='m4-isolated') t"""))
        assert [r["revision"] for r in releases] == self.case["revisions"]
        previous = None
        for epoch, row in enumerate(releases, 1):
            plan = load_plan(row["revision"])
            record = plan["plan"]["record"]
            assert plan["archive"]["epoch"] == epoch and row["retired"] == (epoch != len(releases))
            assert row["previous_id"] == previous and row["release_id"] == record["releaseId"]
            assert row["source_commit"] == record["sourceCommit"] and row["manifest_sha256"] == record["manifestSha256"]
            assert row["plan_sha256"] == plan["plan"]["planSha256"] and row["policy_sha256"] == record["policySha256"]
            assert row["generic_sha256"] == record["genericSha256"] == releases[0]["generic_sha256"]
            previous = row["release_id"]
        assert check_head(load_plan(self.last))["epoch"] == len(releases)
        self.record("history", releases)


def exercise(namespace, commit, data, source):
    m0.attach("verify", namespace, "m4")
    m1.OUT = m3.OUT = OUT
    trial = Trial(data)
    names = trial.names
    assert not (OUT / "rules.db").exists() and not list(OUT.glob("plan-*.json"))
    os.environ["MCP_CATALOG_OUTPUT"] = str((OUT / "evidence").resolve())
    os.environ["MCP_RENDERER"] = str(Path("tools/GenericMcp.Catalog/implementation.mjs").resolve())
    subprocess.run(["node", "tests/k3s/governed-release.mjs", str(OUT.resolve()), commit,
                    "partners", "lifecycle"], check=True)
    lab.provision(lambda config: partner.realm(config, names),
                  certificates=("db", "api", "generic", "order", *names, "gateway", "delegation", "client"))
    g.db()
    if len(names) > 1:
        m1.database_checks()
    for name in names:
        lab.secret(name + "-env", lab.read_secret("order-env"))
        keys = ["workload"] + ["audit-" + t["name"] for t in trial.tools.values() if t.get("unit", name)==name]
        lab.secret(name + "-proof", {k: secrets.token_hex(32) for k in keys})
        lab.images[name] = trial.workloads[name][0]["image"]
    # Same approved isolated rolling headroom as governed.access, set before taking any baseline.
    lab.k("patch", "resourcequota/bounds", "--type=merge", "-p", '{"spec":{"hard":{"limits.memory":"6100Mi"}}}')
    refs = read("refs.json")
    lab.images.update(order=refs["a"], generic=refs["generic"])
    partner.deploy(trial.first, names, active=False)
    trial.verify("before", trial.first)
    partner.deploy(trial.active, names, active=True)
    trial.verify("active", trial.active)
    if trial.case["rule"] is not None:
        if len(names) > 1:
            trial.refresh_boundary()
            lifecycle_concurrency.run(trial, trial.observe(0)[0])
            trial.fault()
        trial.rollout()
    trial.withdraw()
    trial.drain()
    trial.verify("after", trial.last)
    trial.history()
    summary = dict(approval=data["sha256"], hashes=data["hashes"], contract=trial.case,
                   source=source["platform"], scripts=digest(source["scripts"]), commit=commit,
                   namespace=namespace, images=[b["image"].split("@")[1] for b in trial.builds],
                   receipts=trial.receipts)
    if len(names)>1:
        summary["unitImages"] = {n:[v["image"].split("@")[1] for v in vs] for n,vs in trial.workloads.items()}
    (OUT / "summary.pending").write_text(json.dumps(summary, indent=2) + "\n", encoding="utf8")
