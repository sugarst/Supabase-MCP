using System.Text.RegularExpressions;
using static Canonical;

// The disposable database has no ports, host mounts or network. Only local, pinned images are used.
internal static class DatabaseContainer
{
    internal static async Task Run(string image,LabCommand docker,CancellationToken stop,string root=".")
    {
        Observation.Image(image);
        Require(Regex.IsMatch(image,@"\A[a-z0-9][a-z0-9./:_-]*@sha256:[0-9a-f]{64}\z"),"invalid database image");
        var name="mcp-check-"+Guid.NewGuid().ToString("N");
        string Source(string path)=>File.ReadAllText(Path.Combine(root,path)).ReplaceLineEndings("\n");
        var files=Source("docs/migrations/platform/install.sql").Split('\n')
            .Where(line=>line.StartsWith(@"\ir ",StringComparison.Ordinal)).Select(line=>line[4..]).ToArray();
        Require(files.Length>0 && files.All(f=>Regex.IsMatch(f,@"\A[0-9]{3}_[a-z_]+\.sql\z")),"invalid installation");
        var sql=Source("tests/DatabaseChecks/provider.sql")+"\n"+
            string.Join("\n",files.Select(f=>Source("docs/migrations/platform/"+f)))+"\n"+
            string.Join("\n",new[]{"empty","governance","identity-guard","personal-tokens","portal","audit"}
                .Select(f=>Source("tests/DatabaseChecks/"+f+".sql")));
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        var token=timeout.Token;
        var id=await docker(["create","--pull=never","--name",name,"--network=none","--memory=768m",
            "--tmpfs","/data:rw,noexec,nosuid,size=384m","-e","PGDATA=/data/db",
            "-e","POSTGRES_HOST_AUTH_METHOD=trust",image,"postgres","-c","listen_addresses="],null,token);
        Require(Regex.IsMatch(id,@"\A[0-9a-f]{64}\z"),"missing container ID");
        try
        {
            await docker(["start",id],null,token);
            while (true)
            {
                try
                {
                    // The image starts a temporary server during init. Wait until postgres is PID 1.
                    await docker(["exec",id,"sh","-ec","test $(cat /proc/1/comm) = postgres && pg_isready -U postgres"],null,token);
                    break;
                }
                catch (InvalidOperationException) { await Task.Delay(500,token); }
            }
            await docker(["exec","-i",id,"psql","-X","-v","ON_ERROR_STOP=1","-U","postgres","-d","postgres"],sql,token);
        }
        finally
        {
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(40));
            await docker(["rm","-f","-v",id],null,cleanup.Token);
        }
    }
}
