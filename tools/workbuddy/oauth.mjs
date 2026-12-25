// Public metadata only. The trusted resource and issuer are operator input, never challenge supplied URLs.
export async function discover(resource, issuer, requested, request = fetch) {
  const origin = new URL(resource).origin, authority = new URL(issuer);
  const check = (valid, field) => { if (!valid) throw new Error('OAuth discovery rejected ' + field); };
  check(origin.startsWith('https://') && origin + '/mcp' === resource, 'resource');
  check(authority.protocol === 'https:' && /^\/realms\/[A-Za-z0-9._-]+$/.test(authority.pathname) &&
    issuer === authority.origin + authority.pathname, 'issuer');
  const read = url => request(url, { redirect:'error', signal:AbortSignal.timeout(10000),
    headers:{accept:'application/json, text/event-stream'} });
  const metadata = async response => {
    check(response.status === 200 && /^application\/json(?:\s*;|$)/i.test(response.headers.get('content-type')), 'content');
    const bytes = [];
    let length = 0;
    for await (const chunk of response.body) {
      length += chunk.byteLength;
      check(length <= 131072, 'size');
      bytes.push(chunk);
    }
    return JSON.parse(Buffer.concat(bytes).toString('utf8'));
  };
  const endpoint = origin + '/.well-known/oauth-protected-resource/mcp';
  const probe = await read(resource);
  await probe.body?.cancel();
  check(probe.status === 401, 'challenge');
  const header = probe.headers.get('www-authenticate') || '';
  if (header) {
    check(/^Bearer\s/i.test(header), 'scheme');
    const entries = [...header.matchAll(/\bresource_metadata\s*=\s*"([^"]*)"/gi)];
    if (/\bresource_metadata\b/i.test(header))
      check(entries.length === 1 && entries[0][1] === endpoint, 'metadata URL');
  }
  const doc = await metadata(await read(endpoint));
  check(doc.resource === resource && Array.isArray(doc.authorization_servers) &&
    doc.authorization_servers.length === 1 && doc.authorization_servers[0] === issuer, 'server');
  check(Array.isArray(doc.scopes_supported) && doc.scopes_supported.includes('generic.read') &&
    requested.every(s => s === 'openid' || doc.scopes_supported.includes(s)), 'scopes');
  const candidates = [authority.origin + '/.well-known/oauth-authorization-server' + authority.pathname,
    authority.origin + '/.well-known/openid-configuration' + authority.pathname,
    issuer + '/.well-known/openid-configuration'];
  for (const url of candidates) {
    const response = await read(url);
    if (response.status === 404) { await response.body?.cancel(); continue; }
    const server = await metadata(response);
    check(server.issuer === issuer && server.authorization_endpoint === issuer + '/protocol/openid-connect/auth' &&
      server.token_endpoint === issuer + '/protocol/openid-connect/token', 'endpoints');
    check(Array.isArray(server.code_challenge_methods_supported) && server.code_challenge_methods_supported.includes('S256') &&
      Array.isArray(server.response_types_supported) && server.response_types_supported.includes('code'), 'PKCE');
    return {resource, issuer, authorization_endpoint:server.authorization_endpoint, token_endpoint:server.token_endpoint,
      scope:[...new Set(['generic.read', ...requested])].join(' '), discovery:url};
  }
  throw new Error('Missing authorization server metadata');
}
