using System.Text.Json.Nodes;
using static Canonical;

internal static class Benchmarks
{
    public static JsonArray Assess(JsonObject runs)
    {
        var direct = runs.Obj("direct");
        int[] levels = [1,4,8,16];
        Require(runs.Count == 3 && !string.IsNullOrWhiteSpace(direct.Text("batch")) &&
            !string.IsNullOrWhiteSpace(direct.Text("namespace")),"expected three paired reports");
        foreach (var name in new[] { "direct","read","order" })
        {
            var run = runs.Obj(name);
            Require(run.Text("mode")==name && run.Text("batch")==direct.Text("batch") &&
                run.Text("namespace")==direct.Text("namespace"),"different benchmark runs");
            var report = run.Items("report").ToArray();
            Require(report.Length==levels.Length,"incomplete benchmark");
            for (var i=0; i<levels.Length; i++)
            {
                var row = report[i];
                var a = row["p50"]!.GetValue<double>();
                var b = row["p95"]!.GetValue<double>();
                var c = row["p99"]!.GetValue<double>();
                Require(row.Number("c")==levels[i] && row.Number("n")>=4*levels[i] &&
                    row.Number("n")==direct["report"]![i]!.Number("n") &&
                    a>0 && a<=b && b<=c && double.IsFinite(c),"invalid benchmark sample");
            }
        }
        var failures = new JsonArray();
        for (int i=0;i<levels.Length;i++)
        {
            double P95(string name) => runs[name]!["report"]![i]!["p95"]!.GetValue<double>();
            void Budget(string metric,double ms,int limit)
            {
                if (ms>limit) failures.Add(new JsonObject { ["c"]=levels[i], ["metric"]=metric, ["ms"]=ms });
            }
            Budget("read",P95("read"),500);
            Budget("gateway delta",P95("read")-P95("direct"),300);
            Budget("order",P95("order"),2000);
        }
        return failures;
    }

    public static JsonObject Window(IEnumerable<string> lines)
    {
        var data = lines.Where(l=>l.StartsWith("WINDOW ") || l.StartsWith("PASS ") || l.StartsWith("FAIL "))
            .Take(8).Select(l=>
            {
                Require(!l.StartsWith("FAIL "),"probe failed");
                return (Final:l.StartsWith("PASS "), Row:Parse(l[(l.IndexOf(' ')+1)..]));
            }).ToArray();
        Require(data.Length==7 && !data.Take(6).Any(entry => entry.Final) && data[^1].Final,
            "expected baseline, five interim windows and one final window");
        var first = data[0].Row;
        Require(first.Number("calls")==1 && first.Number("seconds") is >=0 and <=5 && first.Number("renewed")==0,"bad baseline");
        int calls=0, seconds=0, read=0, order=0, maxRead=0, maxOrder=0;
        for (int i=1; i<data.Length; i++)
        {
            var previous=data[i-1].Row;
            var row=data[i].Row;
            var elapsed=checked(row.Number("seconds")-previous.Number("seconds"));
            var n=checked(row.Number("calls")-previous.Number("calls"));
            var reads=row.Obj("read");
            var orders=row.Obj("order");
            var expected=(row.Number("calls")+1)/4-(previous.Number("calls")+1)/4;
            Require(elapsed is >=285 and <=310 && n>=elapsed*.95 && n<=elapsed+1 &&
                row.Number("renewed")>=previous.Number("renewed") && row.Number("cycle")==0 &&
                orders.Number("n")==expected && reads.Number("n")==n-expected &&
                reads.Number("p95") is >0 and <=500 && orders.Number("p95") is >0 and <=2000,"invalid probe window");
            calls+=n;
            seconds+=elapsed;
            read+=n-expected;
            order+=expected;
            maxRead=Math.Max(maxRead,reads.Number("p95"));
            maxOrder=Math.Max(maxOrder,orders.Number("p95"));
        }
        int renewed=data[^1].Row.Number("renewed");
        Require(seconds>=1800 && renewed>=2,"short interval or insufficient renewals");
        return new JsonObject { ["calls"]=calls, ["seconds"]=seconds, ["renewals"]=renewed,
            ["read"]=read, ["order"]=order, ["maxReadP95"]=maxRead, ["maxOrderP95"]=maxOrder };
    }
}
