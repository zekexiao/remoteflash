'use strict';

const byId = id => document.getElementById(id);
let root = '';
let auditPage = [];
let auditOffset = 0;
const pageSize = 50;
const directories = {
  members: { name: 'member', label: row => row.email, text: row => `${row.email} — ${row.role}` },
  groups: { name: 'group', label: row => row.name, text: row => row.name },
  devices: { name: 'device', label: row => `${row.id} — ${row.name}`,
    text: row => `${row.id} — ${row.name} — ${row.allowControl ? 'may control others' : 'controlled only'}` },
};

async function request(path, method = 'GET', body) {
  const response = await fetch(path, {
    method, headers: body ? { 'Content-Type': 'application/json' } : {},
    body: body ? JSON.stringify(body) : undefined,
  });
  if (response.status === 204) return null;
  if (!response.ok) throw Object.assign(new Error(`Request failed (${response.status})`), { status: response.status });
  return response.json();
}

function list(id, rows, text) {
  byId(id).replaceChildren(...rows.map(row => {
    const item = document.createElement('li');
    item.textContent = text(row);
    return item;
  }));
}

function options(name, rows, label) {
  for (const select of document.querySelectorAll('select[name="' + name + '"]')) {
    const selected = select.value;
    select.replaceChildren(...rows.map(row => new Option(label(row), row.id)));
    select.value = rows.some(row => row.id === selected) ? selected : '';
  }
}

async function refreshAudit() {
  auditPage = await request(root + '/audit?limit=' + pageSize + '&offset=' + auditOffset);
  list('audit', auditPage,
    row => `${new Date(row.time * 1000).toISOString()} — ${row.actor} — ${row.action} — ${row.target}`);
  byId('newer').disabled = auditOffset === 0;
  byId('older').disabled = auditPage.length < pageSize;
  byId('export').disabled = auditPage.length === 0;
}

async function refreshSessions() {
  const origin = root;
  const sessions = await request(origin + '/sessions?limit=100');
  if (root !== origin) return;
  byId('sessions').replaceChildren(...sessions.map(session => {
    const item = document.createElement('li');
    item.textContent = `${session.email} → ${session.device} ${session.deviceName} — ${session.permission} — ` +
      (session.revoked ? 'revoked' : 'lease until ' + new Date(session.expires * 1000).toLocaleTimeString());
    if (!session.revoked) {
      const revoke = document.createElement('button');
      revoke.className = 'btn';
      revoke.textContent = 'Revoke';
      revoke.onclick = () => run(async () => {
        if (!window.confirm('Revoke this session? The host disconnects within 30 seconds.')) return;
        await request(origin + '/sessions/' + encodeURIComponent(session.id) + '/revoke', 'POST', {});
        await Promise.all([refreshSessions(), refreshAudit()]);
      });
      item.append(' ', revoke);
    }
    return item;
  }));
}

async function refreshDirectory(part, offset = directories[part].offset || 0) {
  const directory = directories[part];
  const origin = root;
  // Fetch one extra row to decide whether there is another page.
  const rows = await request(origin + '/' + part + '?limit=' + (pageSize + 1) + '&offset=' + offset);
  if (root !== origin) return;
  if (rows.length === 0 && offset > 0) return refreshDirectory(part, offset - pageSize);
  const page = rows.slice(0, pageSize);
  directory.offset = offset;
  list(part, page, directory.text);
  options(directory.name, page, directory.label);
  byId(part + '-previous').disabled = offset === 0;
  byId(part + '-next').disabled = rows.length <= pageSize;
  byId(part + '-page').textContent = 'Page ' + (offset / pageSize + 1);
}

async function refreshJoinLinks() {
  const origin = root;
  const links = await request(origin + '/join-links?limit=100');
  if (root !== origin) return;
  byId('join-links').replaceChildren(...links.map(link => {
    const item = document.createElement('li');
    item.textContent = `${link.name || '(no label)'} — ${link.uses}/${link.maxUses} used — ` +
      (link.revoked ? 'revoked' : 'expires ' + new Date(link.expires * 1000).toLocaleString());
    if (!link.revoked) {
      const revoke = document.createElement('button');
      revoke.className = 'btn';
      revoke.textContent = 'Revoke';
      revoke.onclick = () => run(async () => {
        if (!window.confirm('Revoke this registration link? Computers already registered with it stay registered.')) return;
        await request(origin + '/join-links/' + encodeURIComponent(link.id) + '/revoke', 'POST', {});
        await Promise.all([refreshJoinLinks(), refreshAudit()]);
      });
      item.append(' ', revoke);
    }
    return item;
  }));
}

async function refreshEntitlements() {
  const { resourcePolicy, usage, availablePlans } = await request('/v1/account/entitlements');
  const { name, revision, expiresAt, limits, sources } = resourcePolicy;
  byId('policy-summary').textContent = `${name} · revision ${revision} · ` +
    (expiresAt ? `expires ${new Date(expiresAt * 1000).toLocaleString()}` : 'no expiration');
  byId('entitlements').textContent = JSON.stringify({ limits, sources, usage }, null, 2);
  const remaining = expiresAt * 1000 - Date.now();
  const warning = byId('expiry-warning');
  warning.hidden = !(remaining > 0 && remaining <= 7 * 86400000);
  warning.textContent = warning.hidden ? '' : 'Your plan expires within 7 days. Contact your administrator to renew it.';
  list('available-plans', availablePlans, plan => `${plan.name} · ${plan.durationDays ? plan.durationDays + ' days' : 'No expiry'}` +
    (plan.description ? ` — ${plan.description}` : ''));
  byId('no-plans').hidden = availablePlans.length !== 0;
}

async function refresh() {
  const org = await request('/admin/v1/orgs');
  const origin = '/admin/v1/orgs/' + encodeURIComponent(org.id);
  if (root !== origin) {
    root = origin;
    auditOffset = 0;
    for (const directory of Object.values(directories)) directory.offset = 0;
  }
  // Ordinary members can read their own benefits even when the admin-only requests are forbidden.
  await refreshEntitlements();
  byId('organization').textContent = org.name;
  byId('member-console').hidden = false;
  byId('start').hidden = true;
  byId('identity').hidden = true;
  byId('status').textContent = '';
  byId('console').hidden = true;
  try {
    await refreshAudit();
  } catch (error) {
    if (error.status === 403) return;
    throw error;
  }
  await Promise.all([refreshSessions(), refreshJoinLinks(),
    ...Object.keys(directories).map(part => refreshDirectory(part))]);
  byId('console').hidden = false;
}

async function run(action) {
  try {
    await action();
  } catch (error) {
    byId('status').textContent = error.message;
  }
}

byId('start').onclick = () => run(async () => {
  byId('start').disabled = true;
  try {
    const { url, poll, confirmation } = await request('/admin/v1/session/start', 'POST', {});
    byId('status').textContent = 'Sign-in confirmation code: ' + confirmation;
    byId('identity').href = url;
    byId('identity').hidden = false;
    for (let attempt = 0; attempt < 120; attempt++) {
      await new Promise(resolve => setTimeout(resolve, 2000));
      if (await request('/admin/v1/session/poll', 'POST', { poll })) return await refresh();
    }
    throw new Error('Sign-in expired');
  } finally {
    byId('start').disabled = false;
    byId('identity').hidden = true;
  }
});
byId('refresh').onclick = () => run(refresh);
for (const [part, directory] of Object.entries(directories)) {
  byId(part + '-previous').onclick = () => run(() => refreshDirectory(part, Math.max(0, directory.offset - pageSize)));
  byId(part + '-next').onclick = () => run(() => refreshDirectory(part, directory.offset + pageSize));
}
byId('logout').onclick = () => run(async () => {
  await request('/admin/v1/session/logout', 'POST', {});
  window.location.reload();
});
function form(id, action) {
  byId(id).onsubmit = event => {
    event.preventDefault();
    run(async () => {
      await action(Object.fromEntries(new FormData(event.target)));
      await refresh();
    });
  };
}

form('group', fields => request(root + '/groups/create', 'POST', fields));
form('join-link', async fields => {
  const created = await request(root + '/join-links', 'POST', {
    name: fields.name || '',
    max_uses: Number(fields.max_uses) || 1,
    expires_in: (Number(fields.days) || 7) * 86400,
  });
  byId('join-link-url').textContent = created.url;
});
form('control-policy', ({ device, allow_control }) =>
  request(root + '/devices/' + device + '/control', 'PUT', { allow_control: allow_control === 'on' }));
form('invite', fields => request(root + '/members/invite', 'POST', fields));
form('role', ({ member, role }) => request(root + '/members/' + member + '/roles', 'PUT', { role }));
form('membership', ({ group, member, state }) =>
  request(root + '/groups/' + group + '/members/' + member, 'PUT', { state }));
form('policy', ({ device, ...policy }) => request(root + '/devices/' + device + '/policy', 'PUT', policy));
form('revoke', async ({ device }) => {
  if (window.confirm('Revoke device ' + device + '?'))
    await request(root + '/devices/' + device + '/revoke', 'POST', {});
});
byId('newer').onclick = () => run(async () => {
  auditOffset = Math.max(0, auditOffset - pageSize);
  await refreshAudit();
});
byId('older').onclick = () => run(async () => {
  auditOffset += pageSize;
  await refreshAudit();
});
byId('export').onclick = () => {
  const url = URL.createObjectURL(new Blob([JSON.stringify(auditPage, null, 2)], { type: 'application/json' }));
  const link = document.createElement('a');
  link.href = url;
  link.download = 'remoteflash-audit.json';
  link.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
};
refresh().catch(() => {});
