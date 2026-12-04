import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const read = name => readFileSync(new URL(`../../BgiCoordinatorServer/wwwroot/${name}`, import.meta.url), 'utf8');
const labels = ['实时房间', '历史与日志', '锄地总结', '线路管理', '房间管理'];
const destinations = ['/admin/hoeing', '/admin/hoeing?view=history', '/admin/hoeing?view=summary', '/admin/routes', '/admin/room-management'];

// All three authenticated documents must expose the same five entries, in the same order,
// even before their page-specific scripts run.
for (const [page, active] of [['admin-monitor', 0], ['admin-routes', 3], ['admin-room-management', 4]]) {
    test(`${page} exposes the complete ordered navigation and shared styling`, () => {
        const html = read(`${page}.html`);
        assert.match(html, /class="(?:app|route-app) admin-shell"/);
        assert.match(html, /href="\/admin-sidebar\.css\?v=[^"]+"/);
        const nav = html.match(/<nav\b[^>]*class="navigation"[^>]*>([\s\S]*?)<\/nav>/)[1];
        const entries = [...nav.matchAll(/<(a|button)\b([^>]*)>([^<]+)<\/\1>/g)];
        assert.deepEqual(entries.map(entry => entry[3]), labels);
        assert.deepEqual(entries.map((entry, index) => /aria-(?:current="page"|pressed="true")/.test(entry[2]) ? index : -1).filter(index => index >= 0), [active]);
        for (let index = 0; index < entries.length; index++) {
            const [, tag, attributes] = entries[index];
            if (page === 'admin-monitor' && index < 3) {
                assert.equal(tag, 'button');
                assert.match(attributes, new RegExp(`id="${['live', 'history', 'summary'][index]}Tab"`));
            } else {
                assert.equal(tag, 'a');
                assert.equal(attributes.match(/href="([^"]+)"/)[1], destinations[index]);
            }
        }
    });
}

// Run the actual monitor initialization and setView implementation with only the DOM
// and data-loading operations stubbed. No requests are sent to a real server.
function openMonitor(search) {
    let url = new URL('https://example.test/admin/hoeing' + search);
    const elements = new Map(), calls = [];
    const element = id => {
        if (!elements.has(id)) elements.set(id, {
            value: '', hidden: false, attrs: {}, listeners: {},
            add() {}, addEventListener(type, callback) { this.listeners[type] = callback; },
            setAttribute(name, value) { this.attrs[name] = value; }
        });
        return elements.get(id);
    };
    element('liveTab').attrs['aria-pressed'] = 'true';
    element('historyTab').attrs['aria-pressed'] = 'false';
    element('summaryTab').attrs['aria-pressed'] = 'false';
    const context = vm.createContext({
        document: { getElementById: element },
        location: { get search() { return url.search; }, get href() { return url.href; } },
        history: { replaceState(_state, _title, next) { url = new URL(next); } },
        URL, URLSearchParams, Option: class {}, window: { addEventListener() {} }, setInterval() {}, calls
    });
    vm.runInContext(read('admin-monitor-ui.js'), context);
    vm.runInContext(`
        render = () => calls.push('render');
        load = () => calls.push('live');
        loadDaily = () => calls.push('history');
        function loadArchive() { calls.push('archive'); }
        function loadSummary() { calls.push('summary'); }
        function initSummary() {}
        function beijingMinute() { return '2026-12-05T12:00'; }
        function downloadLogs() {}
        const rangeControls = [];
    `, context);
    vm.runInContext(read('admin-monitor-events.js'), context);
    return { element, calls, get url() { return url; }, click(id) { element(id).listeners.click(); } };
}

for (const [search, active] of [['', 'live'], ['?view=history', 'history'], ['?view=summary', 'summary'], ['?view=unknown', 'live']]) {
    test(`monitor opens ${active} for ${search || 'the default URL'}`, () => {
        const monitor = openMonitor(search);
        for (const view of ['live', 'history', 'summary']) {
            assert.equal(monitor.element(`${view}Tab`).attrs['aria-pressed'], String(view === active));
        }
        assert.ok(monitor.calls.includes(active));
        if (active !== 'history') assert.ok(!monitor.calls.includes('history'));
        if (active !== 'summary') assert.ok(!monitor.calls.includes('summary'));
    });
}

test('switching monitor tabs updates the deep link without leaving stale selected state', () => {
    const monitor = openMonitor('?view=summary');
    monitor.click('historyTab');
    assert.equal(monitor.url.searchParams.get('view'), 'history');
    assert.equal(monitor.element('historyTab').attrs['aria-pressed'], 'true');
    assert.equal(monitor.element('summaryTab').attrs['aria-pressed'], 'false');
    monitor.click('liveTab');
    assert.equal(monitor.url.searchParams.has('view'), false);
    assert.equal(monitor.element('liveTab').attrs['aria-pressed'], 'true');
    assert.equal(monitor.element('historyTab').attrs['aria-pressed'], 'false');
});
