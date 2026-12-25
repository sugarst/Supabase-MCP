// Synthetic k3s only. No trace recording, provider responses, URLs with queries or credentials in logs.
import {createRequire} from 'node:module';
import {resolve} from 'node:path';
import {strict as assert} from 'node:assert';
import {existsSync} from 'node:fs';

const {chromium} = createRequire(resolve('artifacts/m3/package.json'))('playwright-core');
let raw = '';
for await (const chunk of process.stdin) raw += chunk;
const input = JSON.parse(raw);
raw = '';
const origin = 'https://delegation:8081';
const url = origin + '/console/';
const executablePath = process.env.M3_CHROME || 'C:/Program Files/Google/Chrome/Application/chrome.exe';
assert(existsSync(executablePath));
const browsers = [];
async function open(port) {
  const browser = await chromium.launch({executablePath, headless:true, chromiumSandbox:true, args:[
    '--no-proxy-server', '--disable-background-networking', '--disable-quic',
    '--ignore-certificate-errors-spki-list=' + input.pins.join(','),
    '--host-resolver-rules=MAP api 127.0.0.1:' + input.api + ',MAP delegation 127.0.0.1:' + port + ',MAP * ~NOTFOUND'
  ]});
  browsers.push(browser);
  const context = await browser.newContext({serviceWorkers:'block'});
  await context.route('**/*', route => {
    const u = new URL(route.request().url());
    if (![origin,'https://api'].includes(u.origin)) return route.abort();
    return route.continue();
  });
  const page = await context.newPage();
  page.setDefaultTimeout(15000);
  return page;
}

let stage = 'entry';
const statuses = [];
const metrics = {};
async function main() {
  const page = await open(input.portals[0]);
  page.on('response',r => {
    const u = new URL(r.url());
    if (u.origin === origin) statuses.push(u.pathname.replace(/[a-f0-9-]{32,}/g,'id') + '=' + r.status());
  });
  page.on('pageerror', e => statuses.push(e.name));
  const click = selector => page.locator(selector).click();
  const visible = selector => page.locator(selector).first().waitFor();
  const waitIdle = () => page.waitForLoadState('networkidle');
  page.on('dialog',d => d.accept());
  const home = await page.goto(url);
  assert.equal(home.status(),200);
  assert.equal(home.headers()['cache-control'],'no-store');
  assert(home.headers()['content-security-policy'].includes("frame-ancestors 'none'"));
  await visible('#welcome');
  async function login() {
    await page.locator('#password').waitFor();
    assert.equal(new URL(page.url()).origin,'https://api');
    const username = page.locator('#username');
    if (await username.isVisible() && await username.isEditable()) await username.fill('employee-a');
    await page.fill('#password',input.password);
    await click('#kc-login');
    await page.waitForURL(url + '*');
    await waitIdle();
    assert(page.url() === url);
    await visible('#desk');
  }
  stage = 'Keycloak login';
  await click('#welcome a');
  await login();
  const cookies = await page.context().cookies(origin);
  const cookie = cookies.find(c=>c.name === '__Host-mcp-console');
  assert(cookie && cookie.httpOnly && cookie.secure && cookie.sameSite === 'Lax' && cookie.path === '/');
  stage = 'replica';
  const peer = await open(input.portals[1]);
  await peer.context().addCookies([cookie]);
  await peer.goto(url);
  await peer.locator('#desk').waitFor();
  metrics.replicas = 2;
  const withoutCsrf = await peer.evaluate(async () => (await fetch('/console/ui/logout',{method:'DELETE'})).status);
  assert.equal(withoutCsrf,403);
  metrics.csrf = withoutCsrf;
  // A valid portal cookie alone must neither initialize MCP nor pass a Bearer API.
  const boundaries = await peer.evaluate(async () => Promise.all(['/mcp','/console/api/tokens'].map(
    async path => (await fetch(path)).status)));
  assert.deepEqual(boundaries,[401,401]);
  metrics.cookieOnly = boundaries;
  async function prove() {
    await page.fill('#credentials input[name=email]','alice@example.com');
    await page.fill('#credentials input[name=password]',input.password);
    await click('#credentials button');
    await waitIdle();
    await page.locator('#proof').waitFor({state:'hidden'});
  }
  stage = 'data identity';
  await prove();
  assert.equal(await page.textContent('#tenant'),'north');
  stage = 'offline consent';
  await click('#authorize');
  await login();
  await prove();
  await visible('#tokens');
  const getValue = async () => {
    await visible('#secret');
    const value = await page.textContent('#value');
    assert(/^mcp_pat_v1_[a-f0-9]{32}\.[a-f0-9]{64}$/.test(value));
    assert(await page.evaluate(() => localStorage.length === 0 && sessionStorage.length === 0));
    await waitIdle();
    return value;
  };
  const close = async () => {
    await click('#close');
    await page.locator('#value:empty').waitFor({state:'attached'});
    assert(!(await page.content()).includes('mcp_pat_'));
  };
  const mint = async label => {
    await click('[data-page=create]');
    await visible('#options input');
    if (input.stock) {
      const pairs = await page.locator('#options input').evaluateAll(xs=>xs.map(x=>x.name+'@'+x.value).sort());
      const expected = ['order__check_order@public.orders','inventory__check_stock@public.stock_items',
        'generic__export_orders_csv@public.orders'];
      for (const table of ['orders','stock_items']) {
        for (const op of ['count_'+table,'get_'+table,'list_'+table,'list_tables','describe_table','list_views'])
          expected.push('generic__'+op+'@public.'+table);
      }
      assert.deepEqual(pairs,expected.sort());
    } else assert.equal(await page.locator('#options input').count(),8);
    assert(await page.isDisabled('#issue'));
    await page.fill('#mint input[name=name]',label);
    for (const name of (input.stock?['inventory__check_stock','order__check_order']:['generic__list_orders','order__check_order']))
      await page.check('#options input[name="' + name + '"]');
    await click('#issue');
    return getValue();
  };
  const probe = token => page.evaluate(async value => {
    const headers = {authorization:'Bearer ' + value,accept:'application/json, text/event-stream',
      'content-type':'application/json'};
    const r = await fetch('/mcp',{method:'POST',credentials:'omit',headers,body:JSON.stringify({
      jsonrpc:'2.0',method:'initialize',id:1,params:{protocolVersion:'2025-11-25',capabilities:{},
        clientInfo:{name:'pilot',version:'1'}}})});
    if (r.ok) {
      headers['mcp-session-id'] = r.headers.get('mcp-session-id');
      await r.text();
      await fetch('/mcp',{method:'DELETE',credentials:'omit',headers});
    }
    return r.status;
  },token);
  stage = 'self service';
  const first = await mint('WorkBuddy test');
  const started = Date.now();
  await Promise.all([page.waitForResponse(r=>r.url()===origin+'/mcp' && r.request().method()==='DELETE'), click('#test')]);
  await page.locator('#test:enabled').waitFor();
  const diagnosis = await page.textContent('#diagnosis');
  const count = diagnosis.match(/可见 (\d+) 个工具/);
  statuses.push('tools='+(count?.[1] ?? 'error'));
  assert.equal(count?.[1],'2');
  metrics.tools = 2;
  if (input.stock) {
    stage = 'stock scope';
    const result = await page.evaluate(async ({token,itemId})=>{
      const headers={authorization:'Bearer '+token,accept:'application/json, text/event-stream',
        'content-type':'application/json','mcp-protocol-version':'2025-11-25'};
      let id=0;
      const send=(method,params)=>fetch('/mcp',{method:'POST',credentials:'omit',headers,
        body:JSON.stringify({jsonrpc:'2.0',id:method.startsWith('notifications/')?undefined:++id,method,params})});
      const init=await send('initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'stock',version:'1'}});
      headers['mcp-session-id']=init.headers.get('mcp-session-id');
      await init.text();
      await send('notifications/initialized',{});
      const call=(name,args)=>send('tools/call',{name,arguments:args});
      const check=await call('inventory__check_stock',{itemId,quantity:2});
      const raw=await check.text();
      const rpc=JSON.parse(raw.startsWith('{')?raw:raw.split('\n').find(l=>l.startsWith('data:')).slice(5));
      const stockCheck=JSON.parse(rpc.result.content[0].text).result==='sufficient';
      const stockRead=(await call('generic__get_stock_items',{id:itemId})).status;
      const stockExport=(await call('generic__export_stock_items_csv',{})).status;
      await fetch('/mcp',{method:'DELETE',headers,credentials:'omit'});
      return {stockCheck,stockRead,stockExport};
    },{token:first,itemId:input.stock});
    assert.deepEqual(result,{stockCheck:true,stockRead:403,stockExport:403});
    Object.assign(metrics,result);
  }
  stage = 'secret clearing';
  await close();
  stage = 'rotation';
  await page.locator('#list article').filter({hasText:'WorkBuddy test'}).waitFor();
  await click('#list article button:first-child');
  const second = await getValue();
  assert(first !== second);
  await close();
  assert.equal(await probe(first),401);
  assert.equal(await probe(second),200);
  stage = 'fixed PAT after provider expiry';
  await new Promise(resolve=>setTimeout(resolve,Math.max(0,started+90000-Date.now())));
  assert.equal(await probe(second),200);
  metrics.afterExpiry = 200;
  stage = 'renewal';
  await click('[data-page=access]');
  await click('#renew');
  await login();
  await prove();
  assert.equal(await probe(second),200);
  stage = 'single revoke';
  await click('#list .danger');
  await page.locator('#list article').waitFor({state:'detached'});
  await waitIdle();
  assert.equal(await probe(second),401);
  stage = 'logout';
  const third = await mint('Pilot 2');
  await close();
  // The secret appears before the list refresh finishes. Wait for the
  // actual row, since a previous networkidle event can already be satisfied.
  await page.locator('#list article').filter({hasText:'Pilot 2'}).waitFor();
  stage = 'explicit logout';
  await click('#logout');
  await visible('#welcome');
  assert.equal(await probe(third),200);
  assert.equal(await peer.evaluate(async () => (await fetch('/console/ui/me')).status),401);
  metrics.logout = 'cookie-revoked-pat-active';
  stage = 're-login, revoke all';
  await click('#welcome a');
  await login();
  await click('[data-page=access]');
  await click('#revokeAll');
  await page.locator('#list article').waitFor({state:'detached'});
  await waitIdle();
  assert.equal(await probe(third),401);
  await click('#logout');
  await visible('#welcome');
  metrics.lifecycle = true;
  console.log(JSON.stringify(metrics));
}
try { await main(); }
catch (error) {
  const line = error.stack?.match(/m3-browser\.mjs:(\d+):/)?.[1] ?? '';
  console.error('Failed', stage, error.name, line, statuses.slice(-12).join(' '));
  process.exitCode = 1;
} finally { for (const browser of browsers) await browser.close(); }
