import { discover } from './oauth.mjs';
import { clientPolicy } from './relay.mjs';

try {
  const [resource, issuer] = process.argv.slice(2);
  console.log(JSON.stringify(await discover(resource, issuer, clientPolicy().scopes)));
} catch {
  console.error('OAuth discovery failed. Check the trusted origin, issuer, scopes, CA and gateway routes.');
  process.exitCode = 1;
}
