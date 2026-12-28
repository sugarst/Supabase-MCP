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
            Require(Convert.ToInt64(create.ExecuteScalar())==1,"unsupported ledger format");
            create.CommandText="SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='journal'";
            Require(Convert.ToInt64(create.ExecuteScalar())==1,"missing journal");
            tx.Commit();
            return;
        }
        create.CommandText = """
            PRAGMA application_id=0x4D435031;
            PRAGMA user_version=1;
            CREATE TABLE journal(
                seq INTEGER PRIMARY KEY, id TEXT UNIQUE NOT NULL, body TEXT NOT NULL,
                approval TEXT NOT NULL, receipt TEXT)
            """;
        create.ExecuteNonQuery();
        tx.Commit();
    }

    public void Dispose() => db.Dispose();

    private (JsonObject Plan, bool Active)? Last(SqliteTransaction tx, int? sequence=null, bool pending=false)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT seq,id,body,receipt FROM journal " +
            (sequence != null ? "WHERE seq=$seq " : pending ? "WHERE receipt IS NULL " : "") + "ORDER BY seq DESC LIMIT 1";
        if (sequence != null) command.Parameters.AddWithValue("$seq",sequence.Value);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var plan = Parse(reader.GetString(2));
        Require(plan.Number("seq") == reader.GetInt32(0) && Digest(plan) == reader.GetString(1),"damaged journal");
        var active = !reader.IsDBNull(3);
        if (active) Observation.Hash(reader.GetString(3));
        return (plan, active);
    }

    private void Insert(SqliteTransaction tx, JsonObject plan, string approval, string? receipt)
    {
        Require(!string.IsNullOrWhiteSpace(approval),"missing approval");
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO journal(seq,id,body,approval,receipt) VALUES($seq,$id,$body,$approval,$receipt)";
        cmd.Parameters.AddWithValue("$seq",plan.Number("seq"));
        cmd.Parameters.AddWithValue("$id",Digest(plan));
        cmd.Parameters.AddWithValue("$body",Encode(plan));
        cmd.Parameters.AddWithValue("$approval",approval);
        cmd.Parameters.AddWithValue("$receipt",(object?)receipt ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private JsonObject Propose(SqliteTransaction tx, JsonObject observed, JsonObject input, bool platform)
    {
        var head = Last(tx);
        Require(head is { Active:true } && JsonNode.DeepEquals(head.Value.Plan["after"], observed),"pending or stale observation");
        var prior = head!.Value.Plan;
        var plan = new JsonObject { ["seq"]=checked(prior.Number("seq")+1), ["previous"]=Digest(prior),
            ["before"]=observed.DeepClone(), ["evidence"]=input.Text("evidence") };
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
                var row = Last(tx,input.Number("rollback"));
                Require(row is { Active:true },"unknown rollback");
                var previous = row!.Value.Plan.Obj("after");
                Require(JsonNode.DeepEquals(previous.Obj("services")[service],item) &&
                    new[] {"active","epoch","manifest"}.All(k => JsonNode.DeepEquals(previous[k],observed[k])),"incompatible rollback");
            }
            plan["kind"] = input["rollback"] == null ? "release" : "rollback";
            plan["service"]=service;
            plan["after"]=after;
            plan["commit"]=input.Text("commit");
            plan["version"]=input.Text("version");
            plan["rollback"]=input["rollback"]?.DeepClone();
        }
        return plan;
    }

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
        if (action == "status")
        {
            var pending = Last(tx,pending:true);
            return new JsonObject { ["pending"]=pending?.Plan, ["active"]=pending == null ? Last(tx)?.Plan : null };
        }
        var observed = request.Obj("observed");
        var snapshot = request["objects"]!.AsArray();
        Observation.Live(observed,snapshot);
        switch (action)
        {
            case "initialize":
                Require(Last(tx)==null,"ledger already initialized");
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
                var proposed = Propose(tx,observed,candidate,action=="platform");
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
                var expected = Propose(tx,observed,input,platform);
                var id = Digest(expected);
                Require(id==request.Text("approvedId") && id==Digest(plan),"approval or plan mismatch");
                Insert(tx,expected,request.Text("approval"),null);
                return new JsonObject { ["id"]=id,["after"]=expected["after"]!.DeepClone(),["patch"]=patch };
            case "reconcile":
                var last = Last(tx) ?? throw new InvalidDataException("empty ledger");
                Require(Digest(last.Plan)==request.Text("id"),"stale plan");
                if (!last.Active && JsonNode.DeepEquals(observed,last.Plan["before"])) return new JsonObject { ["status"]="not-applied" };
                Require(JsonNode.DeepEquals(observed,last.Plan["after"]),"conflict: freeze and investigate");
                if (!last.Active)
                {
                    Observation.VerifyRollout(observed,snapshot,last.Plan["service"]?.GetValue<string>());
                    var receipt = request.Text("receipt");
                    Observation.Hash(receipt);
                    using var update = db.CreateCommand();
                    update.Transaction=tx;
                    update.CommandText="UPDATE journal SET receipt=$receipt WHERE id=$id AND receipt IS NULL";
                    update.Parameters.AddWithValue("$receipt",receipt);
                    update.Parameters.AddWithValue("$id",request.Text("id"));
                    Require(update.ExecuteNonQuery()==1,"missing pending plan");
                }
                return new JsonObject { ["status"]="active" };
            default: throw new InvalidDataException("unsupported action");
        }
    }
}
