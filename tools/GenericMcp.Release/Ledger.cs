using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;

internal sealed class Ledger : IDisposable
{
    private readonly SqliteConnection db;

    public Ledger(string path)
    {
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=path, Pooling=false, DefaultTimeout=5 }.ToString());
        try { Initialize(); }
        catch { db.Dispose(); throw; }
    }

    private void Initialize()
    {
        db.Open();
        using var create = db.CreateCommand();
        using var tx = db.BeginTransaction();
        create.Transaction=tx;
        create.CommandText="SELECT count(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%'";
        if (Convert.ToInt64(create.ExecuteScalar())!=0)
        {
            create.CommandText="PRAGMA application_id";
            Require(Convert.ToInt64(create.ExecuteScalar())==0x4D435031,"unrecognized release ledger");
            create.CommandText="PRAGMA user_version";
            var version = Convert.ToInt64(create.ExecuteScalar());
            Require(version is 1 or 2,"unsupported ledger format");
            create.CommandText="SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='journal'";
            Require(Convert.ToInt64(create.ExecuteScalar())==1,"missing journal");
            create.CommandText = "PRAGMA quick_check";
            Require((string?)create.ExecuteScalar()=="ok","damaged ledger");
            if (version == 1)
            {
                create.CommandText = "SELECT count(*) FROM journal WHERE receipt IS NULL";
                Require(Convert.ToInt64(create.ExecuteScalar()) == 0, "settle open releases before upgrading");
                // A verified, closed journal is copied once before the one-way schema change.
                _ = ReadJournal(tx, false);
                var backup = db.DataSource + ".v1.bak";
                using (File.Open(backup, FileMode.CreateNew, FileAccess.Write)) { }
                using var copy = new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=backup,Pooling=false}.ToString());
                copy.Open();
                using var source = new SqliteConnection(db.ConnectionString);
                source.Open();
                source.BackupDatabase(copy);
                create.CommandText=ProgressSchema;
                create.ExecuteNonQuery();
            }
            create.CommandText="SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='progress'";
            Require(Convert.ToInt64(create.ExecuteScalar())==1,"missing ledger history");
            tx.Commit();
            return;
        }
        create.CommandText = """
            PRAGMA application_id=0x4D435031;
            PRAGMA user_version=1;
            CREATE TABLE journal(
                seq INTEGER PRIMARY KEY, id TEXT UNIQUE NOT NULL, body TEXT NOT NULL,
                approval TEXT NOT NULL, receipt TEXT)
            """ + ";" + ProgressSchema;
        create.ExecuteNonQuery();
        tx.Commit();
    }

    public void Dispose() => db.Dispose();

    private const string ProgressSchema = """
        CREATE TABLE progress(id TEXT NOT NULL, stage TEXT NOT NULL, evidence TEXT NOT NULL,
            PRIMARY KEY(id,stage));
        PRAGMA user_version=2;
        """;

    private sealed record Entry(int Sequence, string Id, JsonObject Plan, string? Receipt, JsonObject Steps)
    {
        public string? Service => Plan["service"]?.GetValue<string>();
        public bool Pending => Receipt == null;
        public bool Applied => !Pending && !Steps.ContainsKey("cancelled") && !Steps.ContainsKey("restored");
    }

    private List<Entry> ReadJournal(SqliteTransaction tx, bool includeSteps = true)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        var progress = new Dictionary<string,JsonObject>();
        if (includeSteps)
        {
            command.CommandText = "SELECT id,stage,evidence FROM progress ORDER BY rowid";
            using var steps = command.ExecuteReader();
            while (steps.Read())
            {
                var id = steps.GetString(0);
                if (!progress.TryGetValue(id,out var events)) progress[id] = events = new();
                events.Add(steps.GetString(1),Parse(steps.GetString(2)));
            }
        }
        command.CommandText = "SELECT seq,id,body,receipt,approval FROM journal ORDER BY seq";
        using var reader = command.ExecuteReader();
        var rows = new List<Entry>();
        while (reader.Read())
        {
            var plan = Parse(reader.GetString(2));
            var id = reader.GetString(1);
            var seq = reader.GetInt32(0);
            Require(seq == rows.Count+1 && Digest(plan) == id && !string.IsNullOrWhiteSpace(reader.GetString(4)),
                "damaged journal");
            int anchor = plan.Number("seq")-1;
            Require(seq==1 ? anchor==0 && plan.Text("kind")=="initialization" :
                anchor>0 && anchor<seq && plan.Text("previous")==rows[anchor-1].Id, "invalid journal predecessor");
            var receipt = reader.IsDBNull(3) ? null : reader.GetString(3);
            if (receipt != null) Observation.Hash(receipt);
            progress.Remove(id,out var events);
            rows.Add(new(seq,id,plan,receipt,events ?? new()));
        }
        Require(progress.Count==0,"orphan release evidence");
        return rows;
    }

    // A receipt commits just its unit. Never replay a concurrent plan's entire stale snapshot.
    private static JsonObject Confirmed(List<Entry> rows)
    {
        JsonObject? state = null;
        foreach (var row in rows.Where(r => r.Applied))
        {
            var after = row.Plan.Obj("after");
            if (row.Service is not string name) state = after.DeepClone().AsObject();
            else state!.Obj("services")[name] = after.Obj("services")[name]!.DeepClone();
        }
        return state ?? throw new InvalidDataException("missing initialization");
    }

    private static void CheckObserved(List<Entry> rows, JsonObject observed)
    {
        var expected = Confirmed(rows);
        foreach (var row in rows.Where(r=>r.Pending && r.Service!=null))
        {
            var name = row.Service!;
            var next = row.Plan.Obj("after").Obj("services")[name];
            if (JsonNode.DeepEquals(observed.Obj("services")[name],next))
                expected.Obj("services")[name] = next!.DeepClone();
        }
        Require(JsonNode.DeepEquals(expected,observed),"pending or stale observation");
    }

    private void Step(SqliteTransaction tx,Entry row,string stage,JsonObject evidence)
    {
        if (row.Steps.ContainsKey(stage))
        {
            Require(JsonNode.DeepEquals(row.Steps[stage],evidence),"conflicting progress receipt");
            return;
        }
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO progress VALUES($id,$stage,$evidence)";
        command.Parameters.AddWithValue("$id",row.Id);
        command.Parameters.AddWithValue("$stage",stage);
        command.Parameters.AddWithValue("$evidence",Encode(evidence));
        command.ExecuteNonQuery();
    }

    private void Insert(SqliteTransaction tx, JsonObject plan, string approval, string? receipt)
    {
        Require(!string.IsNullOrWhiteSpace(approval),"missing approval");
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO journal(id,body,approval,receipt) VALUES($id,$body,$approval,$receipt)";
        cmd.Parameters.AddWithValue("$id",Digest(plan));
        cmd.Parameters.AddWithValue("$body",Encode(plan));
        cmd.Parameters.AddWithValue("$approval",approval);
        cmd.Parameters.AddWithValue("$receipt",(object?)receipt ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static JsonObject Propose(List<Entry> rows, JsonObject observed, JsonArray snapshot,
        JsonObject input, bool platform, JsonObject? approval = null)
    {
        Require(rows.Count>0 && !rows.Any(r=>r.Pending && (platform || r.Service==null || r.Service==input.Text("service"))),
            "pending or stale observation");
        CheckObserved(rows,observed);
        // Two independently reviewed plans can share an audit anchor. A newer release
        // of this unit (including cancellation) or any platform transition invalidates it.
        int anchor = approval?.Number("seq")-1 ?? rows.Count;
        Require(anchor>0 && anchor<=rows.Count && rows.Skip(anchor).All(r=>!platform && r.Service!=null &&
            r.Service!=input.Text("service")),"stale approval");
        // A peer already open at review can finish without appending another row.
        // Bind its ID at proposal time, and allow only its reviewed image transition.
        var peers = new JsonObject();
        if (!platform && approval==null)
            foreach (var peer in rows.Where(r=>r.Pending))
                peers.Add(peer.Service!, peer.Id);
        if (!platform && approval!=null)
        {
            var baseline=approval.Obj("before");
            var normalized=observed.DeepClone().AsObject();
            var transitions=rows.Skip(anchor).ToList();
            if (approval["openPeers"] is JsonObject prior)
            {
                foreach (var (name,id) in prior)
                {
                    var peer=rows.Take(anchor).LastOrDefault(r=>r.Service==name || r.Service==null);
                    Require(name!=input.Text("service") && peer?.Service==name && peer.Id==id!.GetValue<string>(),
                        "unrecognized concurrent release");
                    peers.Add(name,peer!.Id);
                    transitions.Add(peer);
                }
            }
            foreach (var peer in transitions)
            {
                var name=peer.Service!;
                var original=baseline.Obj("services").Obj(name).Text("image");
                if (peer.Plan.Obj("before").Obj("services").Obj(name).Text("image")==original ||
                    peer.Plan.Obj("after").Obj("services").Obj(name).Text("image")==original)
                    normalized.Obj("services").Obj(name)["image"]=original;
            }
            Require(JsonNode.DeepEquals(normalized,baseline),"stale platform or service");
            observed=baseline;
        }
        var plan = new JsonObject { ["seq"]=anchor+1, ["previous"]=rows[anchor-1].Id,
            ["before"]=observed.DeepClone(), ["evidence"]=input.Text("evidence") };
        if (peers.Count>0) plan["openPeers"]=peers;
        Observation.Hash(input.Text("evidence"));
        if (platform)
        {
            var candidate = input.Obj("candidate");
            Observation.State(candidate);
            var services = observed.Obj("services");
            Observation.Isolation(services.Select(p => p.Key).Union(candidate.Obj("services").Select(p => p.Key)));
            Require(candidate.ContainsKey("runtime") == observed.ContainsKey("runtime"),"cannot switch release layout");
            Require(candidate.Text("environment") == observed.Text("environment") &&
                candidate.Number("revision") > observed.Number("revision") && candidate.Text("manifest") != observed.Text("manifest") &&
                candidate.Text("active") != observed.Text("active") &&
                (observed["epoch"] == null || candidate.Number("epoch") > observed.Number("epoch")), "invalid platform transition");
            var after = candidate.DeepClone().AsObject();
            foreach (var (key,item) in after.Obj("services"))
            {
                if (services[key] is not JsonObject old) continue;
                foreach (var field in new[] { "deployment","container","contract","rights","sdk" })
                    Require(old.Text(field)==item!.Text(field),"incompatible platform");
                if (observed.ContainsKey("runtime"))
                    Require(Observation.Repository(old.Text("image")) == Observation.Repository(item!.Text("image")),"business repository drift");
                item!["image"] = old.Text("image");
            }
            if (observed.ContainsKey("runtime"))
            {
                // A changed contract or SDK needs a previously completed withdrawal.
                // Bind the old and new service identities and the drain proof to this approval.
                var upgrades=new JsonObject();
                foreach (var (service,next) in after.Obj("services"))
                {
                    if (services.ContainsKey(service)) continue;
                    var historic=rows.LastOrDefault(r=>r.Applied && (r.Service==null || r.Service==service) &&
                        r.Plan.Obj("after").Obj("services").ContainsKey(service));
                    if (historic==null) continue;
                    var old=historic.Plan.Obj("after").Obj("services").Obj(service);
                    if (new[]{"contract","rights","sdk"}.All(k=>old.Text(k)==next!.Text(k))) continue;
                    var review=input.Obj("upgrades").Obj(service);
                    CheckUpgrade(old,next!.AsObject(),review);
                    upgrades[service]=review.DeepClone();
                }
                if (upgrades.Count!=0 || input.ContainsKey("upgrades"))
                {
                    Require(upgrades.Count!=0 && JsonNode.DeepEquals(upgrades,input["upgrades"]),"unexpected upgrade target");
                    plan["upgrades"]=upgrades;
                }
                Require(candidate.Number("epoch")==checked(observed.Number("epoch")+1),"unexpected catalog epoch");
                var delivery = input.Obj("delivery").DeepClone().AsObject();
                var record = delivery.Obj("record");
                var delta = delivery.Obj("inPlace");
                var digest = delivery.Text("planSha256");
                delivery.Remove("planSha256");
                Require(!delivery["dirty"]!.GetValue<bool>() && digest==Digest(delivery) && digest==input.Text("evidence") &&
                    record.Text("environment")==observed.Text("environment") &&
                    record.Text("previousManifestSha256")==observed.Text("manifest") &&
                    delta.Text("priorPolicy")==observed.Text("active") &&
                    delta["imageReplacements"] is JsonArray { Count:0 } &&
                    JsonNode.DeepEquals(delta["capacity"],Observation.Capacity(services.Select(p=>p.Key)
                        .Union(candidate.Obj("services").Select(p=>p.Key)))) &&
                    record.Text("manifestSha256")==candidate.Text("manifest") &&
                    record.Text("policySha256")==candidate.Text("active") &&
                    record.Number("revision")==candidate.Number("revision") &&
                    delivery.Text("runtimeSha256")==candidate.Obj("runtime").Text("sha256") &&
                    Digest(delivery["runtime"])==delivery.Text("runtimeSha256"),"unbound catalog transition");
                plan["catalogPatch"]=CatalogPatch(snapshot,observed,after,delivery);
                plan["delivery"]=input["delivery"]!.DeepClone();
                plan["continuity"]=Observation.Continuity(snapshot);
            }
            plan["kind"]="platform";
            plan["candidate"]=candidate.DeepClone();
            plan["after"]=after;
        }
        else
        {
            var service = input.Text("service");
            var image = input.Text("image");
            Observation.Image(image);
            Require(Regex.IsMatch(input.Text("commit"),@"\A[a-f0-9]{40}\z") && !string.IsNullOrWhiteSpace(input.Text("version")),"source or version");
            var after = observed.DeepClone().AsObject();
            Require(after.Obj("services").ContainsKey(service),"expected registered business service");
            var item = after.Obj("services").Obj(service);
            if (observed.ContainsKey("runtime"))
                Require(Observation.Repository(image) == Observation.Repository(item.Text("image")),"business repository drift");
            Require(item.Text("image").Split('@')[1] != image.Split('@')[1],"same image");
            item["image"] = image;
            if (input["rollback"] != null)
            {
                var row = rows.SingleOrDefault(r=>r.Sequence==input.Number("rollback"));
                Require(row is { Applied:true } && (row.Service==null || row.Service==service),"unknown rollback");
                var previous = row!.Plan.Obj("after");
                Require(JsonNode.DeepEquals(previous.Obj("services")[service],item) &&
                    new[] {"active","epoch","manifest"}.All(k => JsonNode.DeepEquals(previous[k],observed[k])),"incompatible rollback");
            }
            plan["kind"] = input["rollback"] == null ? "release" : "rollback";
            plan["service"]=service;
            if (observed.ContainsKey("runtime"))
            {
                var meta=Target(snapshot,service).Obj("metadata");
                plan["uid"]=meta.Text("uid");
                plan["resourceVersion"]=meta.Text("resourceVersion");
                plan["generation"]=meta.Number("generation");
                Observation.VerifyRollout(observed,snapshot,service);
            }
            plan["after"]=after;
            plan["commit"]=input.Text("commit");
            plan["version"]=input.Text("version");
            plan["rollback"]=input["rollback"]?.DeepClone();
        }
        return plan;
    }

    internal static void CheckUpgrade(JsonObject old,JsonObject next,JsonObject review)
    {
        Require(review.Count==4 && review.Text("from")==Digest(old) && review.Text("to")==Digest(next) &&
            !string.IsNullOrWhiteSpace(review.Text("approval")) &&
            old.Text("image").Split('@').Last()!=next.Text("image").Split('@').Last(),
            "missing targeted service upgrade");
        Observation.Hash(review.Text("drain"));
    }

    private static JsonObject CatalogMap(JsonArray snapshot) => snapshot.OfType<JsonObject>().Single(o=>
        o.Text("kind")=="ConfigMap" && o.Obj("metadata").Text("name")=="catalog-live");

    internal static JsonArray CatalogPatch(JsonArray snapshot,JsonObject before,JsonObject after,JsonObject delivery)
    {
        var record=delivery.Obj("record");
        var previous=CatalogMap(snapshot);
        var meta=previous.Obj("metadata");
        var desired=new JsonArray(delivery.Obj("runtime").Items("batches").SelectMany(b=>b.Obj("resources").Items("items"))
            .Select(n=>n.DeepClone()).ToArray());
        var data=CatalogMap(desired).Obj("data");
        static string HashBytes(string text) => Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
        Require(!string.IsNullOrWhiteSpace(meta.Text("uid")) && !string.IsNullOrWhiteSpace(meta.Text("resourceVersion")) &&
            Observation.Platform(after,desired)==after.Text("platform") &&
            HashBytes(previous.Obj("data").Text("generic.json"))==delivery.Obj("inPlace").Text("priorProjection") &&
            HashBytes(previous.Obj("data").Text("delegation.json"))==before.Text("active") &&
            HashBytes(data.Text("generic.json"))==record.Text("genericSha256") &&
            HashBytes(data.Text("delegation.json"))==after.Text("active"),"catalog object drift");
        if (delivery.Obj("inPlace")["added"] is JsonArray {Count:0} &&
            delivery.Obj("inPlace")["removed"] is JsonArray {Count:0})
        {
            var projected=snapshot.DeepClone().AsArray();
            CatalogMap(projected)["data"]=data.DeepClone();
            Require(Observation.Platform(after,projected)==after.Text("platform") &&
                JsonNode.DeepEquals(before["services"],after["services"]),"data release modifies unrelated resources");
        }
        var staged=data.DeepClone().AsObject();
        staged.Add("previous-delegation.json",previous.Obj("data").Text("delegation.json"));
        staged.Add("previous-generic.json",previous.Obj("data").Text("generic.json"));
        staged.Add("transition.json",new JsonObject {
            ["previousPolicy"]=before.Text("active"), ["previousProjection"]=delivery.Obj("inPlace").Text("priorProjection"),
            ["policy"]=after.Text("active"), ["projection"]=record.Text("genericSha256")
        }.ToJsonString());
        Require(staged.Sum(p=>System.Text.Encoding.UTF8.GetByteCount(p.Value!.GetValue<string>()))<=1048576,
            "catalog transition exceeds ConfigMap capacity");
        return ReplaceCatalog(previous,staged);
    }

    internal static JsonArray ReplaceCatalog(JsonObject previous,JsonObject data)
    {
        var meta=previous.Obj("metadata");
        Require(!string.IsNullOrWhiteSpace(meta.Text("resourceVersion")),"missing catalog version");
        var patch=new JsonArray();
        foreach (var key in new[]{"namespace","name","uid","resourceVersion"})
            patch.Add(new JsonObject {["op"]="test",["path"]="/metadata/"+key,["value"]=meta.Text(key)});
        patch.Add(new JsonObject {["op"]="test",["path"]="/data",["value"]=previous["data"]!.DeepClone()});
        patch.Add(new JsonObject {["op"]="replace",["path"]="/data",["value"]=data.DeepClone()});
        return patch;
    }

    internal static JsonObject FinalCatalog(JsonObject plan,JsonObject live)
    {
        var staged=plan["catalogPatch"]![5]!["value"]!.AsObject();
        Require(live.Obj("metadata").Text("uid")==plan["catalogPatch"]![2]!.Text("value") &&
            JsonNode.DeepEquals(staged,live["data"]) &&
            live.Obj("metadata").Text("resourceVersion")!=plan["catalogPatch"]![3]!.Text("value"),
            "unverified catalog transition");
        var final=staged.DeepClone().AsObject();
        foreach (var key in new[]{"previous-delegation.json","previous-generic.json","transition.json"})
            Require(final.Remove(key),"incomplete catalog transition");
        return final;
    }

    private static JsonObject Target(JsonArray snapshot,string service) =>
        snapshot.OfType<JsonObject>().Single(o=>o.Text("kind")=="Deployment" && o.Obj("metadata").Text("name")==service);

    private static JsonArray Patch(JsonObject plan, JsonObject deployment)
    {
        var name = plan.Text("service");
        var item = plan.Obj("before").Obj("services").Obj(name);
        int index = Observation.Match(deployment,item);
        var path = $"/spec/template/spec/containers/{index}/";
        var patch = new JsonArray();
        void Op(string op, string field, string value) => patch.Add(new JsonObject { ["op"]=op, ["path"]=field, ["value"]=value });
        if (plan.Obj("before").ContainsKey("runtime"))
        {
            Op("test","/metadata/namespace",plan.Obj("before").Text("environment"));
            Op("test","/metadata/name",item.Text("deployment"));
        }
        foreach (var field in new[] { "uid","resourceVersion" })
        {
            var value=deployment.Obj("metadata").Text(field);
            Require(!string.IsNullOrWhiteSpace(value),"missing live metadata");
            Op("test","/metadata/"+field,value);
        }
        Op("test",path+"name",item.Text("container"));
        Op("test",path+"image",item.Text("image"));
        Op("replace",path+"image",plan.Obj("after").Obj("services").Obj(name).Text("image"));
        return patch;
    }

    public JsonObject Run(JsonObject request)
    {
        var action = request.Text("action");
        using var tx = db.BeginTransaction(deferred: action is "status" or "propose" or "platform");
        var result = Apply(tx,action,request);
        tx.Commit();
        return result;
    }

    private JsonObject Apply(SqliteTransaction tx, string action, JsonObject request)
    {
        var rows = ReadJournal(tx);
        if (action == "status")
        {
            var pending=rows.Where(r=>r.Pending).ToArray();
            var status = new JsonObject { ["pending"]=pending.LastOrDefault()?.Plan.DeepClone(),
                ["active"]=pending.Length==0 ? rows.LastOrDefault(r=>r.Applied)?.Plan.DeepClone() : null };
            if (rows.Count>0)
            {
                status["confirmed"]=Confirmed(rows);
                if (status["active"] is JsonObject last)
                {
                    // Report actual ledger order and merged state, never a peer's stale before-image.
                    status["active"]=new JsonObject { ["seq"]=rows.Last(r=>r.Applied).Sequence,
                        ["id"]=Digest(last),["after"]=status["confirmed"]!.DeepClone() };
                }
                status["open"]=new JsonArray(pending.Select(p=>(JsonNode)new JsonObject
                    {["id"]=p.Id,["sequence"]=p.Sequence,["plan"]=p.Plan.DeepClone(),["steps"]=p.Steps.DeepClone()}).ToArray());
                if (request["id"]!=null)
                {
                    var entry=rows.Single(r=>r.Id==request.Text("id"));
                    status["record"]=new JsonObject {["sequence"]=entry.Sequence,["plan"]=entry.Plan.DeepClone(),["steps"]=entry.Steps.DeepClone(),["receipt"]=entry.Receipt};
                }
            }
            return status;
        }
        var observed = request.Obj("observed");
        var snapshot = request["objects"]!.AsArray();
        // At preparation the volume already contains the candidate, but the DB head is still old.
        if (action=="reconcile" && request["stage"]?.ToString() is "prepared" or "activated" && observed.ContainsKey("runtime"))
        {
            var pending=rows.Single(r=>r.Id==request.Text("id") && r.Pending && r.Service==null);
            var projected=snapshot.DeepClone().AsArray();
            CatalogMap(projected)["data"]=FinalCatalog(pending.Plan,CatalogMap(snapshot));
            Observation.Live(pending.Plan.Obj("after"),projected);
        }
        else Observation.Live(observed,snapshot);
        switch (action)
        {
            case "initialize":
                Require(rows.Count==0,"ledger already initialized");
                Observation.VerifyRollout(observed,snapshot);
                var initialization = new JsonObject { ["seq"]=1,["kind"]="initialization",["after"]=observed.DeepClone(),["previous"]=null };
                Insert(tx,initialization,request.Text("approval"),Digest(observed));
                return initialization;
            case "platform":
            case "propose":
                var candidate = request.Obj("candidate");
                if (action=="propose" && observed.ContainsKey("runtime"))
                    Require(candidate.All(p=>p.Key is "service" or "image" or "commit" or "version" or "evidence" or "rollback"),
                        "implementation release can only change the target image");
                if (action=="platform") Observation.Live(candidate.Obj("candidate"),request["candidateObjects"]!.AsArray());
                var proposed = Propose(rows,observed,snapshot,candidate,action=="platform");
                return new JsonObject { ["plan"]=proposed,["id"]=Digest(proposed) };
            case "begin":
                var plan = request.Obj("plan");
                var platform = plan.Text("kind")=="platform";
                var input = plan.DeepClone().AsObject();
                JsonArray? patch = null;
                if (platform) Observation.Live(plan.Obj("candidate"),request["candidateObjects"]!.AsArray());
                else
                {
                    var deployment = request.Obj("deployment");
                    Require(snapshot.Any(item => JsonNode.DeepEquals(item,deployment)),"target must match live snapshot");
                    input["image"]=plan.Obj("after").Obj("services").Obj(plan.Text("service")).Text("image");
                    patch=Patch(plan,deployment);
                }
                var expected = Propose(rows,observed,snapshot,input,platform,plan);
                var id = Digest(expected);
                Require(id==request.Text("approvedId") && id==Digest(plan),"approval or plan mismatch");
                Insert(tx,expected,request.Text("approval"),null);
                var result=expected.Obj("after").DeepClone().AsObject();
                if (!platform)
                {
                    result=observed.DeepClone().AsObject();
                    result.Obj("services")[plan.Text("service")]=expected.Obj("after").Obj("services")[plan.Text("service")]!.DeepClone();
                }
                return new JsonObject { ["id"]=id,["sequence"]=rows.Count+1,["after"]=result,["patch"]=patch,["catalogPatch"]=expected["catalogPatch"]?.DeepClone() };
            case "reconcile":
                return Reconcile(tx,rows,request,observed,snapshot);
            default: throw new InvalidDataException("unsupported action");
        }
    }

    private JsonObject Reconcile(SqliteTransaction tx,List<Entry> rows,JsonObject request,JsonObject observed,JsonArray snapshot)
    {
        var row=rows.SingleOrDefault(r=>r.Id==request.Text("id")) ?? throw new InvalidDataException("unknown plan");
        var stage=request["stage"]?.GetValue<string>() ?? "active";
        JsonObject Status(string label) => new() { ["status"]=label };
        if (!row.Pending)
        {
            Require(row.Receipt==request.Text("receipt") && (row.Applied ? stage=="active" :
                stage is "cancelled" or "restored" && JsonNode.DeepEquals(row.Steps[stage],request.Obj("evidence"))),
                "conflicting receipt");
            return Status(stage);
        }
        var plan=row.Plan;
        var before=plan.Obj("before");
        var after=plan.Obj("after");
        var bound=observed.ContainsKey("runtime");
        if (row.Service is string name)
        {
            CheckObserved(rows,observed);
            var current=observed.Obj("services").Obj(name);
            var unchanged=JsonNode.DeepEquals(current,before.Obj("services")[name]);
            var deployment=Target(snapshot,name);
            var meta=deployment.Obj("metadata");
            if (bound) Require(meta.Text("uid")==plan.Text("uid"),"deployment was replaced");
            if (bound && !unchanged)
                Require(meta.Number("generation")==checked(plan.Number("generation")+1) &&
                    meta.Text("resourceVersion")!=plan.Text("resourceVersion"),"unexpected deployment generation");
            if (stage=="recover" && bound && !unchanged)
            {
                var reverse=new JsonObject { ["service"]=name,["before"]=after.DeepClone(),["after"]=before.DeepClone() };
                var patch=Patch(reverse,deployment);
                var recovery=new JsonObject { ["failed"]=row.Id,["patch"]=patch,["evidence"]=request.Text("evidence") };
                Observation.Hash(recovery.Text("evidence"));
                var id=Digest(recovery);
                if (!request.ContainsKey("approvedId")) return new() { ["recovery"]=recovery,["id"]=id };
                Require(request.Text("approvedId")==id && !string.IsNullOrWhiteSpace(request.Text("approval")),
                    "recovery approval mismatch");
                recovery["approval"]=request.Text("approval");
                Step(tx,row,"recover",recovery);
                return new() { ["patch"]=patch.DeepClone(),["id"]=id,["status"]="recovering" };
            }
            if (stage is "cancelled" or "restored")
            {
                Require(bound && unchanged && row.Steps.ContainsKey("recover")==(stage=="restored") &&
                    meta.Text("resourceVersion")!=plan.Text("resourceVersion") &&
                    (stage=="cancelled" ? meta.Number("generation")==plan.Number("generation") :
                        meta.Number("generation")==checked(plan.Number("generation")+2)),"unfenced or incomplete recovery");
                Observation.VerifyRollout(observed,snapshot,name);
                CloseWithProof(tx,row,stage,request);
            }
            else
            {
                Require(stage=="active" && !row.Steps.ContainsKey("recover"),"pending recovery");
                if (unchanged) return Status("not-applied");
                Observation.VerifyRollout(observed,snapshot,name);
            }
        }
        else
        {
            var unchanged=JsonNode.DeepEquals(observed,before);
            Require(unchanged || JsonNode.DeepEquals(observed,after),"platform drift");
            if (bound)
            {
                Require(CatalogMap(snapshot).Obj("metadata").Text("uid")==plan["catalogPatch"]![2]!.Text("value"),
                    "catalog object replaced");
                Require(JsonNode.DeepEquals(plan["continuity"],Observation.Continuity(snapshot)),"shared rollout during catalog change");
                if (stage=="cancelled")
                {
                    Require(unchanged && !row.Steps.ContainsKey("activated") &&
                        CatalogMap(snapshot).Obj("metadata").Text("resourceVersion")!=plan["catalogPatch"]![3]!.Text("value"),
                        "catalog already active or old patch still valid");
                    CloseWithProof(tx,row,stage,request);
                }
                else if (stage is "prepared" or "activated" or "confirmed")
                {
                    Require(stage=="prepared" ? unchanged && !row.Steps.ContainsKey("activated") :
                        !unchanged && row.Steps.ContainsKey(stage=="activated" ? "prepared" : "activated"),
                        "catalog stage out of order");
                    var evidence=request.Obj("evidence");
                    Require(evidence.Text("plan")==plan.Text("evidence") && evidence.Text("manifest")==observed.Text("manifest") &&
                        evidence.Number("epoch")==observed.Number("epoch"),"wrong activation head");
                    Observation.Hash(evidence.Text("receipt"));
                    if (stage=="confirmed")
                        Observation.CheckReplicas(plan.Obj("delivery"),snapshot,evidence);
                    Step(tx,row,stage,evidence);
                    var result=Status(stage);
                    if (stage=="activated")
                    {
                        var live=CatalogMap(snapshot);
                        result["finalizePatch"]=ReplaceCatalog(live,FinalCatalog(plan,live));
                    }
                    return result;
                }
                else
                {
                    Require(stage=="active","invalid catalog stage");
                    if (unchanged && !row.Steps.ContainsKey("activated")) return Status("not-applied");
                    Require(!unchanged && row.Steps.ContainsKey("confirmed"),"missing replica confirmations");
                    Observation.VerifyRollout(observed,snapshot);
                }
            }
            else
            {
                Require(stage=="active","invalid offline stage");
                if (unchanged) return Status("not-applied");
            }
        }
        var receipt=request.Text("receipt");
        Observation.Hash(receipt);
        using var update=db.CreateCommand();
        update.Transaction=tx;
        update.CommandText="UPDATE journal SET receipt=$receipt WHERE id=$id AND receipt IS NULL";
        update.Parameters.AddWithValue("$receipt",receipt);
        update.Parameters.AddWithValue("$id",row.Id);
        Require(update.ExecuteNonQuery()==1,"missing pending plan");
        return Status(stage);
    }

    private void CloseWithProof(SqliteTransaction tx,Entry row,string stage,JsonObject request)
    {
        var proof=request.Obj("evidence");
        Observation.Hash(proof.Text("fence"));
        Require(!string.IsNullOrWhiteSpace(proof.Text("approval")) && proof.Text("id")==row.Id &&
            proof.Text("receipt")==request.Text("receipt"),"missing cancellation or recovery proof");
        Step(tx,row,stage,proof);
    }
}
