import {matchesCatalog} from './permissions.mjs';
const el = id => document.getElementById(id);
const text = (id, value) => { el(id).textContent = value; };
const show = (id, visible) => { el(id).hidden = !visible; };
const when = value => value ? new Date(value).toLocaleString('zh-CN', {hour12:false}) : '暂无';
const pages = ['tokens','create','access'];
const activities = {
  consent:'已授权后台访问', renew:'已重新授权', pat_mint:'创建令牌', pat_replace:'轮换令牌',
  retire:'旧令牌失效', revoke:'撤销令牌', revoke_all:'撤销全部个人委托',
  pat_commit_keycloak:'已续期登录凭据', pat_commit_supabase:'已续期数据凭据',
  pat_abort_keycloak:'登录凭据续期中断', pat_abort_supabase:'数据凭据续期中断',
  abandoned:'需要重新授权', tenant_change:'租户已变化'
};
const nativeLogin = document.body.dataset.login;
let challenge;
let me, catalog, tokens = [], expected = [], busy = false;
const notice = value => text('notice', value);
function append(parent, tag, value, cls) {
  const item = document.createElement(tag);
  if (cls) item.className = cls;
  if (value) item.textContent = value;
  parent.append(item);
  return item;
}
async function api(path, method = 'GET', data, unique = false) {
  const headers = {};
  if (method !== 'GET') headers['X-Mcp-Csrf'] = me.csrf;
  if (data) headers['Content-Type'] = 'application/json';
  if (unique) headers['Idempotency-Key'] = crypto.randomUUID();
  const res = await fetch('/console/ui/' + path, {method, headers, body:JSON.stringify(data),
    cache:'no-store', credentials:'same-origin', redirect:'error', signal:AbortSignal.timeout(20000)});
  if (!res.ok) throw new Error(String(res.status));
  if (res.status !== 204) return res.json();
}
function signedOut() {
  me = catalog = challenge = null;
  show('enterpriseLogin',!nativeLogin);
  show('nativeLogin',!!nativeLogin);
  tokens = [];
  el('secret').close();
  text('value','');
  el('credentials').reset();
  el('mint').reset();
  for (const id of ['environment','list','options','events','tenant','identity','account']) text(id,'');
  show('desk',false);
  show('logout',false);
  show('welcome',true);
}
async function run(action) {
  if (busy) return;
  busy = true;
  notice('');
  try { await action(); }
  catch (error) {
    if (error.message === '401' || !me) signedOut();
    notice(({
      '400':'请检查输入内容和所选权限。','401':'登录已失效，请重新登录。',
      '403':'验证失败。请核对账号、权限或重新登录，再发起授权。',
      '409':'令牌数量已满、授权或版本已变化。请刷新列表并核对。',
      '503':'身份服务暂时不可用，请稍后重试。'
    })[error.message] || '未确认操作结果。请先刷新列表，撤销未能保存的令牌后再创建。');
    window.scrollTo(0,0);
  } finally { busy = false; }
}
function renderTokens() {
  text('count','有效期内的令牌 · ' + tokens.length + ' / 5');
  text('list','');
  if (!tokens.length) append(el('list'),'p','暂无令牌。完成授权后，选择「创建令牌」配置访问范围。');
  for (const t of tokens) {
    const row = append(el('list'),'article');
    const bar = append(row,'div',null,'bar');
    append(bar,'strong',t.name);
    append(bar,'code',(t.interrupted ? '已暂停 · ' : '') + t.id.slice(0,8) + ' · v' + t.version);
    append(row,'p','到期 ' + when(t.expiresAt) + '　最近使用 ' + when(t.lastUsed));
    append(row,'p',t.tools.map(v => v.name + ' (' + v.resources.join('、') + ')').join(' · '));
    const actions = append(row,'div',null,'actions');
    const rotate = append(actions,'button','轮换');
    rotate.disabled = !canIssue() || t.interrupted;
    rotate.onclick = () => run(async () => {
      if (confirm('轮换「' + t.name + '」后旧值立即失效。新值保留原权限和到期时间，继续吗？'))
        await reveal('tokens/' + t.id + '/rotate',{version:t.version},t.tools);
    });
    append(actions,'button','撤销','danger').onclick = () => run(async () => {
      if (!confirm('确认撤销「' + t.name + '」并断开它的会话？')) return;
      await api('tokens/' + t.id,'DELETE');
      await load();
      notice('已撤销该令牌。');
    });
  }
}
function canIssue() {
  return me.issuePat && me.recent && me.info.enabled && me.info.verified && me.info.until && !me.info.paused;
}
async function load() {
  me = await api('me');
  challenge = null;
  catalog = null;
  const info = me.info;
  text('environment',me.environment);
  text('identity',me.identity);
  text('tenant',me.tenant || '待验证');
  text('account',me.account || (info.bound ? '已绑定 · 待验证' : '未绑定'));
  text('until',!info.enabled || !me.acceptPat ? '已停用' : info.paused ? '需要重新授权' :
    info.until ? when(info.until) : '尚未授权');
  text('endpoint',me.endpoint);
  show('welcome',false);
  show('desk',true);
  show('logout',true);
  tokens = info.bound ? await api('tokens') : [];
  renderTokens();
  text('events','');
  if (!info.events.length) append(el('events'),'p','暂无活动');
  for (const event of info.events)
    append(el('events'),'div',when(event.at) + '　' + (activities[event.action] || '授权状态变化'));
  text('impact','本次操作涉及 ' + tokens.length + ' 枚令牌。全部撤销会同时清除长期委托和关联的短会话。');
  el('revokeAll').disabled = !info.until;
  el('renew').disabled = !me.issuePat || !me.recent || !info.verified || !info.enabled;
  if (!me.recent) notice('创建、轮换和授权需在登录后 5 分钟内操作，请重新登录。');
  else if (!me.issuePat || !info.enabled) notice('签发已暂停。你仍可查看和撤销令牌。');
  await page('tokens');
}
async function page(name) {
  const info = me.info;
  const proof = !info.verified || me.ready;
  const consent = !proof && (!info.until || info.paused);
  const setup = name !== 'access' && me.recent && me.issuePat && info.enabled;
  show('proof',setup && proof);
  show('consent',setup && consent);
  text('proofTitle',me.ready ? '确认独立数据会话' : '验证 Supabase 账号');
  text('proofNote',me.ready ? '请在 90 秒内再次验证同一账号，用于独立续期。密码不会保存。' :
    '请输入本人的数据账号。若租户已变更，请确认重新绑定，原绑定下的令牌将失效。');
  for (const panel of pages) show(panel,panel === name && (panel !== 'create' || canIssue() && !me.ready));
  document.querySelectorAll('nav button').forEach(btn => btn.setAttribute('aria-pressed',String(btn.dataset.page === name)));
  if (name !== 'create' || el('create').hidden) return;
  text('options','');
  el('issue').disabled = true;
  catalog = await api('capabilities');
  for (const tool of catalog.tools) for (const resource of tool.resources) {
    const label = append(el('options'),'label');
    const box = append(label,'input');
    box.type = 'checkbox';
    box.name = tool.name;
    box.value = resource;
    const copy = append(label,'span',tool.name);
    const nested = catalog.dependencies[tool.name];
    append(copy,'small',resource + (nested ? ' · 依赖 ' + nested : '') +
      (tool.name.startsWith('generic__export_') ? ' · 允许导出数据' : ''));
  }
  selection();
}
function rights() {
  return catalog.tools.map(t => ({name:t.name, resources:[...el('options').querySelectorAll(':checked')]
    .filter(b => b.name === t.name).map(b => b.value)})).filter(t => t.resources.length);
}
function selection() {
  if (!catalog) return;
  const n = rights().length;
  text('selected','已选择 ' + n + ' 项工具');
  el('issue').disabled = !n || tokens.length >= 5;
  const until = Math.min(Date.now() + el('mint').elements.ttl.valueAsNumber * 86400000, Date.parse(me.info.until));
  text('deadline','预计到期 ' + when(until) + '，最晚不超过长期委托期限。');
}
async function reveal(path, data, grants = data.tools) {
  const response = await api(path,'POST',data,true);
  el('mint').reset();
  if (response.token) {
    expected = grants;
    text('value',response.token);
    text('diagnosis','');
    el('secret').showModal();
  } else notice('请求已处理，无法再次显示明文。请核对列表并轮换。');
  await load();
}
async function diagnose() {
  const grants = expected;
  const headers = {authorization:'Bearer ' + el('value').textContent,
    accept:'application/json, text/event-stream','content-type':'application/json'};
  const send = (method, data) => fetch('/mcp',{method,headers,credentials:'omit',body:JSON.stringify(data),
    cache:'no-store',redirect:'error',signal:AbortSignal.timeout(15000)});
  let id = 0;
  async function rpc(method, params = {}) {
    const r = await send('POST',{jsonrpc:'2.0',method,params,id:++id});
    if (!r.ok) throw new Error(String(r.status));
    const raw = await r.text();
    const envelope = JSON.parse(raw.startsWith('{') ? raw : raw.split('\n').find(s=>s.startsWith('data:')).slice(5));
    if (!envelope.result) throw new Error('rpc');
    if (method === 'initialize') {
      if (!r.headers.has('mcp-session-id')) throw new Error('session');
      headers['mcp-session-id'] = r.headers.get('mcp-session-id');
      headers['mcp-protocol-version'] = envelope.result.protocolVersion;
    }
    return envelope.result;
  }
  el('test').disabled = true;
  text('diagnosis','正在握手并检查工具目录…');
  try {
    await rpc('initialize',{protocolVersion:'2025-11-25',capabilities:{},clientInfo:{name:'console',version:'1'}});
    const ack = await send('POST',{jsonrpc:'2.0',method:'notifications/initialized'});
    if (!ack.ok) throw new Error(String(ack.status));
    const list = await rpc('tools/list');
    if (grants !== expected) return;
    text('diagnosis',matchesCatalog(grants,list)
      ? '连接成功 · 可见 ' + list.tools.length + ' 个工具 · ' + when(Date.now())
      : '已握手，工具目录与所选授权不一致。请核对权限和服务状态，若触发限流，稍后再试。');
  } catch (error) {
    text('diagnosis',({'401':'令牌已失效','403':'权限不足或需要重新授权','404':'会话已失效，请重新连接'})[error.message]
      || '连接失败，请核对服务状态。');
  } finally {
    if (headers['mcp-session-id']) await send('DELETE').catch(()=>{});
    el('test').disabled = false;
  }
}
el('test').onclick = diagnose;
el('copy').onclick = async () => {
  try { await navigator.clipboard.writeText(el('value').textContent); text('diagnosis','已复制，请安全保存。'); }
  catch { text('diagnosis','请选中上方令牌并手动复制。'); }
};
el('close').onclick = () => el('secret').close();
el('secret').onclose = () => { expected = []; text('value',''); };
window.addEventListener('pagehide',() => { text('value',''); el('credentials').reset(); });
window.addEventListener('pageshow',e => { if (e.persisted) location.reload(); });
el('copyUrl').onclick = () => run(async () => {
  await navigator.clipboard.writeText(me.endpoint);
  notice('已复制 MCP 地址。');
});
el('refresh').onclick = () => run(load);
el('logout').onclick = () => run(async () => {
  await api('logout','DELETE');
  signedOut();
  if (nativeLogin) location.reload();
});
for (const btn of document.querySelectorAll('nav button')) btn.onclick = () => run(()=>page(btn.dataset.page));
if (nativeLogin) {
  el('fresh').onclick = event => { event.preventDefault(); el('logout').click(); };
  el('nativeLogin').onsubmit = event => {
    event.preventDefault();
    run(async () => {
      const form = event.target.elements;
      const body = JSON.stringify({email:form.email.value.trim(),password:form.password.value});
      form.password.value = '';
      const result = await fetch('/console/login',{method:'POST',credentials:'same-origin',redirect:'error',
        headers:{'content-type':'application/json','X-Mcp-Csrf':nativeLogin},body});
      if (!result.ok) throw new Error(String(result.status));
      location.reload();
    });
  };
}
el('credentials').onsubmit = event => {
  event.preventDefault();
  run(async () => {
    const form = event.target.elements;
    const data = {email:form.email.value.trim(),password:form.password.value};
    form.password.value = '';
    if (!me.ready)
      data.reverify = confirm('确认绑定此账号？如需恢复旧绑定，旧会话和相关令牌将一并失效。');
    if (data.reverify === false) return;
    if (me.ready) {
      if (nativeLogin) data.state = challenge;
      try { await api('authorization/complete','POST',data); }
      catch (error) { await load(); throw error; }
    } else await api('bind','POST',data);
    await load();
  });
};
el('authorize').onclick = el('renew').onclick = () => run(async () => {
  if (me.info.until && !confirm('重新授权将断开 ' + tokens.length + ' 枚令牌的现有连接，继续吗？')) return;
  const result = await api('authorization/start','POST',{});
  if (nativeLogin) {
    challenge = result.state;
    me.ready = true;
    await page('tokens');
  } else location.assign(result.url);
});
el('mint').oninput = selection;
el('mint').onsubmit = event => {
  event.preventDefault();
  run(async () => {
    const form = event.target.elements;
    await reveal('tokens',{name:form.name.value.trim(),ttlDays:form.ttl.valueAsNumber,
      tools:rights(),releaseDigest:catalog.releaseDigest});
  });
};
el('revokeAll').onclick = () => run(async () => {
  if (!confirm('确认撤销全部个人委托和 ' + tokens.length + ' 枚令牌？此操作无法撤回。')) return;
  await api('authorization','DELETE');
  await load();
  notice('已撤销全部个人委托。');
});
run(async () => {
  try { await load(); }
  catch (error) {
    if (error.message !== '401') throw error;
    signedOut();
  }
  if (location.hash === '#authorization-failed') {
    history.replaceState(null,'','/console/');
    notice('未完成身份验证或授权超时，请重新发起。');
  }
});
