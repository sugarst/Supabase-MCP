// Drive only the lab's registered OAuth client and synthetic Keycloak login form.
// Never follow the callback URL or emit tokens to the test log.
import {createHash,randomBytes} from 'node:crypto';
import assert from 'node:assert/strict';
const {USER,PASSWORD,SCOPE}=process.env;
const origin='https://api';
const oidc=origin+'/realms/mcp/protocol/openid-connect';
const redirect='https://desktop.test/callback';
const verifier=randomBytes(48).toString('base64url');
const state=randomBytes(24).toString('hex');
const params=new URLSearchParams({client_id:'desktop',response_type:'code',redirect_uri:redirect,state,
    code_challenge:createHash('sha256').update(verifier).digest('base64url'),code_challenge_method:'S256',
    scope:SCOPE?'openid order.check':'openid'});
const page=await fetch(oidc+'/auth?'+params,{redirect:'manual'});
assert.equal(page.status,200,'authorization request');
const form=(await page.text()).match(/<form[^>]*action="([^"]+)"/i);
assert(form,'login form missing');
const target=new URL(form[1].replaceAll('&amp;','&'));
assert(target.origin===origin && target.pathname.startsWith('/realms/mcp/login-actions/'));
const cookie=page.headers.getSetCookie().map(v=>v.split(';')[0]).join('; ');
const login=await fetch(target,{method:'POST',redirect:'manual',headers:{cookie},
    body:new URLSearchParams({username:USER,password:PASSWORD})});
assert.equal(login.status,302,'authorization callback');
const callback=new URL(login.headers.get('location'));
assert(callback.origin+callback.pathname===redirect && callback.searchParams.get('state')===state);
const fields={client_id:'desktop',grant_type:'authorization_code',code:callback.searchParams.get('code'),
    code_verifier:verifier,redirect_uri:redirect};
const issue=()=>fetch(oidc+'/token',{method:'POST',body:new URLSearchParams(fields),redirect:'error'});
const response=await issue();
assert.equal(response.status,200,'code redemption');
process.stdout.write((await response.json()).access_token);
