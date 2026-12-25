// In-memory reference for a pre-registered native client. Caller owns the loopback listener and MCP connection.
import { createHash, randomBytes } from 'node:crypto';
import { discover } from './oauth.mjs';

export async function nativeLogin({resource, issuer, clientId, scopes, request = fetch}) {
  const redirect = 'http://127.0.0.1:18763/callback';
  const server = await discover(resource, issuer, scopes, request);
  const state = randomBytes(32).toString('base64url');
  let verifier = randomBytes(48).toString('base64url');
  const query = new URLSearchParams({client_id:clientId, redirect_uri:redirect, response_type:'code',
    scope:server.scope, state, resource, code_challenge_method:'S256',
    code_challenge:createHash('sha256').update(verifier).digest('base64url')});
  const url = server.authorization_endpoint + '?' + query;
  async function post(endpoint, fields) {
    return request(endpoint, {method:'POST', redirect:'error', signal:AbortSignal.timeout(15000),
      body:new URLSearchParams({client_id:clientId, ...fields})});
  }
  let refresh, pending;
  async function tokens(fields) {
    const response = await post(server.token_endpoint, {resource, ...fields});
    if (!response.ok) throw Error('OAuth sign-in required');
    const pair = await response.json();
    if (!pair.access_token || !pair.refresh_token || pair.refresh_token === fields.refresh_token ||
        pair.token_type?.toLowerCase() !== 'bearer' || !(pair.expires_in > 0)) throw Error('Invalid token response');
    refresh = pair.refresh_token;
    return {token:pair.access_token, expiresIn:pair.expires_in};
  }
  return {
    url,
    cancel() { verifier = null; },
    async complete(callback) {
      const target = new URL(callback), params = target.searchParams;
      if (!verifier || target.origin + target.pathname !== redirect || target.username || target.password || target.hash ||
          !['state','iss'].every(k => params.getAll(k).length === 1) ||
          params.get('state') !== state || params.get('iss') !== issuer) throw Error('Invalid callback');
      const proof = verifier;
      verifier = null;
      if (params.has('error') || params.getAll('code').length !== 1 || !params.get('code')) throw Error('Login cancelled');
      pending = tokens({grant_type:'authorization_code', redirect_uri:redirect, code:params.get('code'), code_verifier:proof})
        .finally(() => { pending = null; });
      return pending;
    },
    async renew() {
      if (pending) return pending;
      if (!refresh) throw Error('OAuth sign-in required');
      const previous = refresh;
      refresh = null; // An ambiguous failure consumes the chain. Do not retry the previous refresh token.
      pending = tokens({grant_type:'refresh_token', refresh_token:previous}).finally(() => { pending = null; });
      return pending;
    },
    async logout() {
      verifier = null;
      if (pending) await pending;
      const value = refresh;
      refresh = null;
      if (value && !(await post(issuer + '/protocol/openid-connect/logout', {refresh_token:value})).ok)
        throw Error('Logout not confirmed');
    }
  };
}
