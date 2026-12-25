import test from 'node:test';
import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {discover} from '../../tools/workbuddy/oauth.mjs';
import {nativeLogin} from '../../tools/workbuddy/native.mjs';

const origin = 'https://mcp.example.org:30443', issuer = 'https://id.example.org/realms/pilot';
const resource = origin + '/mcp', metadata = origin + '/.well-known/oauth-protected-resource/mcp';
const oidc = issuer + '/protocol/openid-connect';
const protectedResource = {resource, authorization_servers:[issuer], scopes_supported:['generic.read','order.check','other.read']};
const server = {issuer, authorization_endpoint:oidc+'/auth', token_endpoint:oidc+'/token',
  response_types_supported:['code'], code_challenge_methods_supported:['S256']};

function fake(overrides = {}) {
  const calls = [], grants = [];
  async function request(url, options) {
    calls.push(url);
    assert.equal(options.redirect, 'error');
    if (url === resource) return new Response(null,{status:401,headers:{
      'www-authenticate':overrides.challenge ?? ('Bearer resource_metadata="' + metadata + '", scope="generic.read"')
    }});
    if (url === metadata) return Response.json({...protectedResource,...overrides.doc});
    if (url.startsWith('https://id.example.org/.well-known/') && !overrides.rfc8414)
      return new Response(null,{status:404});
    if (url === issuer + '/.well-known/openid-configuration' ||
        url === 'https://id.example.org/.well-known/oauth-authorization-server/realms/pilot')
      return Response.json({...server,...overrides.server});
    const fields = Object.fromEntries(options.body);
    assert.equal(fields.client_id,'native');
    grants.push(fields);
    if (url === oidc+'/logout') return new Response(null,{status:204});
    assert.equal(url,oidc+'/token');
    assert.equal(fields.resource,resource);
    if (overrides.loseRefresh && fields.grant_type === 'refresh_token') throw Error('ambiguous');
    return Response.json({access_token:'token'+grants.length,refresh_token:'refresh'+grants.length,expires_in:30,token_type:'Bearer'});
  }
  return {request,calls,grants};
}

test('discover the path-specific protected resource with RFC8414 or OIDC fallback', async () => {
  for (const options of [{challenge:''},{rfc8414:true}]) {
    const stub = fake(options);
    const result = await discover(resource,issuer,['openid'],stub.request);
    assert.equal(result.scope,'generic.read openid');
    assert.equal(stub.calls.length,options.rfc8414 ? 3 : 5);
    assert.equal(stub.calls.at(1),metadata);
  }
});

for (const [name,options] of Object.entries({
  foreignChallenge:{challenge:'Bearer resource_metadata="https://foreign.invalid/meta"'},
  duplicateChallenge:{challenge:'Bearer resource_metadata="'+metadata+'", resource_metadata="'+metadata+'"'},
  wrongResource:{doc:{resource:resource+'/other'}},
  unexpectedIssuer:{doc:{authorization_servers:['https://foreign.invalid']}},
  unsupportedScope:{doc:{scopes_supported:['order.check']}},
  issuerMismatch:{server:{issuer:issuer+'/other'}},
  downgraded:{server:{code_challenge_methods_supported:['plain']}},
  wrongTokenEndpoint:{server:{token_endpoint:oidc+'/other'}},
  wrongAuthorizationEndpoint:{server:{authorization_endpoint:'http://id.example.org'}},
  implicitOnly:{server:{response_types_supported:['token']}}
})) test('reject '+name+' before sending credentials', async () => {
  const stub = fake(options);
  await assert.rejects(discover(resource,issuer,['openid'],stub.request), /rejected/);
  assert.equal(stub.grants.length,0);
  assert.ok(stub.calls.every(url => !url.includes('foreign.invalid')));
});

async function login(options) {
  const stub = fake(options);
  const client = await nativeLogin({resource,issuer,clientId:'native',scopes:['openid','order.check'],request:stub.request});
  const query = new URL(client.url).searchParams;
  const callback = new URL(query.get('redirect_uri'));
  callback.search = new URLSearchParams({state:query.get('state'),iss:issuer,code:'test-code'});
  return {...stub,client,query,callback};
}

test('S256, resource, one-time callback, serialized renewal and logout', async () => {
  const {client, query, callback, grants} = await login();
  assert.equal(query.get('resource'),resource);
  assert.equal(query.get('code_challenge_method'),'S256');
  assert.equal(query.get('scope'),'generic.read openid order.check');
  await client.complete(callback);
  assert.equal(createHash('sha256').update(grants[0].code_verifier).digest('base64url'),query.get('code_challenge'));
  await assert.rejects(client.complete(callback));
  const renewed = await Promise.all([client.renew(),client.renew()]);
  assert.equal(renewed[0].token,renewed[1].token);
  await client.logout();
  assert.equal(grants[1].refresh_token,'refresh1');
  assert.equal(grants[2].refresh_token,'refresh2');
  await assert.rejects(client.renew());
  assert.equal(grants.length,3);
});

test('wrong state, issuer, address or ambiguous code never exchange', async () => {
  for (const field of ['state','iss','address','duplicate']) {
    const {client,callback,grants} = await login();
    if (field === 'address') callback.port = '18888';
    else if (field === 'duplicate') callback.searchParams.append('code','other');
    else callback.searchParams.set(field,'wrong');
    await assert.rejects(client.complete(callback));
    assert.equal(grants.length,0);
  }
});

test('local cancellation and access_denied both retire the verifier', async () => {
  for (const local of [true,false]) {
    const {client,callback,grants} = await login();
    if (local) client.cancel();
    else callback.searchParams.set('error','access_denied');
    await assert.rejects(client.complete(callback));
    callback.searchParams.delete('error');
    await assert.rejects(client.complete(callback));
    assert.equal(grants.length,0);
  }
});

test('never reuse a refresh token after losing the response', async () => {
  const {client,callback,grants} = await login({loseRefresh:true});
  await client.complete(callback);
  await assert.rejects(client.renew(),/ambiguous/);
  await assert.rejects(client.renew(),/sign-in required/);
  assert.equal(grants.length,2);
});
