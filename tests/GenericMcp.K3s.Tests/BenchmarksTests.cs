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
    public void RefusesMismatchedSamples(string problem)
    {
        var runs=Reports();
        var read=runs.Obj("read");
        var rows=read["report"]!.AsArray();
        switch (problem)
        {
            case "partial": rows.RemoveAt(1); break;
            case "count": rows[0]!["n"]=5; break;
            case "nonfinite": rows[0]!["p95"]=double.NaN; break;
            default: read[problem]="other"; break;
        }
        Assert.Throws<InvalidDataException>(() => Benchmarks.Assess(runs));
    }

    [Fact]
    public void SixContinuousWindowsExcludeWarmup()
    {
        var lines=Enumerable.Range(0,7).Select(i=>"WINDOW "+System.Text.Json.JsonSerializer.Serialize(new
        {
            calls=1+300*i,seconds=300*i,renewed=2*(i*5/7),cycle=0,
            read=new {n=225,p95=130+i},order=new {n=75,p95=150+i}
        })).ToArray();
        var summary=Benchmarks.Window(lines);
        Assert.Equal("""{"calls":1800,"maxOrderP95":156,"maxReadP95":136,"order":450,"read":1350,"renewals":8,"seconds":1800}""",Encode(summary));
        Assert.Throws<InvalidDataException>(()=>Benchmarks.Window(lines.Take(6)));
        foreach (var (oldText,bad) in new[]{("600","661"),("\"n\":75","\"n\":74"),("132","501"),("152","2001"),("601","602"),("WINDOW","FAIL")})
        {
            var copy=lines.ToArray();
            copy[2]=copy[2].Replace(oldText,bad);
            Assert.Throws<InvalidDataException>(()=>Benchmarks.Window(copy));
        }
    }
}
