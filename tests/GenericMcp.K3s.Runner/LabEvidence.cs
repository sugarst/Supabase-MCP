using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;

// Re-evaluate saved probe results without contacting a cluster. A receipt never establishes liveness.
internal static class LabEvidence
{
    internal static readonly string[] Images=["db","auth","kc","adapter","edge","postgrest","router","generic","order","delegation"];
    internal static void Owner(string profile,string name)
    {
        Require(profile is "m0" or "m1" or "m2" or "m3" or "m4","invalid profile");
        Require(Regex.IsMatch(name,@"\Amcp-verify-"+profile+"-[a-f0-9]{8}\\z"),"wrong namespace");
    }

    internal static JsonObject Digests(JsonObject images)
    {
        Require(images.Count==Images.Length,"ten pinned images required");
        var result=new JsonObject();
        foreach (var key in Images)
        {
            var image=images.Text(key);
            Observation.Image(image);
            result[key]=image.Split('@')[1];
        }
        return result;
    }

    internal static string ImageKey(string name)=>name switch
    {
        "gateway"=>"router", "client" or "relay"=>"adapter", _=>name
    };

    internal static void Runtime(JsonArray pods,JsonObject expected,string ns)
    {
        var observed=new HashSet<string>();
        var delegation=0;
        var seen=new HashSet<string>();
        Require(pods.All(p=>p is JsonObject),"invalid pod");
        foreach (var pod in pods.OfType<JsonObject>())
        {
            var meta=pod.Obj("metadata");
            Require(meta.Text("namespace")==ns && seen.Add(meta.Text("name")),"wrong or duplicate pod");
            if (meta["deletionTimestamp"]!=null) continue;
            var containers=pod.Obj("spec").Items("containers").Select(c=>c.Text("name")).ToHashSet();
            Require(containers.Count>0 && containers.Count==pod.Obj("spec").Items("containers").Count(),"empty or duplicate container");
            foreach (var status in pod.Obj("status").Items("containerStatuses"))
            {
                var name=status.Text("name");
                var key=ImageKey(name);
                var image=status.Text("imageID");
                Require(containers.Remove(name) && status["ready"]!.GetValue<bool>() &&
                    (image==expected.Text(key) || image.EndsWith("@"+expected.Text(key),StringComparison.Ordinal)),"unready or unapproved container");
                observed.Add(key);
            }
            Require(containers.Count==0,"missing container");
            if (meta.Obj("labels").Text("app")=="delegation")
            {
                Require(pod.Obj("status").Items("containerStatuses").Any(c=>c.Text("name")=="delegation"),"missing delegation container");
                delegation++;
            }
        }
        Require(delegation==2 && observed.SetEquals(Images),"incomplete runtime");
    }

    internal static void Metrics(string profile,JsonObject result)
    {
        var metrics=result["metrics"] as JsonObject ?? throw new InvalidDataException("missing metrics");
        int Integer(string key) => metrics[key] is JsonValue field && field.TryGetValue<int>(out var n)
            ? n : throw new InvalidDataException("expected integer metric");
        var steps=profile switch
        {
            "m0"=>"linked rotated suspend resume revoked disable enable contain release data-revoked tenant audit",
            "m1"=>"disable enable rapid block release tenant audit",
            "m2" or "m3" or "m4"=>"issued expire sample scoped restart renewed disable enable clean",
            _=>throw new InvalidDataException("invalid profile")
        };
        Require(result["steps"] is JsonArray actual && actual.Select(s=>s?.ToString()).SequenceEqual(steps.Split()),
            "missing or reordered probe");
        var required=Parse(profile switch
        {
            "m0"=>"""
                {"keycloakTTL":75,"supabaseTTL":80,"keycloakRefreshAfterRevoke":400,"suspensionStatus":403,
                 "tenantChangeStatus":403,"deniedBeforeExpiry":true,"disabledStatus":403,"disabledRefresh":400,
                 "keycloakFirstStatus":403,"suspendedMcp":403,"unblockedMcp":403,"afterReverify":403,
                 "supabaseUserAfterLogout":403,"supabaseFirstStatus":403}
                """,
            "m1"=>"""
                {"internalRejected":403,"patOff":401,"disabled":403,"restored":403,"oldLink":403,"needsReverify":409,
                 "afterReverify":403,"rapid":403,"rapidOldLink":403,"blocked":403,"released":403,
                 "oldAfterRelease":403,"recovered":1,"tenant":403}
                """,
            _=>"""
                {"catalog":8,"rows":36,"crossPat":404,"crossOAuth":404,"direct":403,"wrongScope":403,"replay":403,
                 "tokenLimit":409,"renewals":2,"rotated":401,"revoked":401,"revokedAll":401,"disabled":403,"recovered":1}
                """
        });
        var recovery="verified";
        var extras=0;
        if (profile=="m0")
        {
            if (metrics["oldAccessAfterEnable"] is not JsonValue access || !access.TryGetValue<bool>(out var old))
                throw new InvalidDataException("missing M0 access observation");
            Require(JsonNode.DeepEquals(result["status"],"feasibility-only") && Integer("supabaseRefreshAfterLogout") is 400 or 401 or 403 &&
                Integer("oldMcpAfterEnable")==403,"inconsistent M0 recovery");
            foreach (var key in new[]{"keycloakDeniedMs","supabaseDeniedMs","suspensionProbeMs","disabledProbeMs"})
                Require(Integer(key) is >=0 and <=5000,"denial outside probe window");
            extras=7;
            recovery=old?"provider-restored-platform-denied":"no-reactivation-observed";
        }
        if (profile=="m1")
        {
            Require(Integer("oldRefresh") is 400 or 403 && JsonNode.DeepEquals(result["restart"],"preserved"),"restart not verified");
            recovery="enforced";
            extras=1;
        }
        Require(metrics.Count==required.Count+extras && required.All(p=>JsonNode.DeepEquals(p.Value,metrics[p.Key])) &&
            JsonNode.DeepEquals(result["recovery"],recovery),"unexpected probe metrics");
    }

    internal static JsonObject Verify(string profile,string directory,string ns)
    {
        return VerifyReceipts(profile,ns,Read(Path.Combine(directory,"images.json")),
            key=>Read(Path.Combine(directory,key+".json")));
    }

    internal static JsonObject VerifyRun(string profile,string ns,string uid,JsonObject images,JsonObject evidence)
    {
        var keys=new HashSet<string>();
        var record=VerifyReceipts(profile,ns,images,key=>
        {
            Require(evidence[key] is JsonObject,"missing lab receipt");
            var value=evidence.Obj(key).DeepClone().AsObject();
            Require(value["uid"]?.ToString()==uid && keys.Add(key),"lab run UID mismatch");
            value.Remove("uid");
            return value;
        });
        Require(evidence.Count==keys.Count,"unexpected lab receipt");
        return record;
    }

    private static JsonObject VerifyReceipts(string profile,string ns,JsonObject images,Func<string,JsonObject> read)
    {
        Owner(profile,ns);
        var expected=Digests(images);
        var record=new JsonObject {["namespace"]=ns};
        record["runtimeImages"]=expected;
        JsonObject Receipt(string key,bool runtime)
        {
            var value=read(key);
            Require(value.Text("namespace")==ns,"evidence from a different run");
            value.Remove("namespace");
            if (runtime)
            {
                var field=profile=="m0"?"images":"runtimeImages";
                Require(JsonNode.DeepEquals(value[field],expected) &&
                    !value.ContainsKey("assemblySha256"),"image mismatch or retired assembly override");
                value.Remove(field);
            }
            record[key]=value;
            return value;
        }
        if (profile!="m0")
            Require(Candidate.Strings(Receipt("checks",false)["passed"]!).SequenceEqual(["inventory","extension","nonempty","governed"]),"database checks missing");
        var portal=profile is "m3" or "m4";
        Metrics(profile,Receipt(portal?"regression":"result",true));
        if (profile=="m4")
            Require(JsonNode.DeepEquals(Receipt("native",true),Parse("""
                {"anonymous":401,"restricted":7,"insufficientScope":403,"full":8,"expired":401,"renewed":200,
                 "sessionEnded":403,"loggedOut":401,"rls":true,"cancelled":true,"businessTraces":4}
                """)),"native client regression");
        if (portal)
        {
            Require(JsonNode.DeepEquals(Receipt("browser",true),Parse("""
                {"replicas":2,"csrf":403,"cookieOnly":[401,401],"tools":2,"afterExpiry":200,
                 "logout":"cookie-revoked-pat-active","lifecycle":true}
                """)),"portal regression");
            var rollback=Receipt("rollback",profile=="m4");
            Require(rollback.Number("oauthTools")==8 &&
                JsonNode.DeepEquals(rollback[profile=="m4"?"discovery":"portal"],Decode("[404,200]")) &&
                (profile!="m4" || rollback["gatewayTrustUnchanged"]!.GetValue<bool>()),"missing recovery evidence");
        }
        return record;
    }
}
