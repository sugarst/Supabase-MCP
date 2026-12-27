#:property PublishAot=false
#:property RestorePackagesWithLockFile=false

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: dotnet run --file tests/phase1/Replay.cs");
    return 2;
}

const string directory = "artifacts/phase1";
var temporary = Path.Combine(directory, $".replay-{Guid.NewGuid():N}.tmp");
try
{
    var tracks = new[] { "Supabase", "Keycloak" }.Select(name => new
    {
        name,
        events = ReadRecording(Path.Combine(directory, name + ".cast"), name)
    }).ToArray();

    // Keep the default HTML-safe JSON encoder. The player only inserts text nodes.
    var data = JsonSerializer.Serialize(tracks);
    File.WriteAllText(temporary, Page(data), new UTF8Encoding(false));
    File.Move(temporary, Path.Combine(directory, "replay.html"), overwrite: true);
    return 0;
}
catch (Exception)
{
    Console.Error.WriteLine("Cannot render replay. Check both redacted asciicast v2 recordings and the output directory.");
    return 1;
}
finally
{
    try { File.Delete(temporary); }
    catch (IOException) { Console.Error.WriteLine("Could not remove temporary replay."); }
    catch (UnauthorizedAccessException) { Console.Error.WriteLine("Could not remove temporary replay."); }
}

static List<JsonElement> ReadRecording(string path, string name)
{
    var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
    using var reader = new StreamReader(path, new UTF8Encoding(false, true));
    var header = JsonElement.Parse(reader.ReadLine() ?? throw new InvalidDataException(), options);
    if (header.GetProperty("version").GetInt32() != 2 ||
        header.TryGetProperty("title", out var title) && title.GetString() != name + " | MCP Inspector CLI")
        throw new InvalidDataException();

    var events = new List<JsonElement>();
    var transcript = new StringBuilder();
    double previous = 0;
    while (reader.ReadLine() is { } line)
    {
        var row = JsonElement.Parse(line, options);
        if (row.GetArrayLength() != 3 || row[1].GetString() != "o" || row[2].GetString() is not { } output)
            throw new InvalidDataException();
        var time = row[0].GetDouble();
        if (!double.IsFinite(time) || time < previous || time * 1000 > int.MaxValue)
            throw new InvalidDataException();
        transcript.Append(output);
        events.Add(row);
        previous = time;
    }
    // Asciicast may split one displayed identifier or credential across several output events.
    if (events.Count == 0 || Regex.IsMatch(transcript.ToString(),
            @"(?i)[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}|\b(?:eyJ[\w-]+|bearer\s+|(?:access_token|refresh_token|id_token|password|authorization)\b)",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
        throw new InvalidDataException();
    return events;
}

static string Page(string data) => $$"""
<!doctype html>
<html lang="zh-CN">
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>GenericMcp · 第一阶段验收回放</title>
<style>
body{max-width:1120px;margin:5vh auto;padding:0 4vw;background:#f4f6f6;color:#122a38;font:16px/1.6 system-ui,sans-serif}
small{color:#136c66;font-weight:650;letter-spacing:.08em}
h1{font-size:clamp(26px,4vw,40px);margin:.25em 0}h2{font-size:19px;margin:0}
section{background:white;border:1px solid #dbe5e6;border-radius:14px;overflow:hidden;margin:1.4em 0}
header{display:flex;justify-content:space-between;align-items:center;padding:14px 20px}
pre{background:#102631;color:#ecf1f3;margin:0;padding:20px;white-space:pre-wrap;overflow-wrap:anywhere;font:14px/1.6 Consolas,monospace;min-height:15em}
b{color:#70e0c0} button{border:none;border-radius:8px;background:#00645e;color:white;padding:8px 16px;cursor:pointer}
</style>
<small>GENERICMCP &nbsp; / &nbsp; MCP INSPECTOR CLI</small>
<h1>第一阶段验收回放</h1>
<p>两名测试用户分别通过 Supabase 和 Keycloak 登录。下方展示实际工具输出，用户与订单 ID 已脱敏。回放使用本地记录，不会连接服务。</p>
<script>
for(const [index,{name,events}] of {{data}}.entries()){
    const panel=document.createElement('section');
    const header=document.createElement('header'), title=document.createElement('h2');
    title.textContent=name+' · '+(index?'RS256':'ES256');
    const replay=document.createElement('button'), terminal=document.createElement('pre');
    replay.textContent='重新播放';
    header.append(title,replay);
    panel.append(header,terminal);
    document.body.append(panel);
    function draw(event){
        const line=document.createElement(event[2].startsWith('MCP Inspector')?'b':'span');
        line.textContent=event[2]; terminal.append(line);
    }
    events.forEach(draw);
    replay.onclick=()=>{
        terminal.replaceChildren();
        replay.disabled=true;
        events.forEach((event,i)=>setTimeout(()=>{
            draw(event);if(i===events.length-1)replay.disabled=false;
        },event[0]*1000));
    };
}
</script>
</html>
""";
