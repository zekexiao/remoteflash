const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');

const source = fs.readFileSync(0, 'utf8');
const parts = { members: 'member', groups: 'group', devices: 'device' };
const rows = Array.from({ length: 101 }, (_, i) => ({
  id: String(i), name: 'name ' + i, email: 'user' + i + '@example.com', role: 'member',
}));
const sessions = [
  { id: 'a'.repeat(32), email: 'user1@example.com', device: '123456789', deviceName: 'lab', permission: 'control',
    expires: 1, revoked: false },
  { id: 'b'.repeat(32), email: 'user2@example.com', device: '223456789', deviceName: '', permission: 'view',
    expires: 1, revoked: true },
];
const posts = [];
const nodes = new Map();
function node(id) {
  if (!nodes.has(id)) nodes.set(id, { replaceChildren(...children) { this.children = children; } });
  return nodes.get(id);
}

const context = vm.createContext({
  document: {
    getElementById: node,
    createElement: () => ({ children: [], append(...items) { this.children.push(...items); } }),
    querySelectorAll: selector => [node(selector)],
  },
  Option: class { constructor(text, value) { Object.assign(this, { text, value }); } },
  window: { confirm: () => true },
  fetch: async (path, options = {}) => {
    const url = new URL(path, 'http://test');
    if (options.method === 'POST') {
      posts.push(url.pathname);
      return { ok: true, json: async () => ({ ok: true }) };
    }
    if (url.pathname.endsWith('/sessions')) return { ok: true, json: async () => sessions };
    if (url.pathname === '/v1/account/entitlements') return { ok: true, json: async () => ({
      resourcePolicy: { name: 'Design', revision: 2, expiresAt: Math.floor(Date.now() / 1000) + 3 * 86400,
        limits: { relayFps: 87 }, sources: { relayFps: 'plan' } },
      availablePlans: [{ id: 'studio', name: 'Studio', description: 'For <teams>', color: '#123456', sortOrder: 1, durationDays: 30 }],
      usage: { sessions: [], usage: [], deliveries: [] },
    }) };
    const part = url.pathname.split('/').at(-1);
    const offset = Number(url.searchParams.get('offset'));
    const limit = Number(url.searchParams.get('limit'));
    assert.ok(limit <= 100);
    return { ok: true, json: async () => part === 'orgs' ? { id: 'org', name: 'Test' } :
      part in parts ? rows.slice(offset, offset + limit) : [] };
  },
});

(async () => {
  await vm.runInContext(source, context);
  assert.match(node('policy-summary').textContent, /Design · revision 2/);
  assert.equal(JSON.parse(node('entitlements').textContent).limits.relayFps, 87);
  assert.equal(node('available-plans').children[0].textContent, 'Studio · 30 days — For <teams>');
  assert.equal(node('no-plans').hidden, true);
  assert.equal(node('expiry-warning').hidden, false);
  assert.match(node('expiry-warning').textContent, /expires within 7 days/);
  for (const [part, singular] of Object.entries(parts)) {
    assert.equal(node(part + '-previous').disabled, true);
    await node(part + '-next').onclick();
    await node(part + '-next').onclick();
    assert.equal(node(part + '-page').textContent, 'Page 3');
    assert.equal(node(part + '-next').disabled, true);
    assert.equal(node(part).children.length, 1);
    assert.equal(node('select[name="' + singular + '"]').children[0].value, '100');
    await node(part + '-previous').onclick();
    assert.equal(node(part + '-page').textContent, 'Page 2');
  }
  const [active, revoked] = node('sessions').children;
  assert.match(active.textContent, /user1@example\.com → 123456789 lab — control/);
  assert.equal(revoked.children.length, 0);
  await active.children[1].onclick();
  assert.deepEqual(posts, ['/admin/v1/orgs/org/sessions/' + 'a'.repeat(32) + '/revoke']);
  console.log('Enterprise console lists and selectors reach row 101 for members, groups and devices');
  console.log('Enterprise console lists active sessions and revokes one with a click');
})().catch(error => { console.error(error); process.exitCode = 1; });
