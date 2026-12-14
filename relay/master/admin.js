// Admin console for remoteflash_master. Loaded as an external script so the
// page can run under a strict Content-Security-Policy (no inline JS or CSS).

const LOCAL_KEY = 'rfAdminKey', SESSION_KEY = 'rfAdminSessionKey', REFRESH_MS = 5000;
const EMPTY = { users: [], devices: [] };
const $ = id => document.getElementById(id);
const $$ = (selector, root = document) => root.querySelectorAll(selector);
const enc = encodeURIComponent;

document.addEventListener('alpine:init', () => {
  Alpine.data('loginPanel', () => ({
    keyVisible: false,
    get keyInputType() { return this.keyVisible ? 'text' : 'password'; },
    get keyToggleLabel() { return this.keyVisible ? '隐藏' : '显示'; },
    toggleKey() {
      this.keyVisible = !this.keyVisible;
      $('adminKey').focus();
    },
  }));
});

const lists = {
  relay: { query: '' },
  account: { query: '', plan: '', status: '', sort: 'created', page: 0, size: 12 },
  audit: { query: '', kind: '', page: 0, size: 20 },
};
const fresh = () => ({ key: '', tab: 'overview', status: null, accounts: null, stats: null, audit: null, sessions: null,
  orgs: null, joinLinks: null, modalUser: null, onlineIds: new Set(), busy: new Set(), timer: null, tick: 0 });
let state = fresh();

// --------------------------------------------------------------- utilities

const esc = value => String(value ?? '').replace(/[&<>"']/g, c =>
  ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c]);
const matches = (query, ...values) => !query || values.some(v => String(v ?? '').toLowerCase().includes(query));
const pill = (text, cls = '') => `<span class="pill ${cls}">${esc(text)}</span>`;
const button = (label, data, cls = '', extra = '') => `<button class="btn small ${cls}" type="button" ${
  Object.entries(data).map(([k, v]) => `data-${k}="${esc(v)}"`).join(' ')}${extra}>${label}</button>`;
const emptyRow = (cols, text, cls = '') => `<tr><td colspan="${cols}" class="empty-row ${cls}">${esc(text)}</td></tr>`;
const tbody = (id, rows, cols, empty) => { $(id).innerHTML = rows.length ? rows.join('') : emptyRow(cols, empty); };
const table = (head, rows) => `<table><thead><tr>${head.map(h => `<th>${h}</th>`).join('')}</tr></thead><tbody>${rows}</tbody></table>`;
const groupBy = items => {
  const map = new Map();
  for (const item of items) (map.get(item.user_id) || map.set(item.user_id, []).get(item.user_id)).push(item);
  return map;
};
const accountsOn = () => !!(state.status && state.status.accountConfigured);
const enterpriseOn = () => !!(state.status && state.status.enterpriseSessions);
const isOnline = device => state.onlineIds.has(device.device_id);

function ago(s) {
  if (s == null || s < 0) return '—';
  if (s < 60) return s + ' 秒前';
  if (s < 3600) return Math.floor(s / 60) + ' 分钟前';
  return s < 86400 ? Math.floor(s / 3600) + ' 小时前' : Math.floor(s / 86400) + ' 天前';
}

function duration(s) {
  if (s == null) return '—';
  const d = Math.floor(s / 86400), h = Math.floor(s % 86400 / 3600), m = Math.floor(s % 3600 / 60);
  return d ? `${d} 天 ${h} 小时` : h ? `${h} 小时 ${m} 分` : m + ' 分';
}

const fmtTime = s => s ? new Date(s * 1000).toLocaleString('zh-CN', { hour12: false }) : '—';

function fill(values) {
  for (const [key, value] of Object.entries(values)) {
    $$(`[data-stat="${key}"]`).forEach(el => { el.textContent = value; });
  }
}

function toast(text, bad) {
  const el = $('toast');
  el.textContent = text;
  el.classList.toggle('bad', !!bad);
  el.classList.add('show');
  clearTimeout(el._timer);
  el._timer = setTimeout(() => el.classList.remove('show'), 2600);
}

function setBusy(key, on) {
  if (!key) return;
  state.busy[on ? 'add' : 'delete'](key);
  $$('[data-busy]').forEach(el => { if (el.dataset.busy === key) el.disabled = on; });
  if (key === 'create-user') updateCreateSubmit();
}

// ------------------------------------------------------------------- api

// A 401 after sign-in returns to the login screen; such errors are marked
// silent so callers do not also toast them.
async function api(path, opts = {}) {
  const headers = {};
  if (opts.body !== undefined) headers['Content-Type'] = 'application/json';
  if (state.key) headers['X-Admin-Key'] = state.key;
  const response = await fetch(path, { ...opts, headers });
  let payload = null;
  if ((response.headers.get('content-type') || '').includes('application/json')) {
    payload = await response.json().catch(() => null);
  }
  if (response.ok) return payload || {};
  const error = new Error((payload && (payload.message || payload.error)) || 'HTTP ' + response.status);
  error.status = response.status;
  if (error.status === 401 && !$('shell').hidden) {
    showLogin('管理密钥已失效，请重新连接');
    error.silent = true;
  }
  throw error;
}

async function load(path, apply, { rows, prefix } = {}) {
  try {
    apply(await api(path));
    return true;
  } catch (error) {
    if (error.silent) return false;
    if (rows) $(rows).innerHTML = emptyRow(5, error.message, 'bad');
    if (prefix && error.status !== 404) toast(prefix + error.message, true);
    return false;
  }
}

// --------------------------------------------------------- login and keys

function storedKey() {
  try { return sessionStorage.getItem(SESSION_KEY) || localStorage.getItem(LOCAL_KEY) || ''; } catch (_) { return ''; }
}

function persistKey(key, remember) {
  try {
    sessionStorage.removeItem(SESSION_KEY);
    localStorage.removeItem(LOCAL_KEY);
    if (key) (remember ? localStorage : sessionStorage).setItem(remember ? LOCAL_KEY : SESSION_KEY, key);
  } catch (_) { /* storage can be disabled */ }
}

function showLogin(message, focus = true) {
  stopRefresh();
  clearAuth();
  closeModal();
  $('login').hidden = false;
  $('shell').hidden = true;
  $('loginError').textContent = message || '';
  if (focus) {
    $('adminKey').focus();
    $('adminKey').select();
  }
}

async function connect(key, auto) {
  state.key = key || '';
  const button = $('loginBtn'), label = $('loginBtnLabel');
  button.disabled = true;
  button.classList.add('loading');
  label.textContent = '连接中…';
  $('loginError').textContent = '';
  try {
    state.status = await api('/api/status');
    $('login').hidden = true;
    $('shell').hidden = false;
    setTab(state.tab, true);
    await refreshAll();
    startRefresh();
  } catch (error) {
    showLogin(error.status === 401 ? (auto ? '管理密钥已失效，请重新输入' : '管理密钥无效')
      : '无法连接 master：' + error.message);
  } finally {
    button.disabled = false;
    button.classList.remove('loading');
    label.textContent = '连接';
  }
}

function logout() {
  persistKey('');
  stopRefresh();
  state = fresh();
  lists.account.page = lists.audit.page = 0;
  $('adminKey').value = '';
  $('rememberKey').checked = false;
  showLogin('', false);
}

// ------------------------------------------------------------- navigation

function setTab(name, force) {
  if (!force && state.tab === name) return;
  if (state.tab === 'auth' && name !== 'auth') {
    authForm.elements.smtpPassword.value = authForm.elements.smsToken.value = '';
    $('inviteResult').textContent = '';
  }
  state.tab = name;
  $$('.tab').forEach(tab => {
    tab.classList.toggle('active', tab.dataset.tab === name);
    tab.setAttribute('aria-selected', String(tab.dataset.tab === name));
  });
  $$('.view').forEach(view => { view.hidden = view.id !== 'view-' + name; });
  if (name === 'accounts' && state.status) {
    renderAccounts();
    if (accountsOn() && !state.accounts) {
      $('accountRows').innerHTML = emptyRow(5, '加载中…');
      loadAccounts();
    }
  }
  if (name === 'relay') loadSessions();
  if (name === 'auth' && accountsOn() && !state.busy.has('auth')) {
    if (!state.authMode) loadAuth();
    else loadAccountOrgs($('authOrgStatus'), authForm.elements.orgId);
  }
  if (name === 'join') {
    $('joinRows').innerHTML = emptyRow(6, '加载中…');
    loadOrgs();
    loadJoinLinks();
  }
  if (name === 'audit' && !state.audit) {
    $('auditRows').innerHTML = emptyRow(5, '加载中…');
    loadAudit();
  }
  if ((name === 'accounts' || name === 'overview') && accountsOn() && !state.stats) loadStats();
}

// ------------------------------------------------------------- data loads

async function loadStatus(silent) {
  const ok = await load('/api/status', status => {
    state.status = status;
    state.onlineIds = new Set(status.hostsUdp.concat(status.hostsTcp).map(host => host.id));
    renderStatus();
    if (state.tab === 'accounts' && state.accounts) renderAccounts();
  }, { prefix: silent ? '' : '刷新状态失败：' });
  $('connState').textContent = ok ? '已连接' : '连接中断';
  $('connState').classList.toggle('stale', !ok);
  return ok;
}

const loadStats = () => accountsOn() &&
  load('/v1/admin/stats', stats => { state.stats = stats; renderStats(); }, { prefix: '读取账号统计失败：' });
const loadAccounts = () => accountsOn() &&
  load('/v1/admin/users', accounts => { state.accounts = accounts; renderAccounts(); },
    { rows: 'accountRows', prefix: '读取账号失败：' });
const sessionsOn = () => !!(state.status && state.status.enterpriseSessions);
const loadSessions = () => sessionsOn() &&
  load('/api/sessions', data => { state.sessions = data.sessions || []; renderSessions(); }, { rows: 'sessionRows' });
const loadAudit = () =>
  load('/api/audit?limit=500', data => { state.audit = data.events || []; renderAudit(); }, { rows: 'auditRows' });

async function loadOrgs() {
  if (!enterpriseOn() || state.orgs) return;
  const ok = await load('/api/orgs', orgs => {
    state.orgs = orgs;
    $('joinOrg').replaceChildren(...orgs.map(org => new Option(org.name, org.id)));
  }, { prefix: '读取组织失败：' });
  if (ok) await loadJoinLinks();
}

const loadJoinLinks = () => enterpriseOn() &&
  load('/api/join-links?limit=100&org=' + enc($('joinOrg').value || ''), links => {
    state.joinLinks = links;
    renderJoinLinks();
  }, { rows: 'joinRows', prefix: '读取注册链接失败：' });

async function refreshAll() {
  if (!await loadStatus()) return;
  if (accountsOn()) await Promise.all([loadStats(), loadAccounts()]);
  if (state.tab === 'relay') await loadSessions();
  if (state.tab === 'audit') await loadAudit();
}

function startRefresh() {
  stopRefresh();
  state.tick = 0;
  state.timer = setInterval(async () => {
    if (document.hidden || !await loadStatus(true)) return;
    if (state.tab === 'relay') await loadSessions();
    if (++state.tick % 2) return;
    if (accountsOn() && (state.tab === 'overview' || state.tab === 'accounts')) {
      await loadStats();
      if (!state.modalUser) await loadAccounts();
    }
    if (state.tab === 'audit') await loadAudit();
  }, REFRESH_MS);
}

function stopRefresh() {
  clearInterval(state.timer);
  state.timer = null;
}

// -------------------------------------------------------------- rendering

function renderStats() {
  const stats = state.stats || { users: 0, devices: 0 };
  const online = (state.accounts || EMPTY).devices.filter(isOnline).length;
  fill({ users: stats.users, devices: stats.devices, online });
}

function pager(name, items) {
  const list = lists[name];
  const pages = Math.max(1, Math.ceil(items.length / list.size));
  list.page = Math.min(Math.max(0, list.page), pages - 1);
  const start = list.page * list.size, end = Math.min(items.length, start + list.size);
  const el = $$(`[data-pager="${name}"]`)[0];
  el.hidden = pages <= 1;
  el.querySelector('span').textContent = `第 ${list.page + 1} / ${pages} 页`;
  $$('[data-dir]', el).forEach(b => { b.disabled = b.dataset.dir < 0 ? list.page === 0 : list.page >= pages - 1; });
  return { start, end, items: items.slice(start, end) };
}

function hostRow(host) {
  return `<tr><td class="mono">${esc(host.id)}</td><td class="mono">${esc(host.endpoint)}</td>
    <td>${ago(host.lastSeenSeconds)}</td>
    <td>${pill(host.account ? '账号' : '密钥', host.account ? 'account' : '')} <span class="mono muted">${esc(host.key)}</span></td>
    <td class="muted">${host.maxBitrateMbps ? host.maxBitrateMbps + ' Mb/s' : '—'}</td>
    <td class="actions">${button('解除绑定', { action: 'forget-id', id: host.id })}</td></tr>`;
}

function forwarderRow(f) {
  const status = f.draining ? pill('排空中', 'warn') : f.healthy ? pill('正常', 'ok') : pill('心跳超时', 'bad');
  const load = f.loadReported ? String(f.load) : `${f.load} <span class="muted" title="旧版转发服务未上报连接数，按最近分配估算">估算</span>`;
  const toggle = f.draining
    ? button('启用', { action: 'forwarder-enable', endpoint: f.endpoint, busy: 'fwd-' + f.endpoint })
    : button('排空', { action: 'forwarder-drain', endpoint: f.endpoint, busy: 'fwd-' + f.endpoint });
  return `<tr><td class="mono">${esc(f.endpoint)}</td><td>${f.region ? esc(f.region) : '<span class="muted">—</span>'}</td>
    <td>${status}</td><td>${load}</td><td>${ago(f.lastSeenSeconds)}</td><td class="actions">${toggle}</td></tr>`;
}

const clock = s => new Date(s * 1000).toLocaleString();

function renderSessions() {
  const query = lists.relay.query.trim().toLowerCase();
  const rows = (state.sessions || []).filter(s => matches(query, s.organization, s.email, s.device, s.deviceName, s.id));
  tbody('sessionRows', rows.map(s => `<tr><td>${esc(s.organization)}</td><td>${esc(s.email)}</td>
    <td><span class="mono">${esc(s.device)}</span> <span class="muted">${esc(s.deviceName)}</span></td>
    <td>${pill(s.permission === 'control' ? '控制' : '查看', s.permission === 'control' ? 'account' : '')}</td>
    <td>${s.issued ? clock(s.issued) : '—'}</td><td>${clock(s.expires)}</td>
    <td>${s.revoked ? pill('已撤销', 'bad') : pill('活跃', 'ok')}</td>
    <td class="actions">${s.revoked ? '' : button('撤销', { action: 'session-revoke', id: s.id, busy: 'session-' + s.id }, 'danger')}</td></tr>`),
  8, query ? '没有匹配的会话' : '暂无活跃会话');
  fill({ sessions: rows.filter(s => !s.revoked).length });
}

const checkNames = { database: '数据库', udp: 'UDP 发现循环', tcp: 'TCP 发现循环', sweeper: '过期清理循环' };

function renderHealth(health) {
  if (!health) return;
  const failed = health.checks.filter(c => !c.ok).map(c => checkNames[c.name] || c.name);
  tbody('healthRows', health.checks.map(c => `<tr><td>${esc(checkNames[c.name] || c.name)}</td>
    <td>${c.ok ? pill('正常', 'ok') : pill(c.state === 'stalled' ? '停滞' : '异常', 'bad')}</td>
    <td class="muted">${esc(c.detail || '—')}</td></tr>`), 3, '无检查项');
  fill({ health: failed.length ? '异常：' + failed.join('、') : '正常' });
}

function renderStatus() {
  const data = state.status;
  const query = lists.relay.query.trim().toLowerCase();
  const counts = {
    uptime: duration(data.uptimeSeconds), pairs: data.pairs, bindings: data.bindings,
    hosts: data.hostsUdp.length + data.hostsTcp.length,
    forwarders: data.forwardersUdp.concat(data.forwardersTcp).filter(f => f.healthy && !f.draining).length,
  };
  for (const kind of ['Udp', 'Tcp']) {
    const hosts = data['hosts' + kind].filter(h => matches(query, h.id, h.endpoint, h.key));
    const forwarders = data['forwarders' + kind];
    const label = kind.toUpperCase();
    tbody('hosts' + kind, hosts.map(hostRow), 6, query ? `没有匹配的 ${label} 主机` : `暂无 ${label} 主机`);
    tbody('forwarders' + kind, forwarders.map(forwarderRow), 6, `暂无 ${label} 转发服务`);
    counts['hosts' + kind] = hosts.length;
    counts['forwarders' + kind] = forwarders.length;
  }
  counts.relaySummary = `${counts.hostsUdp + counts.hostsTcp} 台主机 · ${counts.forwarders} 个转发服务`;
  $('createUserBtn').hidden = !data.createUsers;
  $('importBtn').hidden = !data.createUsers;
  updateCreateSubmit();
  if (!data.createUsers && state.modalUser && $('resetPassword')) openUserModal(state.modalUser);
  $$('[data-sessions]').forEach(el => { el.hidden = !sessionsOn(); });
  $$('[data-enterprise]').forEach(el => { el.hidden = !enterpriseOn(); });
  $('joinOriginHint').hidden = !enterpriseOn() || !!data.publicOrigin;
  renderHealth(data.health);
  fill(counts);
  $$('[data-account]').forEach(el => { el.hidden = (el.dataset.account === 'off') === accountsOn(); });
  if (accountsOn()) renderStats();
}

const byEmail = (a, b) => a.user.email.localeCompare(b.user.email);
const sorts = {
  created: (a, b) => b.user.created_at - a.user.created_at,
  email: byEmail,
  plan: (a, b) => a.user.plan.localeCompare(b.user.plan) || byEmail(a, b),
  devices: (a, b) => b.devices.length - a.devices.length || byEmail(a, b),
};

function accountsView() {
  const snapshot = state.accounts || EMPTY, devices = groupBy(snapshot.devices);
  const { plan, status, sort } = lists.account, query = lists.account.query.trim().toLowerCase();
  return snapshot.users.map(user => ({
    user, devices: devices.get(user.id) || [],
  })).filter(({ user, devices }) =>
    (!plan || user.plan === plan) && (!status || user.status === status) &&
    (matches(query, user.email, user.id, user.username, user.phone, user.role, roleLabel(user.role)) || devices.some(d => matches(query, d.device_id, d.name)))
  ).sort(sorts[sort] || sorts.created);
}

function deviceCell(devices) {
  if (!devices.length) return '<span class="muted">无设备</span>';
  const online = devices.filter(isOnline).length;
  const lines = devices.slice(0, 2).map(d => `<span class="mono">${esc(d.device_id)}</span> ${esc(d.name || '')}`);
  return `${pill(`${online}/${devices.length} 在线`, online ? 'online' : 'offline')}
    <span class="sub">${lines.join('<br>')}${devices.length > 2 ? '<br>…' : ''}</span>`;
}

const roleLabel = role => role === 'admin' ? '管理员 / Admin' : role === 'member' ? '成员 / Member' : '—';
const planPill = user => pill(user.plan, user.plan === 'pro' ? 'account' : '');
const statusPill = active => pill(active ? '正常' : '停用', active ? 'ok' : 'bad');

function renderAccounts() {
  if (!accountsOn()) return;
  const all = accountsView();
  const page = pager('account', all);
  tbody('accountRows', page.items.map(({ user, devices }) => {
    const active = user.status !== 'disabled';
    return `<tr><td>${esc(user.email)} ${pill(roleLabel(user.role))}
      <span class="sub">${esc([user.username, user.phone].filter(Boolean).join(' · '))}</span><span class="sub mono">${esc(user.id)}</span></td>
      <td>${planPill(user)}</td><td>${statusPill(active)}</td>
      <td>${deviceCell(devices)}</td>
      <td class="actions">${button('详情', { action: 'user-detail', id: user.id })}
        ${button(active ? '停用' : '启用', { action: 'user-status', id: user.id, status: active ? 'disabled' : 'active' })}</td></tr>`;
  }), 5, (state.accounts || EMPTY).users.length ? '没有匹配的账号' : '暂无账号');
  fill({ accountSummary: all.length ? `显示 ${page.start + 1}–${page.end} / ${all.length} 个账号` : '共 0 个账号' });
  renderStats();
}

function renderJoinLinks() {
  const links = state.joinLinks || [];
  const names = new Map((state.orgs || []).map(org => [org.id, org.name]));
  const expired = link => link.expires * 1000 <= Date.now();
  tbody('joinRows', links.map(link => `<tr><td>${esc(link.name || '—')}</td>
    <td>${esc(names.get(link.organization) || link.organization)}</td>
    <td>${link.uses} / ${link.maxUses}</td>
    <td class="muted">${fmtTime(link.expires)}</td>
    <td>${link.revoked ? pill('已撤销', 'bad') : expired(link) ? pill('已过期', 'warn') : pill('有效', 'ok')}</td>
    <td class="actions">${link.revoked ? '' : button('撤销',
      { action: 'join-revoke', org: link.organization, id: link.id, busy: 'join-' + link.id }, 'danger')}</td></tr>`),
  6, '还没有签发过注册链接');
  fill({ joinLinks: links.filter(link => !link.revoked && !expired(link)).length });
}

const auditKinds = {
  login_ok: ['登录成功', 'ok'], login_fail: ['登录失败', 'bad'], login_blocked: ['登录封禁', 'bad'],
  join_claim: ['注册链接登记', 'account'], device_delete: ['设备删除', 'warn'], admin: ['管理员操作', 'warn'],
};

function renderAudit() {
  const all = state.audit, { kind } = lists.audit, query = lists.audit.query.trim().toLowerCase();
  const events = all.filter(e => (!kind || e.kind === kind) && matches(query, e.actor, e.detail, e.remote, e.kind));
  tbody('auditRows', pager('audit', events).items.map(e => {
    const [label, cls] = auditKinds[e.kind] || [e.kind, ''];
    return `<tr><td class="muted">${esc(fmtTime(e.time))}</td><td>${pill(label, cls)}</td>
      <td>${esc(e.actor)}</td><td>${esc(e.detail)}</td><td class="mono">${esc(e.remote)}</td></tr>`;
  }), 5, all.length ? '没有匹配的事件' : '暂无事件');
  fill({ auditSummary: events.length === all.length ? `最近 ${all.length} 条事件` : `${events.length} / ${all.length} 条事件` });
}

// ------------------------------------------------------------------ modal

const canEditLocal = account => !!(state.status?.createUsers && account && !account.oidc);

function openUserModal(userId) {
  const snapshot = state.accounts || EMPTY;
  const user = snapshot.users.find(u => u.id === userId);
  if (!user) return toast('账号已不存在', true);
  state.modalUser = userId;
  const devices = snapshot.devices.filter(d => d.user_id === userId);
  const active = user.status !== 'disabled';
  const busyKey = esc('password-' + user.id);
  const section = (title, items, head, row, empty) => `<h3>${title} <span class="count">${items.length}</span></h3>${
    items.length ? table(head, items.map(row).join('')) : `<p class="muted">${empty}</p>`}`;

  $('modalTitle').textContent = user.email;
  $('modalBody').innerHTML = `<dl class="kv">
      <dt>邮箱</dt><dd>${esc(user.email)}</dd><dt>用户 ID</dt><dd class="mono">${esc(user.id)}</dd>
      <dt>用户名 / Username</dt><dd>${esc(user.username || '—')}</dd><dt>手机号 / Phone</dt><dd>${esc(user.phone || '—')}</dd>
      <dt>角色 / Role</dt><dd>${roleLabel(user.role)} ${['admin', 'member'].includes(user.role) ?
        button(user.role === 'admin' ? '设为成员 / Demote' : '设为管理员 / Promote',
          { action: 'user-role', id: user.id, role: user.role === 'admin' ? 'member' : 'admin', busy: 'role' }) : ''}</dd>
      <dt>套餐</dt><dd>${planPill(user)}</dd><dt>状态</dt><dd>${statusPill(active)}</dd>
      <dt>注册时间</dt><dd>${fmtTime(user.created_at)}</dd></dl>
    ${section('设备', devices, ['设备 ID', '名称', '状态', '最近使用', ''], d => `<tr><td class="mono">${esc(d.device_id)}</td>
      <td>${esc(d.name || '—')}</td><td>${pill(isOnline(d) ? '在线' : '离线', isOnline(d) ? 'online' : 'offline')}</td>
      <td class="muted">${fmtTime(d.last_seen)}</td>
      <td class="actions">${button('删除', { action: 'device-delete', id: d.device_id }, 'danger')}</td></tr>`,
      '该账号还没有绑定设备。')}
    ${!canEditLocal(user) ? '<p class="muted">OIDC · 请在身份提供商管理登录凭据 / Manage credentials with your identity provider.</p>' : `
    <h3>本地登录信息 / Local sign-in details</h3>
    <div class="form-row">
      <label class="field"><span>用户名 / Username</span><input id="aliasUsername" autocomplete="off" data-busy="aliases" value="${esc(user.username)}"></label>
      <label class="field"><span>手机号 / Phone (E.164)</span><input id="aliasPhone" type="tel" autocomplete="off" data-busy="aliases" value="${esc(user.phone)}"></label>
      ${button('保存登录信息 / Save', { action: 'user-aliases', id: user.id, busy: 'aliases' })}
    </div>
    <p class="muted">留空删除该项。请先核实手机号归属，变更会撤销该用户的全部会话。 / Leave a field blank to remove it. Verify phone ownership first. Changes revoke all sessions for this user.</p>
    <h3>重置密码</h3>
    <div class="form-row">
      <label class="field"><span>新密码（至少 8 位）</span><input id="resetPassword" type="password" autocomplete="new-password" data-busy="${busyKey}"></label>
      <button class="btn" type="button" data-action="user-password" data-id="${esc(user.id)}" data-busy="${busyKey}">重置密码</button>
    </div>
    <p class="muted">重置后该账号的所有登录会话立即失效。</p>`}`;
  $('modalFooter').innerHTML = ['free', 'pro'].map(plan =>
    button('设为 ' + plan, { action: 'user-plan', id: user.id, plan }, '', user.plan === plan ? ' disabled' : '')
  ).join('') + button(active ? '停用账号' : '启用账号',
    { action: 'user-status', id: user.id, status: active ? 'disabled' : 'active' }, active ? 'danger' : '');
  $('modal').hidden = false;
  document.body.classList.add('modal-open');
  $('modalClose').focus();
}

function canCreateUser() {
  return state.status?.createUsers && !state.busy.has('create-user') && $('createOrg')?.dataset.loaded === 'true';
}

function updateCreateSubmit() {
  const submit = $('createSubmit');
  if (submit) submit.disabled = !canCreateUser();
}

// Account administration also works in mixed mode, independently of join links.
async function loadAccountOrgs(status, select) {
  const session = state, request = Symbol();
  const creating = select?.id === 'createOrg';
  if (creating) {
    delete select.dataset.loaded;
    select.disabled = true;
    updateCreateSubmit();
  }
  status.orgRequest = request;
  status.textContent = '正在读取组织 / Loading organizations…';
  const current = () => session === state && status.isConnected && status.orgRequest === request && !$('shell').hidden;
  try {
    const orgs = await api('/api/orgs');
    if (!current()) return;
    if (select) {
      const value = select.value;
      const options = orgs.map(org => new Option(`${org.name} · ${org.id}`, org.id));
      if (value && !orgs.some(org => org.id === value)) options.push(new Option(value, value));
      const required = creating && orgs.length > 1;
      select.required = required;
      select.replaceChildren(new Option(required ? '请选择组织 / Select organization' : '未指定 / Unspecified', ''), ...options);
      select.value = value;
      if (creating) {
        select.dataset.loaded = 'true';
        select.disabled = false;
        updateCreateSubmit();
      }
      status.textContent = orgs.length ? '' : '暂无组织 / No organizations';
    } else {
      status.replaceChildren();
      if (!orgs.length) status.textContent = '暂无组织 / No organizations';
      for (const org of orgs) {
        const label = document.createElement('label'), input = document.createElement('input');
        label.className = 'field';
        label.textContent = org.name;
        input.className = 'mono';
        input.readOnly = true;
        input.value = org.id;
        input.addEventListener('focus', () => input.select());
        input.addEventListener('click', () => input.select());
        label.append(input);
        status.append(label);
      }
    }
  } catch (error) {
    if (!current() || error.silent) return;
    status.textContent = '读取组织失败 / Could not load organizations ';
    const retry = document.createElement('button');
    retry.type = 'button';
    retry.className = 'btn small';
    retry.textContent = '重试 / Retry';
    retry.addEventListener('click', () => loadAccountOrgs(status, select));
    status.append(retry);
  }
}

function openCreateUserModal() {
  state.modalUser = null;
  $('modalTitle').textContent = '添加账号';
  $('modalBody').innerHTML = `
    <label class="field"><span>邮箱</span><input id="createEmail" type="email" autocomplete="off" data-busy="create-user"></label>
    <label class="field"><span>用户名（可选） / Username (optional)</span><input id="createUsername" autocomplete="off" data-busy="create-user"></label>
    <label class="field"><span>手机号（可选） / Phone (E.164)</span><input id="createPhone" type="tel" placeholder="+14155550123" autocomplete="off" data-busy="create-user"></label>
    <label class="field"><span>初始密码（至少 8 位）</span><input id="createPassword" type="password" minlength="8" autocomplete="new-password" data-busy="create-user"></label>
    <label class="field"><span>角色</span><select id="createRole" data-busy="create-user"><option value="member">成员</option><option value="admin">管理员</option></select></label>
    <label class="field"><span>组织 / Organization · Name + ID</span><select id="createOrg" data-busy="create-user"><option value="">未指定 / Unspecified</option></select></label>
    <p id="createOrgStatus" class="muted" role="status"></p>
    <p class="muted">多组织时请选择组织。仅有一个时自动加入，无组织时自动创建并授予管理员角色。 / Choose among multiple organizations. A sole organization is used automatically. If none exist, the new user becomes admin of a new organization.</p>`;
  $('modalFooter').innerHTML = button('创建账号', { action: 'user-create-submit' }, 'primary', ' id="createSubmit" disabled');
  loadAccountOrgs($('createOrgStatus'), $('createOrg'));
  $('modal').hidden = false;
  document.body.classList.add('modal-open');
  $('createEmail').focus();
}

function closeModal() {
  $('modal').hidden = true;
  $('modalBody').innerHTML = $('modalFooter').innerHTML = '';
  state.modalUser = null;
  document.body.classList.remove('modal-open');
}

// ----------------------------------------------------------------- actions

async function reloadAccountViews() {
  await loadAccounts();
  await loadStats();
  if (state.modalUser) openUserModal(state.modalUser);
}

async function act({ ask, path, method = 'POST', body, ok, busy, after = reloadAccountViews }) {
  if ((ask && !confirm(ask)) || state.busy.has(busy)) return;
  setBusy(busy, true);
  try {
    await api(path, { method, body: body && JSON.stringify(body) });
    toast(ok);
    await after();
  } catch (error) {
    if (!error.silent) toast(error.message, true);
  } finally {
    setBusy(busy, false);
  }
}

const authForm = $('authForm');
const methods = ['usernamePassword', 'emailPassword', 'phonePassword', 'emailCode', 'smsCode'];
const deliveryKeys = ['smtpHost', 'smtpUser', 'smtpFrom', 'smsUrl'];
const validPhone = phone => !phone || /^\+[1-9]\d{1,14}$/.test(phone);
const post = (path, data) => api(path, { method: 'POST', body: JSON.stringify(data) });

function clearAuth() {
  state.authMode = null;
  state.authMethods = null;
  authForm.reset();
  $('authOrgStatus').orgRequest = null;
  authForm.elements.orgId.replaceChildren(new Option('未指定 / Unspecified', ''));
  authForm.hidden = true;
  $('inviteResult').textContent = $('authStatus').textContent = '';
}

async function loadAuth() {
  const session = state;
  setBusy('auth', true);
  $('authStatus').textContent = '读取中 / Loading…';
  try {
    const data = await api('/api/auth-settings');
    if (session !== state || $('shell').hidden) return;
    clearAuth();
    const fields = authForm.elements;
    for (const option of fields.mode.options) option.disabled = option.value !== 'local' && !data.oidcConfigured;
    $('oidcState').textContent = data.oidcConfigured ? 'OIDC 已配置 / Configured' : 'OIDC 未配置，仅可使用本地模式 / Not configured. Local only.';
    for (const name of ['mode', 'registration', 'domains']) fields[name].value = data[name] ?? '';
    if (data.orgId) fields.orgId.add(new Option(data.orgId, data.orgId, false, true));
    loadAccountOrgs($('authOrgStatus'), fields.orgId);
    for (const name of methods) fields[name].checked = data[name];
    for (const name of deliveryKeys) fields[name].value = data.delivery[name] ?? '';
    fields.smtpPort.value = data.delivery.smtpPort || 587;
    for (const name of ['emailReady', 'smsReady']) $(name).textContent = data.delivery[name] ? '已配置 / Ready' : '未就绪 / Not ready';
    state.authMode = data.mode;
    state.authMethods = Object.fromEntries(methods.map(name => [name, fields[name].checked]));
    authForm.hidden = false;
  } catch (error) {
    if (!error.silent && session === state) $('authStatus').textContent = '读取失败 / Load failed · ' + error.message;
  } finally {
    if (session === state) setBusy('auth', false);
  }
}

authForm.addEventListener('submit', async event => {
  event.preventDefault();
  if (!state.authMode || state.busy.has('auth')) return;
  const fields = authForm.elements;
  const { mode, registration, domains, orgId, smtpPassword, smsToken } = fields;
  if (mode.selectedOptions[0]?.disabled || !mode.value) return toast('请先配置 OIDC / Configure OIDC first', true);
  const modeChange = mode.value !== state.authMode;
  const revoke = modeChange || methods.some(name => fields[name].checked !== state.authMethods[name]);
  const warning = revoke
    ? '更改模式或登录开关将撤销全部账号会话及租约，并清空待完成的登录。确认保存？\nChanging sign-in settings revokes all account sessions and leases and clears pending sign-ins. Save?'
    : '保存将清空待完成的登录。确认保存？\nSaving clears pending sign-ins. Save?';
  if (!confirm((modeChange ? `${state.authMode} → ${mode.value}\n` : '') + warning)) return;
  const delivery = { smtpPort: Number(fields.smtpPort.value), smtpPassword: smtpPassword.value, smsToken: smsToken.value };
  for (const name of deliveryKeys) delivery[name] = fields[name].value.trim();
  const data = { mode: mode.value, registration: registration.value, domains: domains.value.trim(), orgId: orgId.value.trim(), delivery };
  for (const name of methods) data[name] = fields[name].checked;
  const session = state;
  setBusy('auth', true);
  smtpPassword.value = smsToken.value = '';
  try {
    await post('/api/auth-settings', data);
    if (session !== state || $('shell').hidden) return;
    toast('设置已保存 / Settings saved');
    clearAuth();
    await Promise.all([loadAuth(), loadStatus()]);
  } catch (error) {
    if (!error.silent) toast('保存失败，请检查配置并重新输入密钥 / Save failed. Check settings and re-enter secrets.', true);
  } finally {
    if (session === state) setBusy('auth', false);
  }
});

async function generateInvite() {
  const session = state, orgId = authForm.elements.orgId.value.trim();
  $('inviteResult').textContent = '';
  setBusy('invite', true);
  try {
    const { code, expiresIn } = await post('/api/auth-invites', { orgId });
    if (session === state && state.tab === 'auth' && !$('shell').hidden) $('inviteResult').textContent = `${orgId} · ${code} · 有效期 / Valid for ${expiresIn} s`;
  } catch (error) {
    if (!error.silent) toast(error.message, true);
  } finally {
    if (session === state) setBusy('invite', false);
  }
}

function openImport() {
  state.modalUser = null;
  $('modalTitle').textContent = '批量导入 / Import users';
  $('modalBody').innerHTML = `<p>从表格粘贴 1–100 行，无表头，每行一个账号，六列以 Tab 分隔。 / Paste 1–100 rows with six tab-separated columns per row, no header.</p>
    <p>每批 1–100 条，UTF-8 编码的 JSON 请求体不得超过 64 KiB。 / Import 1–100 accounts per batch. The UTF-8 JSON request body must not exceed 64 KiB.</p>
    <p class="mono">email → username → phone → password → role → orgId</p>
    <p>用户名和手机号可留空并保留分隔符。密码至少 8 位。 / Keep empty columns for optional username and phone. Password ≥ 8 characters.</p>
    <p>phone: E.164 (+14155550123) · role: member / admin</p>
    <label class="field"><span>粘贴后确认数量，不显示密码 / Paste to confirm count. Passwords stay hidden.</span>
      <input id="importPaste" type="password" autocomplete="off" placeholder="Ctrl + V / ⌘ + V"></label>
    <p id="importStatus" role="status"></p>
    <details><summary>可用组织 · 点击选中 ID 后复制 / Organizations · Select an ID to copy</summary>
      <div id="importOrgs" class="org-list"></div></details>`;
  loadAccountOrgs($('importOrgs'));
  $('modalFooter').innerHTML = '';
  $('modal').hidden = false;
  document.body.classList.add('modal-open');
  $('importPaste').addEventListener('paste', importUsers);
  $('importPaste').addEventListener('beforeinput', event => event.preventDefault());
  $('importPaste').focus();
}

async function importUsers(event) {
  event.preventDefault();
  if (state.busy.has('import')) return;
  const result = $('importStatus'), users = [];
  const rows = event.clipboardData.getData('text/plain').split(/\r\n?|\n/);
  const count = rows.filter(row => row.trim()).length;
  if (!count || count > 100) {
    result.textContent = '每次仅可导入 1–100 行 / Import 1–100 rows at a time';
    return;
  }
  for (const [index, row] of rows.entries()) {
    if (!row.trim()) continue;
    const parts = row.split('\t');
    const [email, username, phone, password, role, orgId] = parts.map((field, i) => i === 3 ? field : field.trim());
    if (parts.length !== 6 || !email || !validPhone(phone) || password.length < 8 || !['member', 'admin'].includes(role) || !orgId) {
      result.textContent = `第 ${index + 1} 行格式错误 / Invalid row ${index + 1}`;
      return;
    }
    users.push({ email, username, phone, password, role, orgId });
  }
  const body = JSON.stringify({ users });
  if (new TextEncoder().encode(body).byteLength > 64 * 1024) {
    result.textContent = '导入数据超过 64 KiB，请拆分后分批导入。 / Request exceeds 64 KiB. Split the data into smaller batches.';
    return;
  }
  const admins = users.filter(u => u.role === 'admin').length;
  if (!confirm(`导入 ${users.length} 个账号，含 ${admins} 位管理员？ / Import ${users.length} users including ${admins} admins?`)) return;
  setBusy('import', true);
  result.textContent = '导入中 / Importing…';
  try {
    const { created } = await api('/api/auth-import', { method: 'POST', body });
    if (result.isConnected) closeModal();
    toast(`已创建 / Created ${created}`);
    await reloadAccountViews();
  } catch (error) {
    if (!error.silent) {
      const row = error.message.match(/(?:row\s*|第\s*)(\d+)/i)?.[1];
      result.textContent = '导入失败 / Import failed · ' + (row && Number(row) <= users.length ? `行 / Row ${Number(row)}` :
        `请检查重复账号、组织和字段 / Check duplicates, organizations and fields (${error.status || 'network'})`);
    }
  } finally {
    setBusy('import', false);
  }
}

const user = id => '/v1/admin/users/' + enc(id);
const actions = {
  'auth-load': loadAuth,
  'auth-invite': generateInvite,
  'import-users': openImport,
  'user-aliases': d => {
    const account = state.accounts.users.find(u => u.id === d.id);
    if (!canEditLocal(account) || state.modalUser !== d.id) return;
    const editor = $('aliasUsername');
    const username = editor.value.trim(), phone = $('aliasPhone').value.trim();
    if (!validPhone(phone)) return toast('请输入国际手机号 / Use E.164 (+14155550123)', true);
    if (username === (account.username || '') && phone === (account.phone || '')) return toast('没有变更 / No changes');
    const removed = [!username && account.username && '用户名 / Username', !phone && account.phone && '手机号 / Phone'].filter(Boolean);
    const removal = removed.length ? `删除 / Remove ${removed.join(', ')}\n` : '';
    act({ ask: removal + '请核实手机号归属。保存会撤销此用户的全部会话。继续？\nVerify phone ownership. Saving revokes all sessions for this user. Continue?',
      path: '/api/auth-aliases', body: { userId: d.id, username, phone }, busy: 'aliases', ok: '登录信息已更新 / Sign-in details updated',
      after: async () => {
        if (await loadAccounts() && editor.isConnected) openUserModal(d.id);
      } });
  },
  'user-role': d => act({ ask: `确认更改角色？ / Change role to ${roleLabel(d.role)}?`, path: user(d.id) + '/role',
    body: { value: d.role }, busy: 'role', ok: '角色已更新 / Role updated' }),
  'forget-id': d => act({ ask: `解除设备 ${d.id} 的身份绑定？主机下次注册时会重新绑定当前公钥。`,
    path: '/api/forget-id', body: { id: d.id }, ok: '已解除 ' + d.id, after: () => loadStatus(true) }),
  'forwarder-drain': d => act({ ask: `排空转发服务 ${d.endpoint}？现有会话继续转发，新连接不再分配到该节点。`,
    path: '/api/forwarders/drain', body: { endpoint: d.endpoint, draining: true }, ok: '已排空 ' + d.endpoint,
    busy: d.busy, after: () => loadStatus(true) }),
  'forwarder-enable': d => act({ path: '/api/forwarders/drain', body: { endpoint: d.endpoint, draining: false },
    ok: '已启用 ' + d.endpoint, busy: d.busy, after: () => loadStatus(true) }),
  'session-revoke': d => act({ ask: '撤销该会话？租约不再续期，主机最迟 30 秒内断开。',
    path: '/api/sessions/revoke', body: { id: d.id }, ok: '会话已撤销', busy: d.busy, after: loadSessions }),
  'user-detail': d => openUserModal(d.id),
  'create-user': () => openCreateUserModal(),
  'user-create-submit': () => {
    if (!canCreateUser()) return;
    const email = $('createEmail'), password = $('createPassword');
    if (!email.value.trim()) {
      toast('请输入邮箱', true);
      return email.focus();
    }
    if (password.value.length < 8) {
      toast('密码至少 8 位', true);
      return password.focus();
    }
    const phone = $('createPhone').value.trim(), username = $('createUsername').value.trim();
    if (!validPhone(phone)) return toast('请输入国际手机号 / Use E.164 (+14155550123)', true);
    const org = $('createOrg');
    if (!org.reportValidity() || (org.required && !org.value)) return;
    act({ path: '/v1/admin/users', body: { email: email.value.trim(), username, phone, password: password.value, role: $('createRole').value, org: org.value },
      ok: '账号已创建', busy: 'create-user', after: async () => { if (org.isConnected) closeModal(); await reloadAccountViews(); } });
  },
  'user-plan': d => act({ path: user(d.id) + '/plan', body: { plan: d.plan }, ok: '套餐已更新为 ' + d.plan, busy: 'user' }),
  'user-status': d => {
    const text = d.status === 'disabled' ? '停用' : '启用';
    act({ ask: text + '该账号？', path: user(d.id) + '/status', body: { status: d.status }, ok: '账号已' + text });
  },
  'user-password': d => {
    if (state.modalUser !== d.id || !canEditLocal(state.accounts?.users.find(u => u.id === d.id))) return;
    const input = $('resetPassword');
    if (input.value.length < 8) {
      toast('密码至少 8 位', true);
      return input.focus();
    }
    act({ path: user(d.id) + '/password', body: { password: input.value }, ok: '密码已重置，现有会话已失效',
      busy: 'password-' + d.id, after: () => { input.value = ''; } });
  },
  'device-delete': d => act({ ask: `删除设备 ${d.id}？设备证书会立即失效。`,
    path: '/v1/admin/devices/' + enc(d.id), method: 'DELETE', ok: '设备已删除' }),
  'join-create': async () => {
    const org = $('joinOrg').value;
    if (!org) return toast('请先选择组织', true);
    setBusy('join-create', true);
    try {
      const created = await api('/api/join-links', { method: 'POST', body: JSON.stringify({
        org, name: $('joinName').value, max_uses: Number($('joinUses').value) || 1,
        expires_in: (Number($('joinDays').value) || 7) * 86400,
      }) });
      $('joinResult').textContent = created.url;
      $('joinResult').hidden = false;
      toast('注册链接已生成');
      await loadJoinLinks();
    } catch (error) {
      if (!error.silent) toast(error.message, true);
    } finally {
      setBusy('join-create', false);
    }
  },
  'join-revoke': d => act({ ask: '撤销该注册链接？已经用它登记的电脑不受影响。', path: '/api/join-links/revoke',
    body: { org: d.org, id: d.id }, ok: '链接已撤销', busy: d.busy, after: loadJoinLinks }),
};

// ------------------------------------------------------------------- boot

const renderers = { relay: () => { if (state.status) renderStatus(); if (state.sessions) renderSessions(); }, account: renderAccounts, audit: () => state.audit && renderAudit() };

$('loginForm').addEventListener('submit', event => {
  event.preventDefault();
  const key = $('adminKey').value.trim();
  persistKey(key, $('rememberKey').checked);
  connect(key, false);
});
const updateCapsHint = event => {
  $('capsHint').hidden = !(event.getModifierState && event.getModifierState('CapsLock'));
};
$('adminKey').addEventListener('keydown', updateCapsHint);
$('adminKey').addEventListener('keyup', updateCapsHint);
$('adminKey').addEventListener('blur', () => { $('capsHint').hidden = true; });
$('logoutBtn').addEventListener('click', logout);
$('joinOrg').addEventListener('change', () => { if (state.tab === 'join') loadJoinLinks(); });
$('refreshBtn').addEventListener('click', async ({ currentTarget: btn }) => {
  btn.disabled = true;
  $('refreshLabel').textContent = '刷新中…';
  try {
    await refreshAll();
    toast('已刷新');
  } finally {
    btn.disabled = false;
    $('refreshLabel').textContent = '刷新';
  }
});
document.addEventListener('input', event => {
  const [name, field] = (event.target.dataset.filter || '').split('.');
  if (!field) return;
  lists[name][field] = event.target.value;
  lists[name].page = 0;
  renderers[name]();
});
document.addEventListener('click', event => {
  const target = event.target.closest('[data-close], [data-tab], [data-dir], [data-action]');
  if (!target) return;
  const data = target.dataset;
  if ('close' in data) return closeModal();
  if (data.tab) return setTab(data.tab);
  if (data.dir) {
    const name = target.closest('[data-pager]').dataset.pager;
    lists[name].page += Number(data.dir);
    return renderers[name]();
  }
  if (actions[data.action]) actions[data.action](data);
});
document.addEventListener('keydown', event => { if (event.key === 'Escape') closeModal(); });

const saved = storedKey();
if (saved) {
  $('adminKey').value = saved;
  try { $('rememberKey').checked = !!localStorage.getItem(LOCAL_KEY); } catch (_) {}
  connect(saved, true);
} else {
  $('adminKey').focus();
}
