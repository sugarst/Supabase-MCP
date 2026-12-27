using System.Text.Json.Nodes;
using static Canonical;

// Disposable lab data only. The caller passes the two generated values in memory.
internal static class Realm
{
    internal static JsonObject Create(string password, string exchange)
    {
        Require(!string.IsNullOrWhiteSpace(password) && !string.IsNullOrWhiteSpace(exchange) && password != exchange,
            "distinct lab credentials required");
        var realm = Parse("""
            {
              "realm":"mcp", "enabled":true, "sslRequired":"none", "accessTokenLifespan":600,
              "clientScopes":[], "clients":[], "users":[]
            }
            """);
        foreach (var name in new[] { "generic.read", "order.check", "generic.write" })
            realm["clientScopes"]!.AsArray().Add(new JsonObject
            {
                ["name"]=name, ["protocol"]="openid-connect",
                ["attributes"]=new JsonObject { ["include.in.token.scope"]="true" }
            });

        void Client(string id, JsonObject options)
        {
            options["clientId"]=id;
            options["protocol"]="openid-connect";
            options["defaultClientScopes"] ??= new JsonArray();
            options["optionalClientScopes"] ??= new JsonArray();
            options["fullScopeAllowed"]=false;
            realm["clients"]!.AsArray().Add(options);
        }

        static JsonNode Mapper(string name, string type, JsonObject? config=null)
        {
            config ??= new JsonObject();
            config["access.token.claim"]="true";
            config["introspection.token.claim"]="true";
            return new JsonObject
            {
                ["name"]=name, ["protocol"]="openid-connect", ["protocolMapper"]="oidc-"+type+"-mapper", ["config"]=config
            };
        }
        static JsonNode Audience(string name, bool custom=false) =>
            Mapper(name,"audience",new() { [custom?"included.custom.audience":"included.client.audience"]=name });
        static JsonNode Attribute(string name) =>
            Mapper(name,"usermodel-attribute",new() { ["user.attribute"]=name, ["claim.name"]=name, ["jsonType.label"]="String" });

        Client("desktop",new()
        {
            ["publicClient"]=true, ["directAccessGrantsEnabled"]=false, ["standardFlowEnabled"]=true,
            ["redirectUris"]=new JsonArray("https://desktop.test/callback"),
            ["attributes"]=new JsonObject { ["pkce.code.challenge.method"]="S256" },
            ["defaultClientScopes"]=new JsonArray("generic.read"),
            ["optionalClientScopes"]=new JsonArray("order.check","generic.write"),
            ["protocolMappers"]=new JsonArray(Mapper("sub","sub"),Audience("https://gateway.test/mcp",true),
                Audience("exchange"),Attribute("writer"),Attribute("pilot"))
        });
        Client("exchange",new()
        {
            ["secret"]=exchange,
            ["attributes"]=new JsonObject { ["standard.token.exchange.enabled"]="true", ["access.token.lifespan"]="55" },
            ["optionalClientScopes"]=new JsonArray("order.check"),
            ["protocolMappers"]=new JsonArray(Mapper("sub","sub"),Audience("order-mcp"))
        });
        Client("order-mcp",new() { ["bearerOnly"]=true });
        Client("wrong",new() { ["publicClient"]=true, ["directAccessGrantsEnabled"]=true });

        foreach (var name in new[] { "employee-a","employee-b" })
            realm["users"]!.AsArray().Add(new JsonObject
            {
                ["username"]=name, ["enabled"]=true, ["email"]=name+"@example.org", ["emailVerified"]=true,
                ["firstName"]=name, ["lastName"]="Test",
                ["attributes"]=new JsonObject { ["pilot"]=new JsonArray("enabled"),
                    ["writer"]=new JsonArray(name=="employee-a" ? "enabled" : "disabled") },
                ["credentials"]=new JsonArray(new JsonObject { ["type"]="password", ["value"]=password, ["temporary"]=false })
            });
        return realm;
    }
}
