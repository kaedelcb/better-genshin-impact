import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const adminJs = readFileSync(new URL('../../BgiCoordinatorServer/wwwroot/team-admin.js', import.meta.url), 'utf8');
const adminHtml = readFileSync(new URL('../../BgiCoordinatorServer/Pages/TeamAdmin.html', import.meta.url), 'utf8');
const ids = new Set([...adminHtml.matchAll(/\bid="([^"]+)"/g)].map(([, id]) => id));
const flush = () => new Promise(resolve => setImmediate(resolve));
const page = (items, total = items.length, number = 1) => ({ items, total, page: number, pageSize: 20 });
const response = (data, status = 200) => ({ status, ok: status >= 200 && status < 300, json: async () => data });
const sampleUser = { id: 'sample-user', username: '样例甲', nickname: '<样例昵称>', emailMasked: '***@example.invalid',
    registeredAt: '2026-11-22T02:30:00Z', lastLoginAt: '2026-11-22T02:30:00+00:00', lastActiveAt: '2026-11-22T02:30:00+00:00',
    lastParticipationAt: null, postCount: 0, applicationCount: 1, activeRelations: 0, restricted: false, version: 3 };
const overview = { used: 3, limit: 50, remaining: 47, active7: 1, inactive30: 2, neverParticipated: 2, pendingReports: 1 };
const settings = { registerOpen: false, limit: 50, activePostsLimit: 3, announcement: '', version: 7 };

// Only request order, state and DOM use are simulated; rendering and browser focus are integration checks.
function harness(routes = {}) {
    const requests = [], redirects = [], elements = new Map();
    const defaults = { usersMode: 'inactive', usersSort: 'lastActiveAsc', usersDaysPreset: '30', usersDays: '30' };
    const document = { createElement: tag => new Element(tag), activeElement: undefined, getElementById: el };
    let tokens = 0, uuids = 0;
    class Element {
        constructor(tag) {
            this.tag = tag;
            this.attributes = new Map();
            this.listeners = new Map();
            this.children = [];
            this.value = '';
            this.isConnected = true;
            this.classList = { toggle() {} };
        }
        get valueAsNumber() { return this.value === '' ? NaN : Number(this.value); }
        get textContent() { return this.children.map(child => typeof child === 'string' ? child : child.textContent).join(''); }
        set textContent(value) { this.children = [String(value)]; }
        set innerHTML(_) { assert.fail('server text must not be passed to an HTML sink'); }
        append(...children) { this.children.push(...children); }
        replaceChildren(...children) { this.children = children; }
        setAttribute(key, value) { this.attributes.set(key, value); }
        removeAttribute(key) { this.attributes.delete(key); }
        hasAttribute(key) { return this.attributes.has(key); }
        addEventListener(type, handler) { this.listeners.set(type, handler); }
        emit(type, target = this) {
            this.listeners.get(type)?.({ target, currentTarget: this, preventDefault() {} });
        }
        focus() { document.activeElement = this; }
        showModal() { this.open = true; el('teamCancelAction').focus(); }
        close() { this.open = false; }
    }
    function el(id) {
        assert.ok(ids.has(id), `unknown HTML id: ${id}`);
        if (!elements.has(id)) {
            const node = new Element(id);
            node.value = defaults[id] || '';
            elements.set(id, node);
        }
        return elements.get(id);
    }
    const context = vm.createContext({
        document, window: { addEventListener() {} }, location: { replace: value => redirects.push(value) },
        crypto: { randomUUID: () => `00000000-0000-4000-8000-${String(++uuids).padStart(12, '0')}` },
        setTimeout, clearTimeout, AbortController, URLSearchParams,
        async fetch(url, options) {
            assert.ok(url.startsWith('/api/admin/team/'));
            assert.equal(options.cache, 'no-store');
            assert.equal(options.mode, 'same-origin');
            assert.equal(options.credentials, 'same-origin');
            const method = options.method || 'GET', path = url.slice('/api/admin/team'.length).split('?')[0];
            const body = options.body ? JSON.parse(options.body) : null;
            if (method !== 'GET') {
                assert.equal(options.headers['Content-Type'], 'application/json');
                assert.match(options.headers['X-CSRF-Token'], /^test-csrf-\d+$/);
                const tokenUse = requests.filter(entry => entry.token === options.headers['X-CSRF-Token']);
                assert.equal(tokenUse.length, 0, 'writes must fetch a fresh token');
            }
            const call = { url, path, method, body, token: options.headers?.['X-CSRF-Token'] };
            requests.push(call);
            if (routes[method + ' ' + path]) return routes[method + ' ' + path](call);
            if (path === '/csrf') return response({ token: `test-csrf-${++tokens}` });
            if (path === '/overview') return response(overview);
            if (path === '/users/query') return response(page([sampleUser]));
            return response({ code: 'NOT_FOUND', message: '未找到测试路由。' }, 404);
        }
    });
    vm.runInContext(adminJs, context, { filename: 'team-admin.js' });
    const all = path => requests.filter(entry => entry.path === path);
    return { el, document, redirects, all };
}

function find(root, predicate) {
    if (typeof root === 'string') return undefined;
    if (predicate(root)) return root;
    for (const child of root.children) {
        const match = find(child, predicate);
        if (match) return match;
    }
}

function selectFirst(h) {
    const check = find(h.el('usersRecords'), node => node.type === 'checkbox');
    check.checked = true;
    check.emit('change');
    assert.equal(h.el('previewCleanup').disabled, false);
}

test('user search posts private query data, clears selection on filter changes and renders Beijing times and literal content', async () => {
    // The server validates Origin on POST. A no-referrer document with same-origin fetch mode may send Origin: null.
    assert.match(adminHtml, /<meta name="referrer" content="same-origin">/);
    const h = harness();
    await flush();
    assert.deepEqual(h.all('/users/query')[0].body, { q: '', mode: 'inactive', sort: 'lastActiveAsc', days: 30, page: 1 });
    assert.match(h.el('usersRecords').textContent, /10:30/);
    assert.match(h.el('usersRecords').textContent, /<样例昵称>/);
    assert.match(h.el('usersRecords').textContent, /\*\*\*@example\.invalid/);
    selectFirst(h);
    h.el('usersQuery').value = 'lookup@example.invalid';
    h.el('usersFilters').emit('input');
    assert.equal(h.el('previewCleanup').disabled, true);
    h.el('usersFilters').emit('submit');
    await flush();
    const search = h.all('/users/query').at(-1);
    assert.equal(search.body.q, 'lookup@example.invalid');
    assert.equal(search.url, '/api/admin/team/users/query');
    assert.equal(search.body.page, 1);
});

test('cleanup can be cancelled and confirmation uses only the selected preview ID; skips and actual capacity are returned', async () => {
    let finish;
    const h = harness({
        'POST /cleanup/preview': () => response({ id: 'synthetic-preview', eligible: [{ id: sampleUser.id, username: sampleUser.username }],
            skipped: [], used: 3, limit: 50, expiresAt: '2027-02-08T10:05:00+08:00' }),
        'POST /cleanup/confirm': () => new Promise(resolve => { finish = resolve; })
    });
    await flush();
    selectFirst(h);
    h.el('previewCleanup').emit('click');
    await flush();
    assert.deepEqual(h.all('/cleanup/preview')[0].body, { ids: [sampleUser.id], days: 30 });
    assert.match(h.el('teamActionDetails').textContent, /原邮箱不能再次注册/);
    assert.match(h.el('teamActionDetails').textContent, /样例甲/);
    assert.match(h.el('teamActionDetails').textContent, /预计占用 2 \/ 50/);
    h.el('teamActionDialog').emit('cancel');
    assert.equal(h.document.activeElement, h.el('previewCleanup'));
    assert.equal(h.all('/cleanup/confirm').length, 0);
    h.el('previewCleanup').emit('click');
    await flush();
    h.el('teamActionForm').emit('submit');
    h.el('teamActionForm').emit('submit');
    await flush();
    assert.equal(h.all('/cleanup/confirm').length, 1);
    assert.deepEqual(h.all('/cleanup/confirm')[0].body, { id: 'synthetic-preview', requestId: '00000000-0000-4000-8000-000000000001' });
    assert.equal(h.el('teamConfirmAction').disabled, true);
    finish(response({ removed: 0, skipped: [{ id: sampleUser.id, username: sampleUser.username, reason: '预览后已有主动活动' }], used: 3, limit: 50 }));
    await flush();
    assert.match(h.el('cleanupResultSummary').textContent, /实际清理 0 个账号，跳过 1 个；当前占用 3 \/ 50/);
    assert.match(h.el('cleanupResultSkipped').textContent, /样例甲：预览后已有主动活动/);
    assert.equal(h.all('/overview').length, 2);
});

test('an expired or uncertain cleanup cannot be resubmitted from the old dialog', async () => {
    for (const [reply, message] of [
        [() => response({ code: 'PREVIEW_EXPIRED', message: '清理预览已失效。' }, 409), /重新预览/],
        [() => response({ code: 'UNAVAILABLE', message: '暂无法访问资料。' }, 503), /结果尚未确认/],
        [() => Promise.reject(new TypeError('Network error')), /结果尚未确认/]
    ]) {
        const h = harness({
            'POST /cleanup/preview': () => response({ id: 'preview', eligible: [sampleUser], skipped: [], used: 3, limit: 50 }),
            'POST /cleanup/confirm': reply
        });
        await flush();
        selectFirst(h);
        h.el('previewCleanup').emit('click');
        await flush();
        h.el('teamActionForm').emit('submit');
        await flush();
        assert.match(h.el('teamActionError').textContent, message);
        assert.equal(h.el('teamConfirmAction').disabled, true);
        assert.equal(h.el('teamCancelAction').textContent, '关闭并刷新');
        h.el('teamActionForm').emit('submit');
        h.el('teamCancelAction').emit('click');
        await flush();
        assert.equal(h.all('/cleanup/confirm').length, 1);
        assert.equal(h.all('/users/query').length, 2);
    }
});

test('a lost cleanup response recovers the original receipt without retrying the mutation', async () => {
    const h = harness({
        'POST /cleanup/preview': () => response({ id: 'receipt-preview', eligible: [sampleUser], skipped: [], used: 3, limit: 50 }),
        'POST /cleanup/confirm': () => Promise.reject(new TypeError('Lost response')),
        'GET /cleanup/receipt': () => response({ removed: 1, skipped: [], used: 2, limit: 50 })
    });
    await flush();
    selectFirst(h);
    h.el('previewCleanup').emit('click');
    await flush();
    h.el('teamActionForm').emit('submit');
    await flush();
    const [write] = h.all('/cleanup/confirm');
    const [receipt] = h.all('/cleanup/receipt');
    assert.equal(h.all('/cleanup/confirm').length, 1);
    const params = new URL(receipt.url, 'https://team.example.invalid').searchParams;
    assert.equal(params.get('id'), write.body.id);
    assert.equal(params.get('requestId'), write.body.requestId);
    assert.match(h.el('cleanupResultSummary').textContent, /实际清理 1 个账号/);
});

test('a restricted author does not masquerade as an administrator-hidden post and moderation sends the record version', async () => {
    const post = { id: 'sample-post', title: '样例召集', nickname: '样例队长', version: 6, state: 'hidden', ownerRestricted: true,
        moderationHidden: false, pinned: false, closesAt: '2027-02-08T10:05:00+08:00' };
    const h = harness({ 'GET /posts': () => response(page([post])),
        'POST /posts/sample-post/state': () => response({ item: { ...post, moderationHidden: true, version: 7 }, affected: 1 }) });
    h.el('postsTab').emit('click');
    await flush();
    const records = h.el('postsRecords');
    assert.match(records.textContent, /发布账号已限制/);
    assert.doesNotMatch(records.textContent, /管理员已下架/);
    find(records, node => node.tag === 'button' && node.textContent === '下架').emit('click');
    h.el('teamReason').value = '  样例处理原因  ';
    h.el('teamActionForm').emit('submit');
    await flush();
    assert.deepEqual(h.all('/posts/sample-post/state')[0].body, { action: 'hide', reason: '样例处理原因', expectedVersion: 6,
        requestId: '00000000-0000-4000-8000-000000000001' });
    assert.equal(h.all('/posts').length, 2);
});

test('report resolution requires a reason, cannot accidentally hide a post, and uses the report version', async () => {
    let report = { id: 'sample-report', type: 'application', objectId: 'sample-application', label: '样例召集', reason: '骚扰',
        notes: '<样例说明>', createdAt: '2027-02-08T10:05:00+08:00', version: 3, status: 'pending' };
    const h = harness({ 'GET /reports': () => response(page([report])), 'POST /reports/sample-report/resolve': () => {
        report = { ...report, version: 4, status: 'dismissed' };
        return response({ item: report, affected: 1 });
    } });
    h.el('reportsTab').emit('click');
    await flush();
    const records = h.el('reportsRecords');
    assert.match(records.textContent, /<样例说明>/);
    assert.doesNotMatch(records.textContent, /下架并结案/);
    find(records, node => node.tag === 'button' && node.textContent === '驳回').emit('click');
    h.el('teamReason').value = '   ';
    h.el('teamActionForm').emit('submit');
    assert.equal(h.all('/reports/sample-report/resolve').length, 0);
    assert.match(h.el('teamActionError').textContent, /请填写处理原因/);
    h.el('teamReason').value = '无法核实';
    h.el('teamActionForm').emit('submit');
    await flush();
    assert.deepEqual(h.all('/reports/sample-report/resolve')[0].body, { action: 'dismiss', reason: '无法核实', expectedVersion: 3,
        requestId: '00000000-0000-4000-8000-000000000001' });
    assert.match(records.textContent, /已驳回/);
    assert.doesNotMatch(records.textContent, /标记已处理/);
});

test('settings preserve an unsaved draft on conflict and use a fresh version after explicit reload', async () => {
    let current = settings;
    const h = harness({ 'GET /settings': () => response(current), 'PUT /settings': ({ body }) => {
        if (body.expectedVersion !== current.version) return response({ code: 'STATE_CHANGED', message: '资料已有变化。' }, 409);
        current = { ...current, limit: body.limit, version: current.version + 1 };
        return response(current);
    } });
    h.el('settingsTab').emit('click');
    await flush();
    current = { ...settings, limit: 60, version: 8 };
    h.el('limit').value = '40';
    h.el('teamSettingsForm').emit('input', h.el('limit'));
    h.el('teamSettingsForm').emit('submit');
    await flush();
    assert.match(h.el('settingsMessage').textContent, /输入保留/);
    assert.equal(h.el('limit').value, '40');
    assert.equal(h.el('saveTeamSettings').disabled, true);
    h.el('discardTeamSettings').emit('click');
    await flush();
    assert.equal(h.el('limit').value, 60);
    h.el('limit').value = '55';
    h.el('teamSettingsForm').emit('input', h.el('limit'));
    h.el('teamSettingsForm').emit('submit');
    await flush();
    const saves = h.all('/settings').filter(call => call.method === 'PUT');
    assert.equal(saves[1].body.expectedVersion, 8);
    assert.equal(saves[1].body.registerOpen, false);
    assert.match(h.el('settingsMessage').textContent, /广场设置已保存/);
});

test('service errors are not empty states and 401 delegates to the original admin login without a write', async () => {
    const h = harness({ 'GET /overview': () => response({ code: 'UNAVAILABLE', message: '广场暂不可用。' }, 503),
        'GET /csrf': () => response(null, 401) });
    await flush();
    assert.match(h.el('overviewMessage').textContent, /无法读取账号概况/);
    assert.equal(h.el('retryOverview').hidden, false);
    assert.doesNotMatch(h.el('usersMessage').textContent, /没有符合/);
    assert.deepEqual(h.redirects, ['/admin/login']);
    assert.equal(h.all('/users/query').length, 0);
});
