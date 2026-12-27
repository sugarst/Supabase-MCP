using System.Text.Json.Nodes;
using static Canonical;

public sealed class BenchmarksTests
{
    private static JsonObject Reports()
    {
        var runs = new JsonObject();
        foreach (var (mode,ms) in new[]{("direct",200),("read",500),("order",2000)})
        {
            var rows = new JsonArray();
            foreach (int c in new[]{1,4,8,16})
                rows.Add(new JsonObject{["c"]=c,["n"]=4*c,["p50"]=10,["p95"]=ms,["p99"]=ms});
            runs.Add(mode,new JsonObject {["batch"]="sample",["namespace"]="lab",["mode"]=mode,["report"]=rows});
        }
        return Parse(Encode(runs));
    }

    [Fact]
    public void IsolationRequiresTwoCompleteWavesAndIndependentControlReads()
    {
        JsonObject Sample()
        {
            var burst = new JsonArray();
            for (int i = 0; i < 16; i++)
                burst.Add(new JsonObject { ["ms"] = i == 8 ? 4000d : 10d,
                    ["outcome"] = i == 0 ? "aborted" : i == 8 ? "error-503" : "error-200" });
            var metrics = new JsonObject { ["burst"] = burst, ["readP95"] = 500d, ["controlP95"] = 2000d };
            foreach (var (key, limit) in new[] { ("samples", 500d), ("checks", 2000d) })
            {
                var samples = new JsonArray();
                for (int i = 0; i < 20; i++) samples.Add(i == 0 ? limit + 1 : limit);
                metrics[key] = samples;
            }
            return metrics;
        }
        Observation.FaultMetrics(Sample());
        void Reject(Action<JsonObject> mutate)
        {
            var metrics = Sample();
            mutate(metrics);
            Assert.Throws<InvalidDataException>(() => Observation.FaultMetrics(metrics));
        }
        Reject(m => m["burst"]!.AsArray().RemoveAt(15));
        Reject(m => m["burst"]![0]!["outcome"] = "error-200");
        Reject(m => m["burst"]![8]!["outcome"] = "aborted");
        Reject(m => m["burst"]![1]!["outcome"] = "error-401");
        Reject(m => m["burst"]![1]!["outcome"] = "success");
        Reject(m => m["burst"]![8]!["ms"] = 3999d);
        Reject(m => m["burst"]![5]!["ms"] = -1d);
        foreach (var (key, p95, limit) in new[] { ("samples", "readP95", 500d), ("checks", "controlP95", 2000d) })
        {
            Reject(m => m[key]!.AsArray().RemoveAt(0));
            Reject(m => m[key]![0] = double.PositiveInfinity);
            Reject(m => m[p95] = 1d);
            Reject(m => { m[key]![1] = limit + 1; m[p95] = limit + 1; });
        }
    }

    [Fact]
    public void EnforcesEveryBudget()
    {
        var runs = Reports();
        Assert.Empty(Benchmarks.Assess(runs));
        void Set(string mode, int index, double value)
        {
            var row=runs[mode]!["report"]![index]!;
            row["p95"]=value;
            row["p99"]=value;
        }
        Set("direct",0,199);
        Set("read",2,600);
        Set("order",3,2001);
        Assert.Equal(["gateway delta","read","gateway delta","order"],Benchmarks.Assess(runs).Select(r=>r!.Text("metric")));
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("batch")]
    [InlineData("namespace")]
    [InlineData("count")]
    [InlineData("partial")]
    [InlineData("nonfinite")]
    [InlineData("inverted")]
    [InlineData("short")]
    [InlineData("empty-batch")]
    [InlineData("empty-namespace")]
    public void RefusesMismatchedSamples(string problem)
    {
        var runs=Reports();
        var read=runs.Obj("read");
        var rows=read["report"]!.AsArray();
        switch (problem)
        {
            case "partial": rows.RemoveAt(1); break;
            case "inverted": rows[0]!["p50"]=501d; break;
            case "short":
                foreach (var run in runs) run.Value!["report"]![1]!["n"]=15;
                break;
            case "empty-batch":
            case "empty-namespace":
                foreach (var run in runs) run.Value![problem[6..]]=" ";
                break;
            case "count": rows[0]!["n"]=5; break;
            case "nonfinite": rows[0]!["p95"]=double.NaN; break;
            default: read[problem]="other"; break;
        }
        Assert.Throws<InvalidDataException>(() => Benchmarks.Assess(runs));
    }

    [Fact]
    public void SixContinuousWindowsExcludeWarmup()
    {
        var lines=Enumerable.Range(0,7).Select(i=>(i==6?"PASS ":"WINDOW ")+System.Text.Json.JsonSerializer.Serialize(new
        {
            calls=1+300*i,seconds=300*i,renewed=2*(i*5/7),cycle=0,
            read=new {n=225,p95=130+i},order=new {n=75,p95=150+i}
        })).ToArray();
        var summary=Benchmarks.Window(lines);
        Assert.Equal("""{"calls":1800,"maxOrderP95":156,"maxReadP95":136,"order":450,"read":1350,"renewals":8,"seconds":1800}""",Encode(summary));
        Assert.Throws<InvalidDataException>(()=>Benchmarks.Window(lines.Take(6)));
        Assert.Throws<InvalidDataException>(()=>Benchmarks.Window(lines.Append("FAIL {}")));
        Assert.Throws<InvalidDataException>(()=>Benchmarks.Window(lines.Append(lines[^1])));
        Assert.Throws<InvalidDataException>(()=>Benchmarks.Window(lines.Select(s=>s.Replace("PASS ","WINDOW "))));
        Assert.Throws<InvalidDataException>(()=>Benchmarks.Window(lines.Select(s=>s.Replace("WINDOW ","PASS "))));
        foreach (var (oldText,bad) in new[]{("600","661"),("\"n\":75","\"n\":74"),("132","501"),("152","2001"),("601","602"),("WINDOW","FAIL")})
        {
            var copy=lines.ToArray();
            copy[2]=copy[2].Replace(oldText,bad);
            Assert.Throws<InvalidDataException>(()=>Benchmarks.Window(copy));
        }
    }
}
