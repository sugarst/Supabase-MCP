using System.Text.Json.Nodes;
using static Canonical;
using static Candidate;

// In a dry run all secret references are inert markers. No runtime credentials are read or exported.
internal static class LabRealm
{
    internal static JsonObject Create(string profile)
    {
        var realm=Realm.Create("__LAB_USER__","__LAB_EXCHANGE__");
        realm["revokeRefreshToken"]=true;
        realm["refreshTokenMaxReuse"]=0;
        realm["offlineSessionMaxLifespanEnabled"]=true;
        realm["offlineSessionMaxLifespan"]=1800;
        realm["offlineSessionIdleTimeout"]=900;
        realm["clientScopes"]!.AsArray().Add(Parse("""
            {"name":"offline_access","protocol":"openid-connect","attributes":{"include.in.token.scope":"true"}}
            """));
        realm["scopeMappings"]=new JsonArray(ObjOf(new {clientScope="offline_access",roles=new[]{"offline_access"}}));
        var clients=realm["clients"]!.AsArray();
        var users=realm["users"]!.AsArray();
        var desktop=clients[0]!.AsObject();
        clients[1]!["attributes"]!["access.token.lifespan"]="30";
        foreach (var user in users) user!["realmRoles"]=new JsonArray("offline_access");
        var portal=profile is "m3" or "m4";
        JsonObject Confidential(string id,string uri,string marker)
        {
            var client=desktop.DeepClone().AsObject();
            client["clientId"]=id;
            client["publicClient"]=false;
            client["secret"]=marker;
            client["clientAuthenticatorType"]="client-secret";
            client["redirectUris"]=new JsonArray(uri);
            client["optionalClientScopes"]=new JsonArray("order.check");
            clients.Add(client);
            return client;
        }
        var agent=Confidential("mcp-pat-agent",portal?"https://delegation:8081/console/agent/callback":"https://console.test/agent/callback","__LAB_AGENT__");
        agent["optionalClientScopes"]!.AsArray().Add("offline_access");
        agent.Obj("attributes")["access.token.lifespan"]="75";
        var role=Parse("""
            {"name":"realm-management roles","protocol":"openid-connect","protocolMapper":"oidc-usermodel-client-role-mapper",
             "config":{"usermodel.clientRoleMapping.clientId":"realm-management","claim.name":"resource_access.realm-management.roles",
             "multivalued":"true","jsonType.label":"String","access.token.claim":"true"}}
            """);
        void Service(string clientId,string permission,string secret,bool fullScopeAllowed)
        {
            clients.Add(ObjOf(new {clientId,secret,protocol="openid-connect",serviceAccountsEnabled=true,standardFlowEnabled=false,
                directAccessGrantsEnabled=false,publicClient=false,fullScopeAllowed,defaultClientScopes=new JsonArray(),
                optionalClientScopes=new JsonArray(),protocolMappers=new[]{role}}));
            users.Add(ObjOf(new {username="service-account-"+clientId,enabled=true,serviceAccountClientId=clientId,
                clientRoles=new JsonObject {["realm-management"]=new JsonArray(permission)}}));
        }
        Service("m0-controller","manage-users","__LAB_CONTROLLER__",true);
        if (profile=="m0") return realm;
        realm["adminEventsEnabled"]=true;
        realm["adminEventsDetailsEnabled"]=false;
        foreach (var app in new[]{desktop,agent})
            app["protocolMappers"]!.AsArray().Add(Parse("""
                {"name":"auth time","protocol":"openid-connect","protocolMapper":"oidc-usersessionmodel-note-mapper",
                 "config":{"access.token.claim":"true","user.session.note":"AUTH_TIME","claim.name":"mcp_auth_time",
                 "jsonType.label":"long","id.token.claim":"true","introspection.token.claim":"true"}}
                """));
        Service("mcp-events","view-events","__LAB_EVENTS__",false);
        realm["clientScopeMappings"]=Parse("""{"realm-management":[{"client":"mcp-events","roles":["view-events"]}]}""");
        if (!portal) return realm;
        var console=Confidential("mcp-console","https://delegation:8081/console/login/callback","__LAB_PORTAL__");
        console["protocolMappers"]![0]!["config"]!["id.token.claim"]="true";
        if (profile=="m4")
        {
            foreach (var mapper in realm.Items("clients").Where(c=>c.ContainsKey("protocolMappers")).SelectMany(c=>c.Items("protocolMappers")))
                if (mapper.Obj("config")["included.custom.audience"]?.ToString()=="https://gateway.test/mcp")
                    mapper.Obj("config")["included.custom.audience"]="https://delegation:8081/mcp";
            var native=desktop.DeepClone().AsObject();
            native["clientId"]="mcp-native";
            native["redirectUris"]=new JsonArray("http://127.0.0.1:18763/callback");
            native["defaultClientScopes"]=new JsonArray();
            native["optionalClientScopes"]=new JsonArray("generic.read","order.check");
            native.Obj("attributes")["access.token.lifespan"]="40";
            clients.Add(native);
        }
        return realm;
    }
}
