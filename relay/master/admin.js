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
  orgs: null, joinLinks: null, modalUser: null, onlineIds: new Set(), busy: new Set(), timer: null, tick: 0,
  trends: null, trendDays: 30, socket: null, socketTimer: null, reconnectDelay: 1000, live: false, connected: false });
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
  clearPlanView();
  stopRefresh();
  stopLive();
  clearAuth();
  closeModal();
  $('login').hidden = false;
  $('shell').hidden = true;
  $('loginError').textContent = message || '';
  updateConnectionState(false);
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
    startLive();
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
  stopLive();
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
  if (name === 'plans') loadPlanView();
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
  if (name === 'trends') loadTrends();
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
  if (!silent || !ok) state.connected = ok;
  updateConnectionState(ok);
  return ok;
}

const loadStats = () => accountsOn() &&
  load('/v1/admin/stats', stats => { state.stats = stats; renderStats(); }, { prefix: '读取账号统计失败：' });
const loadAccounts = () => accountsOn() &&
  load('/v1/admin/users', accounts => { state.accounts = accounts; renderAccounts(); updatePlanCounts(); },
    { rows: 'accountRows', prefix: '读取账号失败：' });
const sessionsOn = () => !!(state.status && state.status.enterpriseSessions);
const loadSessions = () => sessionsOn() &&
  load('/api/sessions', data => { state.sessions = data.sessions || []; renderSessions(); }, { rows: 'sessionRows' });
const loadAudit = () =>
  load('/api/audit?limit=500', data => { state.audit = combinePlanAudit(data.events || []); renderAudit(); }, { rows: 'auditRows' });

function combinePlanAudit(events) {
  const combined = [], batches = new Map();
  for (const event of events) {
    let info;
    if (event.kind === 'plan') {
      try { info = JSON.parse(event.detail); } catch { /* Older plain-text events. */ }
    }
    if (!info?.operation || !info.parts || typeof info.fragment !== 'string') {
      combined.push(event);
      continue;
    }
    if (!batches.has(info.operation)) {
      const row = { ...event };
      batches.set(info.operation, { row, parts: info.parts, fragments: new Map() });
      combined.push(row);
    }
    batches.get(info.operation).fragments.set(info.part, info.fragment);
  }
  for (const [operation, { row, parts, fragments }] of batches) {
    const text = [...fragments].sort(([a], [b]) => a - b).map(([, value]) => value).join('');
    row.detail = fragments.size === parts ? text : `操作 ${operation}：当前记录仅含 ${fragments.size}/${parts} 段。${text}`;
  }
  return combined;
}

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
  if (accountsOn()) await Promise.all([loadStats(), loadAccounts(), loadPlans()]);
  if (state.tab === 'plans') refreshResources();
  if (state.tab === 'relay') await loadSessions();
  if (state.tab === 'audit') await loadAudit();
  if (state.tab === 'trends') await loadTrends();
}

function startRefresh() {
  stopRefresh();
  state.tick = 0;
  state.timer = setInterval(async () => {
    if (document.hidden) return;
    if (state.live) {
      // Audit and status arrive over the admin WebSocket; trends are fetched
      // on demand and while the tab is open.
      if (state.tab === 'trends') await loadTrends();
      return;
    }
    if (!await loadStatus(true)) return;
    if (state.tab === 'relay') await loadSessions();
    if (state.tab === 'plans') refreshResources();
    if (++state.tick % 2) return;
    if (accountsOn() && (state.tab === 'overview' || state.tab === 'accounts')) {
      await loadStats();
      if (!state.modalUser) await loadAccounts();
    }
    if (state.tab === 'audit') await loadAudit();
    if (state.tab === 'trends') await loadTrends();
  }, REFRESH_MS);
}

function stopRefresh() {
  clearInterval(state.timer);
  state.timer = null;
}

function updateConnectionState(ok) {
  const el = $('connState'), live = $('liveState');
  if (!el) return;
  el.textContent = ok === false ? '连接中断' : state.live ? '已连接 · 实时' : '已连接 · 轮询';
  el.classList.toggle('stale', ok === false);
  if (live) live.textContent = state.live ? 'WebSocket' : state.connected ? '5 秒轮询' : '';
}

function encodeSocketKey(key) {
  const bytes = new TextEncoder().encode(key);
  let binary = '';
  for (const byte of bytes) binary += String.fromCharCode(byte);
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '');
}

function stopLive() {
  clearTimeout(state.socketTimer);
  state.socketTimer = null;
  if (state.socket) {
    const socket = state.socket;
    state.socket = null;
    socket.onopen = socket.onmessage = socket.onclose = socket.onerror = null;
    try { socket.close(); } catch (_) { /* already closed */ }
  }
  state.live = false;
  updateConnectionState(state.connected);
}

function startLive() {
  clearTimeout(state.socketTimer);
  state.socketTimer = null;
  if (state.socket || typeof WebSocket === 'undefined' || $('shell').hidden) return;
  const protocols = ['rf-admin'];
  if (state.key) protocols.push('rf-key.' + encodeSocketKey(state.key));
  const url = (location.protocol === 'https:' ? 'wss://' : 'ws://') + location.host + '/api/ws';
  const socket = new WebSocket(url, protocols);
  state.socket = socket;
  socket.onopen = () => {
    if (state.socket !== socket) return;
    state.live = true;
    state.reconnectDelay = 1000;
    updateConnectionState(true);
  };
  socket.onmessage = event => {
    if (state.socket !== socket || typeof event.data !== 'string') return;
    try { handleLive(JSON.parse(event.data)); } catch (_) { /* ignore malformed frame */ }
  };
  socket.onerror = () => { /* onclose schedules fallback */ };
  socket.onclose = () => {
    if (state.socket !== socket) return;
    state.socket = null;
    state.live = false;
    updateConnectionState(state.connected);
    if ($('shell').hidden) return;
    // Fall back to HTTP polling until the push channel comes back.
    loadStatus(true);
    scheduleLiveReconnect();
  };
}

function scheduleLiveReconnect() {
  if ($('shell').hidden) return;
  clearTimeout(state.socketTimer);
  const delay = state.reconnectDelay;
  state.reconnectDelay = Math.min(15000, state.reconnectDelay * 2);
  state.socketTimer = setTimeout(() => {
    if (!$('shell').hidden) startLive();
  }, delay);
}

function applyLiveStatus(status) {
  if (!status) return;
  state.status = status;
  state.onlineIds = new Set((status.hostsUdp || []).concat(status.hostsTcp || []).map(host => host.id));
  state.connected = true;
  renderStatus();
  if (state.tab === 'accounts' && state.accounts) renderAccounts();
  updateConnectionState(true);
}

function mergeAuditEvents(incoming) {
  if (!Array.isArray(incoming) || !incoming.length || !Array.isArray(state.audit)) return;
  const entries = new Map();
  let anon = 0;
  const add = event => {
    const key = event.id != null ? 'id:' + event.id : 'anon:' + (event.time || '') + ':' + (event.kind || '') +
      ':' + (event.actor || '') + ':' + (event.detail || '') + ':' + (anon++);
    entries.set(key, event);
  };
  for (const event of state.audit) add(event);
  for (const event of incoming) add(event);
  state.audit = [...entries.values()].sort((a, b) =>
    (Number(b.id) || 0) - (Number(a.id) || 0) || (Number(b.time) || 0) - (Number(a.time) || 0)).slice(0, 500);
  if (state.tab === 'audit') renderAudit();
}

function handleLive(message) {
  if (!message || typeof message !== 'object') return;
  switch (message.type) {
    case 'hello':
      applyLiveStatus(message.status);
      if (message.stats) { state.stats = message.stats; renderStats(); }
      mergeAuditEvents(message.audit);
      break;
    case 'status':
      applyLiveStatus(message.status);
      break;
    case 'stats':
      if (message.stats) { state.stats = message.stats; renderStats(); }
      break;
    case 'audit':
      mergeAuditEvents(message.events);
      break;
  }
}

async function loadTrends() {
  if ($('shell').hidden) return;
  const select = $('trendDays');
  const days = Number(select?.value) || state.trendDays || 30;
  state.trendDays = days;
  await load('/api/trends?days=' + enc(days), data => { state.trends = data; renderTrends(); },
    { prefix: '读取趋势失败：' });
}

function formatBytes(value) {
  const bytes = Number(value) || 0;
  if (bytes < 1024) return bytes + ' B';
  const units = ['KiB', 'MiB', 'GiB', 'TiB'];
  let scaled = bytes / 1024, unit = 0;
  while (scaled >= 1024 && unit < units.length - 1) { scaled /= 1024; unit++; }
  return scaled.toFixed(scaled >= 100 ? 0 : scaled >= 10 ? 1 : 2) + ' ' + units[unit];
}

function drawTrendChart(target, buckets, series) {
  target.replaceChildren();
  const ns = 'http://www.w3.org/2000/svg';
  const width = 320, height = 150, left = 8, right = 8, top = 8, bottom = 20;
  const max = Math.max(1, ...series.flatMap(s => buckets.map(b => Number(b[s.key]) || 0)));
  const svg = document.createElementNS(ns, 'svg');
  svg.setAttribute('viewBox', `0 0 ${width} ${height}`);
  svg.setAttribute('preserveAspectRatio', 'none');
  for (let i = 0; i <= 3; i++) {
    const y = top + (height - top - bottom) * i / 3;
    const line = document.createElementNS(ns, 'line');
    line.setAttribute('x1', left); line.setAttribute('x2', width - right);
    line.setAttribute('y1', y); line.setAttribute('y2', y);
    line.setAttribute('class', 'grid-line');
    svg.append(line);
    const label = document.createElementNS(ns, 'text');
    label.setAttribute('x', left); label.setAttribute('y', Math.max(9, y - 2));
    label.setAttribute('class', 'axis');
    label.textContent = series.length === 1 ? formatBytes(Math.round(max * (3 - i) / 3)) : String(Math.round(max * (3 - i) / 3));
    svg.append(label);
  }
  const count = Math.max(1, buckets.length - 1);
  series.forEach((item, index) => {
    const points = buckets.map((bucket, i) => {
      const value = Number(bucket[item.key]) || 0;
      const x = left + (width - left - right) * (buckets.length <= 1 ? 0 : i / count);
      const y = top + (height - top - bottom) * (1 - value / max);
      return `${x.toFixed(1)},${y.toFixed(1)}`;
    }).join(' ');
    const polyline = document.createElementNS(ns, 'polyline');
    polyline.setAttribute('points', buckets.length <= 1 ? `${left},${height - bottom} ${width - right},${height - bottom}` : points);
    polyline.setAttribute('class', 'series series-' + 'abcd'[index % 4]);
    svg.append(polyline);
  });
  if (buckets.length) {
    const first = document.createElementNS(ns, 'text'), last = document.createElementNS(ns, 'text');
    first.setAttribute('x', left); first.setAttribute('y', height - 4); first.setAttribute('class', 'axis');
    last.setAttribute('x', width - right); last.setAttribute('y', height - 4);
    last.setAttribute('text-anchor', 'end'); last.setAttribute('class', 'axis');
    first.textContent = buckets[0].date; last.textContent = buckets[buckets.length - 1].date;
    svg.append(first, last);
  }
  target.append(svg);
  const legend = document.createElement('div');
  legend.className = 'trend-legend';
  series.forEach((item, index) => {
    const span = document.createElement('span');
    span.className = 'abcd'[index % 4];
    span.textContent = item.label;
    legend.append(span);
  });
  target.append(legend);
}

function renderTrends() {
  const trends = state.trends;
  if (!trends) return;
  const buckets = trends.buckets || [];
  const last = buckets[buckets.length - 1] || {};
  const sumKey = key => buckets.reduce((sum, bucket) => sum + (Number(bucket[key]) || 0), 0);
  fill({
    trendUsers: last.users ?? 0,
    trendDevices: last.devices ?? 0,
    trendRelay: formatBytes(sumKey('relayBytes')),
    trendFile: formatBytes(sumKey('fileBytes')),
    trendFailures: sumKey('failedLogins'),
    trendSummary: `${trends.days} 天 · UTC · ${buckets[0]?.date || '—'} 至 ${last.date || '—'}`,
  });
  drawTrendChart($('trendAccounts'), buckets, [
    { key: 'users', label: '账号总数' },
    { key: 'devices', label: '设备总数' },
  ]);
  drawTrendChart($('trendBandwidth'), buckets, [
    { key: 'relayBytes', label: '中继流量' },
    { key: 'fileBytes', label: '文件流量' },
  ]);
  drawTrendChart($('trendLogins'), buckets, [
    { key: 'failedLogins', label: '登录失败' },
    { key: 'blockedLogins', label: '登录封禁' },
  ]);
  const rows = [...buckets].reverse();
  $('trendTable').innerHTML = table(['日期', '新增账号', '账号总数', '新增设备', '设备总数', '中继流量', '文件流量',
    '登录失败', '登录封禁'], rows.map(row => `<tr><td>${esc(row.date)}</td>
      <td>${esc(row.newUsers)}</td><td>${esc(row.users)}</td>
      <td>${esc(row.newDevices)}</td><td>${esc(row.devices)}</td>
      <td title="${esc(row.relayBytes)} 字节">${esc(formatBytes(row.relayBytes))}</td>
      <td title="${esc(row.fileBytes)} 字节">${esc(formatBytes(row.fileBytes))}</td>
      <td>${esc(row.failedLogins)}</td><td>${esc(row.blockedLogins)}</td></tr>`).join(''));
  const semantics = trends.semantics || {};
  const labels = { users: '账号', devices: '设备', relayBytes: '中继流量', fileBytes: '文件流量',
    failedLogins: '登录失败', blockedLogins: '登录封禁' };
  $('trendSemantics').textContent = Object.entries(semantics).map(([key, text]) =>
    `${labels[key] || key}：${text}`).join('  ');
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
    <td>${host.account && accountsOn() ? button('查看签名策略', { action: 'host-policy', id: host.id }) : '不适用'}</td>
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
const planPill = user => pill(state.catalog?.plans.find(p => p.id === user.plan)?.name || user.plan, 'account');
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
  plan: ['套餐变更', 'account'],
  login_ok: ['登录成功', 'ok'], login_fail: ['登录失败', 'bad'], login_blocked: ['登录封禁', 'bad'],
  join_claim: ['注册链接登记', 'account'], device_delete: ['设备删除', 'warn'], admin: ['管理员操作', 'warn'],
};

function renderAudit() {
  const all = state.audit, { kind } = lists.audit, query = lists.audit.query.trim().toLowerCase();
  const events = all.filter(e => (!kind || e.kind === kind) && matches(query, e.actor, e.detail, e.remote, e.kind));
  tbody('auditRows', pager('audit', events).items.map(e => {
    const [label, cls] = auditKinds[e.kind] || [e.kind, ''];
    return `<tr><td class="muted">${esc(fmtTime(e.time))}</td><td>${pill(label, cls)}</td>
      <td>${esc(e.actor)}</td><td>${e.kind === 'plan' ? `<details><summary>${esc(e.detail.slice(0, 110))}</summary><pre>${esc(e.detail)}</pre></details>` : esc(e.detail)}</td><td class="mono">${esc(e.remote)}</td></tr>`;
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
  $('modalFooter').innerHTML = button('管理套餐与权益', { action: 'user-plan', id: user.id }) + button(active ? '停用账号' : '启用账号',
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
  const auth = select?.id === 'authOrg';
  if (creating) {
    delete select.dataset.loaded;
    select.disabled = true;
    updateCreateSubmit();
  }
  status.orgRequest = request;
  status.textContent = creating ? '正在读取组织 / Loading organizations…' : '正在读取组织…';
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
      const placeholder = required ? '请选择组织 / Select organization' : '未指定 / Unspecified';
      select.replaceChildren(new Option(auth ? '未指定' : placeholder, ''), ...options);
      select.value = value;
      if (creating) {
        select.dataset.loaded = 'true';
        select.disabled = false;
        updateCreateSubmit();
      }
      status.textContent = orgs.length ? '' : (auth ? '暂无组织' : '暂无组织 / No organizations');
    } else {
      status.replaceChildren();
      if (!orgs.length) status.textContent = '暂无组织';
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
    status.textContent = creating ? '读取组织失败 / Could not load organizations ' : '读取组织失败 ';
    const retry = document.createElement('button');
    retry.type = 'button';
    retry.className = 'btn small';
    retry.textContent = creating ? '重试 / Retry' : '重试';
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
  authForm.elements.orgId.replaceChildren(new Option('未指定', ''));
  authForm.hidden = true;
  $('inviteResult').textContent = $('authStatus').textContent = '';
}

async function loadAuth() {
  const session = state;
  setBusy('auth', true);
  $('authStatus').textContent = '读取中…';
  try {
    const data = await api('/api/auth-settings');
    if (session !== state || $('shell').hidden) return;
    clearAuth();
    const fields = authForm.elements;
    for (const option of fields.mode.options) option.disabled = option.value !== 'local' && !data.oidcConfigured;
    $('oidcState').textContent = data.oidcConfigured ? 'OIDC configured' : 'OIDC is not configured. Only local sign-in is available.';
    for (const name of ['mode', 'registration', 'domains']) fields[name].value = data[name] ?? '';
    if (data.orgId) fields.orgId.add(new Option(data.orgId, data.orgId, false, true));
    loadAccountOrgs($('authOrgStatus'), fields.orgId);
    for (const name of methods) fields[name].checked = data[name];
    for (const name of deliveryKeys) fields[name].value = data.delivery[name] ?? '';
    fields.smtpPort.value = data.delivery.smtpPort || 587;
    for (const name of ['emailReady', 'smsReady']) $(name).textContent = data.delivery[name] ? 'Ready' : 'Not ready';
    state.authMode = data.mode;
    state.authMethods = Object.fromEntries(methods.map(name => [name, fields[name].checked]));
    authForm.hidden = false;
  } catch (error) {
    if (!error.silent && session === state) $('authStatus').textContent = '读取失败 · ' + error.message;
  } finally {
    if (session === state) setBusy('auth', false);
  }
}

authForm.addEventListener('submit', async event => {
  event.preventDefault();
  if (!state.authMode || state.busy.has('auth')) return;
  const fields = authForm.elements;
  const { mode, registration, domains, orgId, smtpPassword, smsToken } = fields;
  if (mode.selectedOptions[0]?.disabled || !mode.value) return toast('Configure OIDC first.', true);
  const modeChange = mode.value !== state.authMode;
  const revoke = modeChange || methods.some(name => fields[name].checked !== state.authMethods[name]);
  const warning = revoke
    ? '更改登录模式或登录方式将撤销全部账号会话及租约，并取消所有未完成的登录。确认保存？'
    : '保存将取消所有未完成的登录。确认保存？';
  const modeLabel = value => Array.from(mode.options).find(option => option.value === value)?.text ?? value;
  if (!confirm((modeChange ? `${modeLabel(state.authMode)} → ${modeLabel(mode.value)}\n` : '') + warning)) return;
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
    toast('设置已保存');
    clearAuth();
    await Promise.all([loadAuth(), loadStatus()]);
  } catch (error) {
    if (!error.silent) toast('保存失败，请检查配置并重新输入密钥。', true);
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
    if (session === state && state.tab === 'auth' && !$('shell').hidden) $('inviteResult').textContent = `${orgId} · ${code} · 有效期 ${expiresIn} 秒`;
  } catch (error) {
    if (!error.silent) toast(error.message, true);
  } finally {
    if (session === state) setBusy('invite', false);
  }
}

function openImport() {
  state.modalUser = null;
  $('modalTitle').textContent = '批量导入账号';
  $('modalBody').innerHTML = `<p>从表格复制 1–100 行，不含表头。每行一个账号，按以下顺序排列六列，用制表符分隔。</p>
    <p class="mono">email → username → phone → password → role → orgId</p>
    <p>用户名和手机号可以留空，但不能删除这两列。密码至少需要 8 个字符。</p>
    <p class="mono">phone: E.164 (+14155550123) · role: member / admin</p>
    <p>每批请求体上限为 64 KiB（UTF-8 JSON）。</p>
    <label class="field"><span>在此粘贴并确认账号数量，密码不会显示</span>
      <input id="importPaste" type="password" autocomplete="off" placeholder="Ctrl + V / ⌘ + V"></label>
    <p id="importStatus" role="status"></p>
    <details><summary>可用组织（点击选中组织标识后复制）</summary>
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
    result.textContent = '每次可导入 1–100 行。';
    return;
  }
  for (const [index, row] of rows.entries()) {
    if (!row.trim()) continue;
    const parts = row.split('\t');
    const [email, username, phone, password, role, orgId] = parts.map((field, i) => i === 3 ? field : field.trim());
    if (parts.length !== 6 || !email || !validPhone(phone) || password.length < 8 || !['member', 'admin'].includes(role) || !orgId) {
      result.textContent = `第 ${index + 1} 行格式错误。`;
      return;
    }
    users.push({ email, username, phone, password, role, orgId });
  }
  const body = JSON.stringify({ users });
  if (new TextEncoder().encode(body).byteLength > 64 * 1024) {
    result.textContent = '请求体超过 64 KiB，请分批导入。';
    return;
  }
  const admins = users.filter(u => u.role === 'admin').length;
  if (!confirm(`确认导入 ${users.length} 个账号，其中包含 ${admins} 个管理员账号？`)) return;
  setBusy('import', true);
  result.textContent = '正在导入…';
  try {
    const { created } = await api('/api/auth-import', { method: 'POST', body });
    if (result.isConnected) closeModal();
    toast(`已创建 ${created} 个账号。`);
    await reloadAccountViews();
  } catch (error) {
    if (!error.silent) {
      const row = error.message.match(/(?:row\s*|第\s*)(\d+)/i)?.[1];
      result.textContent = row && Number(row) <= users.length ? `导入失败，请检查第 ${Number(row)} 行。` :
        `导入失败，请检查账号是否重复、组织是否存在以及字段是否正确（${error.status || '网络错误'}）。`;
    }
  } finally {
    setBusy('import', false);
  }
}

const user = id => '/v1/admin/users/' + enc(id);
const actions = {
  'trends-refresh': () => loadTrends(),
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
  'user-plan': d => { closeModal(); state.planUser = d.id; setTab('plans'); },
  'host-policy': d => { state.hostPolicy = d.id; setTab('plans'); },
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
$('trendDays').addEventListener('change', () => { state.trends = null; loadTrends(); });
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

// Deployment-only plan administration. Keep the editor independent of live polling.
const planEditor = $('planEditor');
const planPath = '/v1/admin/plans';
const planById = id => state.catalog.plans.find(p => p.id === id);
const planName = id => planById(id)?.name || id || '默认套餐';
const accountName = id => state.accounts?.users.find(u => u.id === id)?.email || id;
const planButton = (label, op, id, danger = false) => button(label, { 'plan-op': op, id }, danger ? 'danger' : '');
const planOption = (value, label, selected) => `<option value="${esc(value)}"${value === selected ? ' selected' : ''}>${esc(label)}</option>`;
const planChoices = (selected, except) => state.catalog.plans.filter(p => p.enabled && p.id !== except)
  .map(p => planOption(p.id, p.name, selected)).join('');
const planField = (label, html) => `<label class="field"><span>${esc(label)}</span>${html}</label>`;
const planDate = t => t ? new Date(t * 1000).toLocaleString() : '—';
function subscriptionStatus(s) {
  const now = Date.now() / 1000;
  if (s.paused) return '暂停';
  if (s.pending || s.startsAt > now) return '待生效';
  if (!s.expiresAt) return '生效中';
  if (s.expiresAt <= now) return '已到期';
  return s.expiresAt - now <= 7 * 86400 ? pill('即将到期', 'warn') : '生效中';
}
const planJson = data => `<pre>${esc(JSON.stringify(data, null, 2))}</pre>`;
const planDetails = (label, data) => `<details><summary>${esc(label)}</summary>${planJson(data)}</details>`;
function clearPlanView() {
  for (const id of ['planList', 'planRecords', 'resourceStats', 'resourceUser', 'resourceDevice', 'resourceTime']) $(id).replaceChildren();
  closePlanEditor();
  state.catalog = null;
  state.resourceRequest = null;
  state.planUser = null;
  state.hostPolicy = null;
  lists.account.plan = '';
  document.querySelector('[data-filter="account.plan"]').replaceChildren(new Option('全部套餐', ''));
}

function updatePlanCounts() {
  const counts = new Map();
  for (const user of state.accounts?.users || []) counts.set(user.plan, (counts.get(user.plan) || 0) + 1);
  $$('[data-plan-count]').forEach(cell => { cell.textContent = state.accounts ? counts.get(cell.dataset.planCount) || 0 : '加载中'; });
}

function renderCatalog(catalog) {
  state.catalog = catalog;
  const { plans, subscriptions, overrides, history } = catalog;
  const filter = document.querySelector('[data-filter="account.plan"]');
  filter.replaceChildren(new Option('全部套餐', ''), ...plans.map(p => new Option(p.name, p.id)));
  if (!planById(lists.account.plan)) lists.account.plan = '';
  filter.value = lists.account.plan;
  renderAccounts();
  $('planList').innerHTML = table(['名称 / 标识', '状态', '当前生效账号数', '期限 / 回退', '版本', '操作'], plans.map(p => {
    const op = (label, action) => planButton(label, action, p.id, action === 'delete');
    return `<tr><td><input type="color" disabled aria-label="套餐颜色" value="${esc(p.color)}"> ${esc(p.name)}
      <span class="sub">${esc(p.id)}</span>${esc(p.description)}</td>
      <td>${pill(p.enabled ? '启用' : '停用', p.enabled ? 'ok' : 'bad')} ${p.isDefault ? pill('默认', 'account') : ''} ${p.isPublic ? '公开' : '内部'}</td>
      <td data-plan-count="${esc(p.id)}"></td><td>${p.durationDays ? esc(p.durationDays) + ' 天' : '长期'}<span class="sub">${esc(planName(p.fallbackPlanId))}</span></td>
      <td>${esc(p.revision)}</td><td>${op('编辑', 'edit')} ${op('复制', 'copy')} ${op('版本', 'history')}
      ${p.enabled ? op('分配', 'assign') : ''} ${p.isDefault ? '' : `${op(p.enabled ? '停用' : '启用', 'toggle')}
      ${p.enabled ? op('设为默认', 'default') : ''} ${op('删除迁移', 'delete')}`}</td></tr>`;
  }).join(''));
  updatePlanCounts();
  $('planRecords').innerHTML = `<h2>订阅与覆盖</h2><details><summary>订阅 · ${subscriptions.length}</summary>` +
    table(['账号', '套餐', '开始', '到期', '状态', '操作'], subscriptions.map(s => `<tr><td>${esc(accountName(s.userId))}</td>
      <td>${esc(planName(s.planId))}</td><td>${planDate(s.startsAt)}</td><td>${planDate(s.expiresAt)}</td>
      <td>${subscriptionStatus(s)}</td>
      <td>${planButton('管理', 'subscriber', s.userId)}</td></tr>`).join('')) + '</details>' +
    `<details><summary>限制与赠送 · ${overrides.length}</summary>${overrides.map((r, i) =>
      planButton(r.pending ? '编辑预约' : '编辑当前', 'rule', i) + planDetails(`${r.pending ? '待生效' : '当前项'} · ${r.bonus ? '赠送' : '覆盖'} · ${r.scope} · ${accountName(r.targetId) || '全局'} · ${planDate(r.startsAt)} 至 ${planDate(r.expiresAt)}`, r)).join('')}</details>` +
    `<details><summary>历史记录 · ${history.length}</summary>${history.map(h => planDetails(`${h.plan.name} · v${h.revision} · ${planDate(h.createdAt)}`, h.plan)).join('')}</details>`;
}

function loadPlans() {
  const session = state;
  return load(planPath, data => { if (session === state && !$('shell').hidden) renderCatalog(data); }, { prefix: '加载套餐失败：' });
}

function resourceDevices() {
  const user = $('resourceUser').value;
  $('resourceDevice').replaceChildren(new Option('账号策略', ''), ...(state.accounts || EMPTY).devices
    .filter(d => d.user_id === user).map(d => new Option(`${d.name} · ${d.device_id}`, d.device_id)));
  $('resourceDevice').disabled = !user;
}

async function loadPlanView() {
  const session = state;
  const target = state.hostPolicy, request = state.planViewRequest = Symbol();
  state.resourceRequest = null;
  state.resourcesReady = false;
  $('resourceStats').replaceChildren();
  $('resourceTime').textContent = '正在加载…';
  const [, loaded] = await Promise.all([loadPlans(), loadAccounts(), load('/api/orgs', rows => { session.planOrgs = rows; }, { prefix: '读取组织失败：' })]);
  if (session !== state || state.planViewRequest !== request || state.tab !== 'plans') return;
  state.hostPolicy = null;
  const owner = target && loaded && state.accounts.devices.find(d => d.device_id === target)?.user_id;
  const user = $('resourceUser'), selected = owner || state.planUser || user.value;
  user.replaceChildren(new Option('全部账号', ''), ...(state.accounts || EMPTY).users.map(u => new Option(u.email, u.id)));
  user.value = selected;
  resourceDevices();
  if (target) {
    closePlanEditor();
    $('resourceDevice').value = target;
    user.scrollIntoView({ block: 'center' });
    if (!owner || user.value !== owner || $('resourceDevice').value !== target) {
      $('resourceTime').textContent = '未找到该设备的归属账号，请刷新后重试';
      return;
    }
  }
  state.resourcesReady = true;
  refreshResources(!!target);
  if (state.planUser && state.catalog) {
    openAssignment('', state.planUser);
    state.planUser = null;
  }
}

function deliveryStatus(row, expiry) {
  // Server verifies the serial against the signed policy. Resends preserve its ACK.
  const until = Math.min(row.validUntil, expiry || Infinity) - state.resourceClockOffset;
  if (!(row.serial && row.policySerial === row.serial && row.acknowledged > 0 && Date.now() / 1000 < until))
    return pill('待确认', 'warn');
  return `<span data-policy-until="${until}">${row.status === 0 ? pill('已应用', 'ok') : row.status === 1 ? pill('失败', 'bad') : pill('待确认', 'warn')}</span>`;
}

function expireReceipts() {
  const now = Date.now() / 1000;
  $$('[data-policy-until]', $('resourceStats')).forEach(el => {
    if (Number(el.dataset.policyUntil) <= now) el.outerHTML = pill('待确认', 'warn');
  });
}
document.addEventListener('visibilitychange', expireReceipts);
setInterval(expireReceipts, 1000);

function resourceTable(title, values, expiry) {
  const rows = Array.isArray(values) ? values : values ? [values] : [];
  const labels = { id: '标识', userId: '账号', organization: '组织', device: '设备', issued: '签发时间', expires: '租约到期',
    date: '日期', seconds: '秒数', relayBytes: '中继字节', reservedBytes: '预留字节', serial: '下发序列号',
    sent: '下发时间', acknowledged: '确认时间', validUntil: '确认有效至', status: '状态',
    direction: '方向', state: '生命周期', declared: '声明字节', bytes: '已传输字节', opened: '批次开始',
    updated: '最近更新', closed: '批次结束', fileBytes: '文件字节', fileReservedBytes: '文件预留' };
  const keys = [...new Set(rows.flatMap(row => Object.keys(row)))].filter(key => key !== 'revision' || !rows[0]?.serial);
  return `<h3>${title} · ${rows.length}</h3>` + (rows.length ? table(keys.map(k => esc(labels[k] || k)), rows.map(row => `<tr>${keys.map(k => {
    const value = row[k];
    if (k === 'userId') return `<td>${esc(accountName(value))}</td>`;
    if (['issued', 'expires', 'sent', 'acknowledged', 'validUntil', 'opened', 'updated', 'closed'].includes(k)) return `<td>${planDate(value)}</td>`;
    if (k === 'status') return `<td>${deliveryStatus(row, expiry)}</td>`;
    return `<td>${value && typeof value === 'object' ? planDetails('明细', value) : esc(value ?? '—')}</td>`;
  }).join('')}</tr>`).join('')) : '<p class="muted">暂无记录</p>');
}

async function refreshResources(expand = false) {
  if (!state.resourcesReady) return;
  const request = state.resourceRequest = Symbol();
  const query = new URLSearchParams({ userId: $('resourceUser').value, deviceId: $('resourceDevice').value });
  try {
    const requestedAt = Date.now() / 1000;
    const data = await api('/v1/admin/resources?' + query);
    if (state.resourceRequest !== request) return;
    const open = Array.from($$('details', $('resourceStats')), el => el.open);
    const device = query.get('deviceId');
    const deliveries = device ? data.deliveries.filter(d => d.device === device) : data.deliveries;
    if (device) for (const delivery of deliveries)
      if (delivery.policySerial !== data.policySerial) delivery.policySerial = null;
    state.resourceClockOffset = data.serverTime - requestedAt;
    const boundary = device ? data.resourcePolicy?.nextChangeAt : null;
    $('resourceStats').innerHTML = (device ? `<p>签名策略 ${deliveryStatus(deliveries[0] || {}, boundary)}</p>` : '') +
      (data.resourcePolicy ? planDetails(`最终权益 · ${data.resourcePolicy.name} · v${data.resourcePolicy.revision}`, data.resourcePolicy) : '') +
      resourceTable('策略下发与确认', deliveries, boundary) + resourceTable('账号活跃会话', data.sessions) +
      resourceTable('账号用量', data.usage) + resourceTable('文件传输批次', data.batches);
    $$('details', $('resourceStats')).forEach((el, i) => { el.open = (expand && i === 0) || !!open[i]; });
    $('resourceTime').textContent = '更新于 ' + new Date().toLocaleTimeString();
  } catch (e) {
    if (state.resourceRequest === request) {
      $('resourceStats').replaceChildren();
      $('resourceTime').textContent = '刷新失败：' + e.message;
    }
  }
}
$('resourceUser').onchange = () => { resourceDevices(); $('resourceDevice').onchange(); };
$('resourceDevice').onchange = () => { state.resourcesReady = true; $('resourceStats').replaceChildren(); refreshResources(true); };

const limitSections = [
  ['设备与会话', { maxDevices: '设备数', maxOnlineDevices: '在线设备', maxLogins: '同时登录', maxOutgoing: '并发主控',
    maxIncoming: '并发被控', maxPerDevice: '单设备会话', maxRelaySessions: '中继会话', maxDurationSeconds: '单次时长（秒）',
    idleTimeoutSeconds: '空闲超时（秒）', dailySeconds: '每日秒数', monthlySeconds: '每月秒数', maxShares: '共享数',
    excessSessions: '超额会话处理', excessDevices: '超额设备处理' }],
  ...[['lan', '局域网'], ['p2p', '点对点'], ['relay', '中继']].map(([key, label]) => [label, {
    [key+'Enabled']: '允许连接', [key+'VideoKbps']: '视频 kbps', [key+'Fps']: '帧率', [key+'Width']: '宽（像素）',
    [key+'Height']: '高（像素）', [key+'FileKbps']: '文件 kbps', [key+'Audio']: '音频' }]),
  ['带宽与流量', { sessionKbps: '会话 kbps', accountKbps: '账号 kbps', organizationKbps: '组织 kbps',
    dailyRelayBytes: '日中继字节', monthlyRelayBytes: '月中继字节', periodRelayBytes: '周期中继字节', resetDay: '重置日',
    nodeGroups: '节点组', weight: '权重', onExhausted: '耗尽处理', throttleKbps: '限速 kbps' }],
  ['文件传输', { maxFileBytes: '单文件字节', maxBatchBytes: '单批字节', uploadKbps: '上传 kbps', downloadKbps: '下载 kbps',
    dailyFileBytes: '日文件字节', monthlyFileBytes: '月文件字节' }],
  ['功能权限', { control: '主控', accept: '被控', input: '输入', keyboard: '键盘', mouse: '鼠标', ime: '输入法',
    clipboardRead: '读取剪贴板', clipboardWrite: '写入剪贴板', upload: '上传', download: '下载', browse: '浏览',
    delete: '删除', rename: '重命名', createDirectory: '新建目录', audio: '音频', hevc: 'HEVC', h264: 'H.264',
    chroma444: '4:4:4', chroma420: '4:2:0', originalResolution: '原始分辨率', customQuality: '自定义画质',
    customFps: '自定义帧率', share: '共享' }],
];
const limitEnums = {
  onExhausted: ['deny', 'throttle', 'disconnect'], excessSessions: ['deny', 'disconnect'], excessDevices: ['deny', 'disconnect'],
};
function limitsEditor(limits = {}, bonus = false) {
  return (bonus ? '<p>填写追加数值，赠送必须指定到期时间。</p>' : `<p class="muted">留空继承上层设置。数值按标注单位填写，选择无限时忽略输入框。权限可单独允许或禁止。</p>`) +
    limitSections.filter(([section]) => !bonus || section !== '功能权限').map(([section, fields]) => `<details><summary>${section}</summary><div class="plan-grid">` +
      Object.entries(fields).map(([key, label]) => {
        const value = limits[key];
        const flag = section === '功能权限' || /Enabled$|Audio$/.test(key);
        const choices = flag ? ['true', 'false'] : limitEnums[key];
        if (bonus && (choices || key === 'resetDay' || key === 'nodeGroups')) return '';
        if (choices && !flag && value && !choices.includes(value)) choices.push(value);
        if (choices) return planField(label, `<select data-limit="${key}"><option value="">继承</option>` +
          choices.map(v => planOption(v, flag ? (v === 'true' ? '允许' : '禁止') : v, String(value))).join('') + '</select>');
        if (key === 'nodeGroups') {
          const mode = value === undefined ? 'inherit' : value === null ? 'all' : value.length ? 'list' : 'none';
          return `<div>${planField('节点组', `<select id="groupMode">${[['inherit','继承'],['all','无限'],['none','禁止所有节点'],['list','仅允许指定节点组']]
            .map(([id, name]) => planOption(id, name, mode)).join('')}</select>`)}
            ${planField('允许列表（JSON 字符串数组）', `<input id="groupList" value="${esc(JSON.stringify(value || []))}" ${mode === 'list' ? '' : 'disabled'}>`)}</div>`;
        }
        return `<div>${planField(label, `<input data-limit="${key}" type="number" min="0" max="9007199254740991" placeholder="继承" value="${esc(value)}"${value === null ? ' disabled' : ''}>`)}
          ${bonus ? '' : `<label><input type="checkbox" data-unlimited="${key}" ${value === null ? 'checked' : ''}> 无限</label>`}</div>`;
      }).join('') + '</div></details>').join('');
}
planEditor.onchange = ({ target }) => {
  if (target.id === 'groupMode') $('groupList').disabled = target.value !== 'list';
  if (target.dataset.unlimited) planEditor.querySelector(`[data-limit="${target.dataset.unlimited}"]`).disabled = target.checked;
};
function readLimits() {
  const result = {};
  const mode = $('groupMode')?.value;
  if (mode === 'none') result.nodeGroups = [];
  if (mode === 'all') result.nodeGroups = null;
  if (mode === 'list') {
    let groups;
    try { groups = JSON.parse($('groupList').value); } catch { groups = null; }
    if (!Array.isArray(groups) || !groups.length || groups.some(g => typeof g !== 'string' || !g.trim()))
      throw new Error('请填写非空节点组数组，例如 ["east","west"]，或选择禁止所有节点。');
    result.nodeGroups = groups;
  }
  for (const input of $$('[data-limit]', planEditor)) {
    const key = input.dataset.limit, value = input.value.trim();
    if (input.disabled) result[key] = null;
    else if (value !== '') result[key] = input.type === 'number' ? Number(value) : limitEnums[key] ? value : value === 'true';
  }
  return result;
}

function closePlanEditor() {
  planEditor.replaceChildren();
  planEditor.hidden = true;
  planEditor.onsubmit = null;
}
function showPlanEditor(title, body, submit, label = '保存') {
  planEditor.innerHTML = `<h2>${esc(title)}</h2>${body}<div class="form-row">
    ${submit ? `<button type="submit" class="btn primary">${esc(label)}</button>` : ''}
    ${planButton('关闭', 'close', '')}</div>`;
  planEditor.hidden = false;
  planEditor.onsubmit = event => {
    event.preventDefault();
    try { if (submit) submit(new FormData(planEditor)); } catch (error) { toast(error.message, true); }
  };
  planEditor.scrollIntoView({ block: 'start' });
}
async function applyPlan(payload, question) {
  if (['save', 'delete', 'rollback'].includes(payload.action)) {
    const id = payload.plan?.id || payload.planId;
    const count = state.accounts?.users.filter(u => u.plan === id).length;
    const pending = state.catalog.subscriptions.filter(s => s.planId === id && s.startsAt > Date.now() / 1000).length;
    question += `\n当前生效账号：${count ?? '未知'}；待生效订阅：${pending}。`;
    if (count || pending || count == null) question += '\n变更可能影响关联账号的权益、在线设备及进行中的会话。';
    if (payload.plan?.isDefault || planById(id)?.isDefault || (payload.action === 'rollback' &&
        state.catalog.history.some(h => h.planId === id && h.revision === payload.revision && h.plan.isDefault)))
      question += '\n默认套餐变更还可能影响继承默认限制的其他账号、新账号及到期回退。';
    if (payload.plan?.enabled === false) question += '\n停用后关联账号将使用回退套餐。';
  }
  if (state.busy.has('plans') || !confirm(question)) return;
  const session = state;
  session.busy.add('plans');
  try {
    await api(planPath, { method: 'POST', body: JSON.stringify(payload) });
    if (session !== state || $('shell').hidden) return;
    closePlanEditor();
    toast('套餐变更已保存');
    await Promise.all([loadPlans(), loadAccounts(), loadAudit(), refreshResources()]);
  } catch (error) {
    if (!error.silent) toast(error.message, true);
  } finally { session.busy.delete('plans'); }
}

function editPlan(p = {}, copy = false) {
  const id = copy ? '' : p.id;
  const field = (label, key, options = '') => planField(label, `<input name="${key}" value="${esc(p[key])}" ${options}>`);
  const check = (label, key, checked) => `<label><input type="checkbox" name="${key}" ${checked ? 'checked' : ''}> ${label}</label>`;
  showPlanEditor(id ? '编辑套餐' : copy ? '复制套餐' : '新建套餐', `<div class="plan-grid">
    ${planField('标识（留空自动生成）', `<input name="id" pattern="[A-Za-z0-9_\\-]{1,64}" value="${esc(id)}" ${id ? 'readonly' : ''}>`)}
    ${field('名称', 'name', 'required maxlength="128"')}${field('描述', 'description', 'maxlength="4096"')}
    ${planField('颜色', `<input type="color" name="color" value="${esc(p.color || '#2563eb')}">`)}
    ${field('排序', 'sortOrder', 'type="number"')}${field('有效天数（留空长期）', 'durationDays', 'type="number" min="0" max="365000"')}
    ${planField('到期回退', `<select name="fallbackPlanId"><option value="">默认套餐</option>${planChoices(p.fallbackPlanId, id)}</select>`)}
    </div><div class="toolbar">${check('启用', 'enabled', p.enabled !== false)}${check('公开', 'isPublic', p.isPublic)}
    ${check('设为默认', 'isDefault', !copy && p.isDefault)}</div>${limitsEditor(p.limits)}`, data => {
    const plan = { id: data.get('id'), revision: id ? p.revision : 0, name: data.get('name').trim(), description: data.get('description'),
      color: data.get('color'), sortOrder: Number(data.get('sortOrder')), durationDays: Number(data.get('durationDays')) || null,
      fallbackPlanId: data.get('fallbackPlanId') || null, enabled: data.has('enabled'), isPublic: data.has('isPublic'),
      isDefault: data.has('isDefault'), limits: readLimits() };
    applyPlan({ action: 'save', plan }, `发布「${plan.name}」${plan.isDefault ? '并设为默认套餐' : ''}？`);
  });
}

function dateField(key, label, time) {
  const date = new Date(time * 1000);
  const local = time ? new Date(date.getTime() - date.getTimezoneOffset() * 60000).toISOString().slice(0, 19) : '';
  return planField(label, `<input type="datetime-local" step="1" name="${key}" value="${local}">`);
}
const unixTime = value => value ? Math.floor(new Date(value).getTime() / 1000) : 0;
function openAssignment(planId, userId) {
  const users = (state.accounts || EMPTY).users;
  const selected = users.find(u => u.id === userId);
  showPlanEditor('分配与订阅管理', `<div class="toolbar"><input type="search" id="planSearch" placeholder="搜索邮箱或账号标识">
    <button class="btn" type="button" id="selectMatches">选中匹配账号</button><button class="btn" type="button" id="clearMatches">清空选择</button>
    <span id="selectedCount"></span></div><div class="plan-users">${users.map(u => `<label><input type="checkbox" name="userIds" value="${esc(u.id)}" ${u.id === userId ? 'checked' : ''}>
    ${esc(u.email)} · ${esc(planName(u.plan))}<span class="sub">${esc(u.id)}</span></label>`).join('')}</div>
    <div class="plan-grid">${planField('操作', `<select name="operation"><option value="assign">分配套餐</option><option value="extend">续期</option>
      <option value="pause">暂停</option><option value="resume">恢复</option><option value="bonus">赠送额度</option></select>`)}
    ${planField('套餐', `<select name="planId" required>${planChoices(planId || selected?.plan)}</select>`)}
    ${planField('到期回退', `<select name="fallbackPlanId"><option value="">跟随套餐</option>${planChoices()}</select>`)}
    ${dateField('startsAt', '开始时间（留空立即）')}${dateField('expiresAt', '到期时间（优先于天数）')}
    ${planField('天数（留空跟随套餐）', '<input type="number" name="days" min="1" max="365000">')}</div>
    <div id="bonusLimits" hidden></div>`, data => {
    const action = data.get('operation'), userIds = data.getAll('userIds');
    if (!userIds.length) return toast('请选择账号', true);
    const payload = { action, userIds };
    if (action === 'assign') Object.assign(payload, { planId: data.get('planId'), fallbackPlanId: data.get('fallbackPlanId') });
    if (action === 'bonus') {
      payload.scope = 'user';
      payload.limits = readLimits();
      if (!Object.keys(payload.limits).length) return toast('请填写赠送额度', true);
    }
    for (const key of ['startsAt', 'expiresAt', 'days']) if (data.get(key)) payload[key] = key === 'days' ? Number(data.get(key)) : unixTime(data.get(key));
    if (['extend', 'bonus'].includes(action) && !payload.days && !payload.expiresAt) return toast('请填写到期时间或天数', true);
    applyPlan(payload, `确认对 ${userIds.length} 个账号执行「${operation.selectedOptions[0].text}」${action === 'assign' ? planName(payload.planId) : ''}？`);
  }, '应用到所选账号');
  const operation = planEditor.elements.operation;
  operation.onchange = () => {
    const action = operation.value;
    for (const key of ['planId', 'fallbackPlanId', 'startsAt', 'expiresAt', 'days']) {
      const field = planEditor.elements[key];
      field.closest('label').hidden = field.disabled = action !== 'assign' && !(action === 'bonus' && key === 'startsAt') &&
        !(['extend', 'bonus'].includes(action) && ['days', 'expiresAt'].includes(key));
    }
    $('bonusLimits').hidden = action !== 'bonus';
    $('bonusLimits').innerHTML = action === 'bonus' ? limitsEditor({}, true) : '';
  };
  const boxes = $$('[name="userIds"]', planEditor);
  const count = () => { $('selectedCount').textContent = `已选 ${Array.from(boxes).filter(b => b.checked).length} 个账号`; };
  boxes.forEach(b => { b.onchange = count; });
  $('planSearch').oninput = e => boxes.forEach(b => { b.parentElement.hidden = !matches(e.target.value.trim().toLowerCase(), b.parentElement.textContent); });
  $('selectMatches').onclick = () => { boxes.forEach(b => { if (!b.parentElement.hidden) b.checked = true; }); count(); };
  $('clearMatches').onclick = () => { boxes.forEach(b => { b.checked = false; }); count(); };
  count();
}

function openRule(rule = {}) {
  const users = state.accounts || EMPTY;
  const targets = { global: [], organization: (state.planOrgs || []).map(o => [o.id, o.name]),
    user: users.users.map(u => [u.id, u.email]), device: users.devices.map(d => [d.device_id, `${d.name} · ${d.device_id}`]) };
  const scopes = { user: '账号', device: '设备', organization: '组织', global: '全局' };
  showPlanEditor('限制与赠送', `<div class="plan-grid">${planField('范围', `<select name="scope">${Object.entries(scopes)
    .map(([key, name]) => planOption(key, name, rule.scope)).join('')}</select>`)}
    ${planField('目标', '<select name="targetId" required></select>')}
    ${planField('类型', `<select name="operation"><option value="override">限制覆盖</option>${planOption('bonus', '赠送额度', rule.bonus ? 'bonus' : '')}</select>`)}
    ${planField('生效项', `<select name="slot"><option value="current">当前项</option>${planOption('pending', '待生效预约', rule.pending ? 'pending' : '')}</select>`)}
    </div><div id="ruleBody"></div>`, data => {
    const limits = readLimits(), scope = data.get('scope'), targetId = data.get('targetId') || '';
    const action = data.get('operation'), clear = !Object.keys(limits).length;
    const pending = data.get('slot') === 'pending';
    const startsAt = clear ? 0 : unixTime(data.get('startsAt'));
    if (!clear && pending !== (startsAt > Date.now() / 1000)) return toast('预约必须指定未来时间；当前项不能设置未来时间。', true);
    applyPlan({ action, scope, targetId, limits, pending, startsAt, expiresAt: clear ? 0 : unixTime(data.get('expiresAt')) },
      `${clear ? '清除' : '保存'}${scopes[scope]} ${targetId} 的${pending ? '待生效预约' : '当前项'}（${action === 'bonus' ? '赠送额度' : '限制覆盖'}）？`);
  });
  const { scope, targetId, operation, slot } = planEditor.elements;
  const render = () => {
    const bonus = operation.value === 'bonus';
    const current = state.catalog.overrides.find(r => r.scope === scope.value && r.targetId === targetId.value && !!r.bonus === bonus && !!r.pending === (slot.value === 'pending'));
    $('ruleBody').innerHTML = `<div class="plan-grid">${dateField('startsAt', '开始时间', current?.startsAt)}${dateField('expiresAt', '到期时间', current?.expiresAt)}</div>
      <p>清空所有限制后保存可移除此规则。切换目标会重新载入已保存的设置。</p>${limitsEditor(current?.limits, bonus)}`;
  };
  scope.onchange = () => {
    targetId.closest('label').hidden = targetId.disabled = scope.value === 'global';
    targetId.innerHTML = targets[scope.value].map(([id, name]) => planOption(id, name, rule.targetId || $('resourceUser').value)).join('');
    render();
  };
  targetId.onchange = operation.onchange = slot.onchange = render;
  scope.onchange();
}

$('view-plans').addEventListener('click', event => {
  const target = event.target.closest('[data-plan-op]');
  if (!target || state.busy.has('plans')) return;
  const { planOp, id } = target.dataset;
  if (planOp === 'close') return closePlanEditor();
  if (!state.catalog) return toast('请先加载套餐列表', true);
  const p = planById(id);
  switch (planOp) {
    case 'new': return editPlan();
    case 'copy': return editPlan(p, true);
    case 'edit': return editPlan(p);
    case 'assign': return openAssignment(id);
    case 'subscriber': return openAssignment('', id);
    case 'override': return openRule();
    case 'rule': return openRule(state.catalog.overrides[Number(id)]);
    case 'default': return applyPlan({action: 'save', plan: {...p, isDefault: true}}, `设「${p.name}」为默认套餐？`);
    case 'toggle': return applyPlan({action: 'save', plan: {...p, enabled: !p.enabled}}, `${p.enabled ? '停用' : '启用'}「${p.name}」？`);
    case 'delete': return showPlanEditor('删除并迁移 · ' + p.name, planField('迁移到', `<select name="replacement" required><option value="">请选择</option>${planChoices('', id)}</select>`),
      data => applyPlan({ action: 'delete', planId: id, fallbackPlanId: data.get('replacement') }, `删除「${p.name}」并迁移至「${planName(data.get('replacement'))}」？`), '确认删除并迁移');
    case 'history': {
      const versions = state.catalog.history.filter(h => h.planId === id);
      return showPlanEditor('版本历史 · ' + p.name, versions.map(h => planDetails(`v${h.revision} · ${planDate(h.createdAt)}`, h.plan)).join('') +
        planField('回滚到', `<select name="revision" required><option value="">请选择</option>${versions.filter(h => h.revision !== p.revision).map(h => planOption(h.revision, 'v' + h.revision)).join('')}</select>`),
        data => applyPlan({ action: 'rollback', planId: id, revision: Number(data.get('revision')) }, `将「${p.name}」回滚至 v${data.get('revision')}？`), '回滚并发布');
    }
    case 'audit':
      lists.audit.page = 0;
      lists.audit.kind = document.querySelector('[data-filter="audit.kind"]').value = 'plan';
      lists.audit.query = document.querySelector('[data-filter="audit.query"]').value = '';
      state.audit = null;
      setTab('audit');
  }
});

const saved = storedKey();
if (saved) {
  $('adminKey').value = saved;
  try { $('rememberKey').checked = !!localStorage.getItem(LOCAL_KEY); } catch (_) {}
  connect(saved, true);
} else {
  $('adminKey').focus();
}
