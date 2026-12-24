const mapper=(name,protocolMapper,config)=>({name,protocol:'openid-connect',protocolMapper,
    config:{'access.token.claim':'true','introspection.token.claim':'true',...config}});
const subject=mapper('sub','oidc-sub-mapper',{});
const audience=(name,custom=false)=>mapper(name,'oidc-audience-mapper',
    {[custom?'included.custom.audience':'included.client.audience']:name});
const scope=name=>({name,protocol:'openid-connect',attributes:{'include.in.token.scope':'true'}});
const base={protocol:'openid-connect',defaultClientScopes:[],optionalClientScopes:[],fullScopeAllowed:false};
export function configuration(password,exchange){
    return {realm:'mcp',enabled:true,sslRequired:'none',accessTokenLifespan:600,
        clientScopes:['generic.read','order.check','generic.write'].map(scope),
        clients:[
            {...base,clientId:'desktop',publicClient:true,directAccessGrantsEnabled:false,
                standardFlowEnabled:true,redirectUris:['https://desktop.test/callback'],
                attributes:{'pkce.code.challenge.method':'S256'},
                defaultClientScopes:['generic.read'],optionalClientScopes:['order.check','generic.write'],
                protocolMappers:[subject,audience('https://gateway.test/mcp',true),audience('exchange'),
                    mapper('writer','oidc-usermodel-attribute-mapper',{'user.attribute':'writer','claim.name':'writer','jsonType.label':'String'}),
                    mapper('pilot','oidc-usermodel-attribute-mapper',{'user.attribute':'pilot','claim.name':'pilot','jsonType.label':'String'})]},
            {...base,clientId:'exchange',secret:exchange,attributes:{'standard.token.exchange.enabled':'true',
                'access.token.lifespan':'55'},optionalClientScopes:['order.check'],
                protocolMappers:[subject,audience('order-mcp')]},
            {...base,clientId:'order-mcp',bearerOnly:true},
            {...base,clientId:'wrong',publicClient:true,directAccessGrantsEnabled:true}],
        users:['employee-a','employee-b'].map(username=>({username,enabled:true,attributes:{pilot:['enabled'],writer:[username==='employee-a'?'enabled':'disabled']},
            email:username+'@example.org',firstName:username,lastName:'Test',emailVerified:true,
            credentials:[{type:'password',value:password,temporary:false}]}))};
}
