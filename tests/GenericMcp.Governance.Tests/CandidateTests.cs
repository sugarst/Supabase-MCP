using System.Text.Json.Nodes;
using static Canonical;

public sealed class CandidateTests
{
    [Theory]
    [InlineData("clean")]
    [InlineData("dirty")]
    [InlineData("shared")]
    [InlineData("drift")]
    [InlineData("isolation")]
    [InlineData("stale")]
    public void ActivationBindsSourceAndTwoApprovals(string mode)
    {
        var plan = Parse("""{"identity":{"workloads":[]},"record":{"revision":1}}""");
        plan["dirty"] = mode == "dirty";
        plan["isolation"] = Observation.Isolation(mode == "isolation" ? ["order"] : []);
        plan["planSha256"] = Digest(plan);
        var approval = new JsonObject
        {
            ["businessApproval"] = "B/1", ["dataApproval"] = mode == "shared" ? "B/1" : "D/2",
            ["planSha256"] = mode == "stale" ? new string('0', 64) : plan.Text("planSha256")
        };
        if (mode == "drift") plan.Obj("record")["revision"] = 2;
        var before = Digest(plan);
        if (mode == "clean") Assert.Contains("mcp_private.publish_catalog", ReleasePlan.Activation(plan, approval));
        else Assert.Throws<InvalidDataException>(() => ReleasePlan.Activation(plan, approval));
        Assert.Equal(before, Digest(plan));
    }

    [Fact]
    public void FailedCandidateIsNotPublished()
    {
        Assert.Throws<InvalidDataException>(() => Candidate.CheckDestination("catalog/releases/new"));
        var parent = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(parent.FullName, "candidate");
            Assert.Throws<InvalidDataException>(() => Candidate.Write(path, new() { ["ok"] = "one", ["../escape"] = "two" }));
            Assert.Empty(parent.EnumerateFileSystemInfos());
            Candidate.Write(path, new() { ["ok"] = "original" });
            Assert.Throws<InvalidDataException>(() => Candidate.Write(path, new() { ["ok"] = "other" }));
            Assert.Equal("original", File.ReadAllText(Path.Combine(path, "ok")));
        }
        finally { parent.Delete(true); }
    }
}
