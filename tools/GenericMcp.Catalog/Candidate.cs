using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;

// Approval covers the exact emitted UTF-8 bytes.
internal static class Candidate
{
    internal static string Source(string path) => File.ReadAllText(path,new UTF8Encoding(false,true)).ReplaceLineEndings("\n");
    internal static JsonObject ObjOf(object value) => JsonSerializer.SerializeToNode(value)!.AsObject();
    internal static string Sha(string content) => Catalog.Hash(Encoding.UTF8.GetBytes(content));
    internal static string[] Strings(JsonNode values) => values.AsArray().Select(n=>n!.GetValue<string>()).ToArray();

    // The release format preserves insertion order, unlike canonical plan IDs.
    internal static string Pretty(object value)
    {
        string Visit(JsonNode? n,int depth)
        {
            var pad=new string(' ',depth*2);
            string Block(char first,char last,IEnumerable<string> contents) =>
                first+"\n"+pad+"  "+string.Join(",\n"+pad+"  ",contents)+"\n"+pad+last;
            return n switch
            {
                JsonObject { Count:>0 } map => Block('{','}',map.Select(p=>Encode(p.Key)+": "+Visit(p.Value,depth+1))),
                JsonArray { Count:>0 } list => Block('[',']',list.Select(x=>Visit(x,depth+1))),
                _ => Encode(n)
            };
        }
        return Visit(value as JsonNode ?? JsonSerializer.SerializeToNode(value),0)+"\n";
    }

    internal static void CheckDestination(string path)
    {
        var catalog=Path.GetFullPath("catalog");
        for (var info=new DirectoryInfo(path);info!=null;info=info.Parent)
        {
            Require(!string.Equals(Path.TrimEndingDirectorySeparator(info.FullName),catalog,StringComparison.OrdinalIgnoreCase)
                && info.LinkTarget==null && (!info.Exists || !info.Attributes.HasFlag(FileAttributes.ReparsePoint)),
                "protected candidate destination");
        }
    }

    internal static void WriteRevisions(string destination,IEnumerable<Business.Revision> revisions)
    {
        Publish(destination,stage=>
        {
            var last=0;
            foreach (var revision in revisions)
            {
                Require(revision.Number>last,"revision must increase");
                Write(Path.Combine(stage,"r"+revision.Number),revision.Files);
                last=revision.Number;
            }
            Require(last>0,"empty release sequence");
        });
    }

    internal static void Write(string destination,Dictionary<string,string> files)
    {
        Publish(destination,temp=>
        {
            foreach (var (name,content) in files)
            {
                Require(Regex.IsMatch(name,@"\A[A-Za-z0-9][A-Za-z0-9._-]*\z"),"invalid filename");
                using var file=new FileStream(Path.Combine(temp,name),FileMode.CreateNew);
                file.Write(Encoding.UTF8.GetBytes(content));
            }
        });
    }

    private static void Publish(string destination,Action<string> populate)
    {
        CheckDestination(destination);
        Require(!Path.Exists(destination),"candidate already exists");
        var parent=Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        var staging=parent.CreateSubdirectory(".candidate-"+Guid.NewGuid().ToString("N"));
        var temp=staging.FullName;
        try
        {
            populate(temp);
            Directory.Move(temp,destination);
        }
        finally
        {
            if (Directory.Exists(temp)) Directory.Delete(temp,true);
        }
    }

    // Deterministic block style for the restricted Kubernetes templates. Round-trip every
    // document so unsupported YAML scalars and type changes fail before a bundle is written.
    internal static string Yaml(JsonObject document,bool unit=false)
    {
        string Format(JsonNode? node,int indent)
        {
            string pad=new(' ',indent);
            string Entry(string key,JsonNode? value)
            {
                var s=Format(value,indent+2);
                return key+":"+(value is JsonObject {Count:>0} or JsonArray {Count:>0} ? "\n"+pad+"  " : " ")+s;
            }
            switch (node)
            {
                case JsonObject {Count:>0} obj:
                    return string.Join("\n"+pad,obj.Select(p=>Entry(p.Key,p.Value)));
                case JsonArray {Count:>0} list:
                    return string.Join("\n"+pad,list.Select(item=>"- "+Format(item,indent+2)));
                case JsonValue token when token.GetValueKind()==JsonValueKind.String:
                    var text=token.GetValue<string>();
                    if (text.Contains('\n'))
                        return (text.EndsWith('\n')?"|":"|-")+"\n"+pad+text.TrimEnd('\n').Replace("\n","\n"+pad);
                    if (text=="__PUBLIC_JWKS__") return "'__PUBLIC_JWKS__'";
                    if (text.Length==0 || Regex.IsMatch(text,@"^(?:true|false|null|~|-?\d+(\.\d+)?)$",RegexOptions.IgnoreCase)
                        || text.Contains(": ") || text.Contains(" #") || "#!&*{}[]|>@%'".Contains(text[0])) return Encode(text);
                    return text;
                default: return Encode(node);
            }
        }
        var yaml=Format(document,0)+"\n";
        Require(JsonNode.DeepEquals(Catalog.Documents(yaml).Single(),document),"YAML value drift");
        // service.yaml shares the locked securityContext for the app and its edge sidecar.
        if (unit)
        {
            const string block="          securityContext:\n            allowPrivilegeEscalation: false\n            capabilities:\n              drop:\n                - ALL\n";
            var parts=yaml.Split(block);
            Require(parts.Length==3,"missing isolated container policy");
            yaml=parts[0]+block.Replace("securityContext:","securityContext: &a1")+parts[1]+"          securityContext: *a1\n"+parts[2];
            Require(JsonNode.DeepEquals(Catalog.Documents(yaml).Single(),document),"alias drift");
        }
        return yaml;
    }
}
