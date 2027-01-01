import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const script = readFileSync(new URL('../../BgiCoordinatorServer/wwwroot/control-room-special.js', import.meta.url), 'utf8');
const flush = () => new Promise(resolve => setImmediate(resolve));

class Element {
    constructor(tag, document) {
        Object.assign(this, { tag, document, children: [], attrs: {}, dataset: {}, listeners: {}, parent: null, text: '', checked: false });
    }
    get textContent() { return this.text + this.children.map(child => child.textContent).join(''); }
    set textContent(value) { this.replaceChildren(); this.text = String(value); }
    get isConnected() { return this.tag === 'body' || this.parent?.isConnected === true; }
    get childElementCount() { return this.children.length; }
    setAttribute(key, value) { this.attrs[key] = value; }
    addEventListener(event, listener) { this.listeners[event] = listener; }
    append(...children) { for (const child of children) { child.remove(); child.parent = this; this.children.push(child); } }
    replaceChildren() { for (const child of this.children) child.parent = null; this.children = []; this.text = ''; }
    remove() { if (this.parent) this.parent.children = this.parent.children.filter(child => child !== this); this.parent = null; }
    showModal() { this.open = true; }
    close() { this.open = false; }
    focus() { this.document.activeElement = this; }
    querySelectorAll(tag) { return this.children.flatMap(e => [...(e.tag === tag ? [e] : []), ...e.querySelectorAll(tag)]); }
    click() { if (!this.disabled && !this.hidden) return this.listeners.click?.(); }
    change(checked) { if (!this.disabled) { this.checked = checked; this.listeners.change?.(); } }
}
const live = (id, online = true) => ({ playerUid: id, playerName: id === 'a' ? '<甲>' : id,
    clientInstanceId: id + '-instance', machineId: id + '-machine', connectionId: id + '-connection', online });
const members = [live('a'), live('b'), live('c', false)];
const purchase = {
    roomCode: 'ROOM-A', roomType: 'purchase', live: true, summary: '等待轮次', mainUids: ['a', 'b'], canRun: true,
    members: [{ uid: 'a', name: '<甲>', role: '主号', status: '已登记排队', online: true },
        { uid: 'b', name: '乙', role: '主号', status: '顺延待补轮', online: true },
        { uid: 'c', name: '丙', role: '占位小号', status: '已占位', online: false }], queue: ['b', 'a']
};
const pot = { roomCode: 'ROOM-P', roomType: 'pot', live: true, summary: '等待主号上线或一键罐子', mainUids: ['a'],
    canRun: true, canOnline: true, selfUid: 'a' };
const chuan = { roomCode: 'ROOM-C', roomType: 'chuansan', live: true, summary: '小号世界 1/3 · 等待全员入队', canRun: true };

function harness(t, init = purchase, options = {}) {
    const calls = [], operations = [];
    const document = { createElement: tag => new Element(tag, document), activeElement: null };
    document.body = document.createElement('body');
    const container = document.createElement('main');
    document.body.append(container);
    const session = { ready: true, state: init, members: structuredClone(members), pending: null, checks: 0 };
    const ctx = vm.createContext({ document, window: {}, setInterval: () => 1, clearInterval() {} });
    vm.runInContext(script, ctx, { filename: 'control-room-special.js' });
    const confirm = (payload, detail) => ({ status: 'ok', revision: 'original-confirmation', data: { roomCode: payload.roomCode,
        roomType: session.state.roomType, action: payload.action, expiresAtMs: 12345, detail } });
    async function defaultRead(payload) {
        if (payload == null) return { status: 'ok', data: structuredClone(session.state) };
        const ms = payload.selectedUids.map(uid => ({ uid, name: uid === 'a' ? '<甲>' : uid, binding: '绑定 A', bulkRoute: '收尾额外A', waitingTask: '等待任务甲' }));
        if (payload.action === 'purchase.start') return confirm(payload, { members: ms });
        if (payload.action === 'purchase.endWait') return confirm(payload, { members: [{ uid: 'c', name: '丙' }], waitUntilUtc: '2026-12-15T12:00:00Z' });
        if (payload.action === 'pot.start' || payload.action === 'pot.online') return confirm(payload,
            { limit: 6, mainWorlds: true, holderWorlds: true, members: ms.length ? ms : [{ uid: 'a', name: '甲' }] });
        return confirm(payload, { partySize: 4, holdersPerGroup: 3, holderWorlds: 3, mainWorlds: true, holdersFollow: false, members: [{ uid: 'a', name: '甲' }] });
    }
    const widget = ctx.window.webRoomSpecial.mount(container, {
        ready: () => session.ready, members: () => session.members, selectedUids: () => options.selected ?? [],
        read(operation, payload) {
            calls.push(structuredClone({ operation, payload }));
            return options.read ? options.read(operation, payload, defaultRead, session) : defaultRead(payload);
        },
        async operate(operation, payload, opts) {
            const request = { operation, payload: structuredClone(payload), revision: opts.expectedRevision };
            operations.push(request);
            return options.operate?.(request, session) ?? { status: 'ok', message: '服务端已受理，等待实际执行' };
        },
        pending: () => session.pending,
        async reconcile() { session.checks++; session.pending = null; return { status: 'ok', message: '原请求已核对' }; }
    });
    t.after(() => widget.dispose());
    const dialog = () => document.body.querySelectorAll('dialog')[0] ?? null;
    const byText = (text, root = container) => root.querySelectorAll('button').find(e => e.textContent === text);
    const checkbox = key => container.querySelectorAll('input').find(e => e.dataset.specialKey === 'main:' + key);
    const confirmButton = () => dialog()?.querySelectorAll('button').at(-1);
    return { calls, operations, session, widget, container, document, dialog, byText, checkbox, confirmButton };
}

test('shows the server purchase order, literal member names, and exact one-click options', async t => {
    const h = harness(t, purchase, { selected: ['a', 'outside'] });
    await flush();
    const order = h.container.querySelectorAll('ol')[0];
    assert.deepEqual(order.children.map(e => e.textContent), ['乙（b）', '<甲>（a）']);
    assert.match(h.container.textContent, /已登记排队/);
    assert.equal(h.container.querySelectorAll('甲').length, 0);
    assert.equal(h.checkbox('a').checked, true);
    assert.equal(h.checkbox('b').checked, false);
    await h.byText('一键团购').click();
    assert.equal(h.operations.length, 0);
    assert.equal(h.document.activeElement.textContent, '取消');
    const details = h.dialog();
    assert.match(details.textContent, /绑定 A/);
    assert.match(details.textContent, /等待任务甲/);
    const [waiting, completion] = details.querySelectorAll('input');
    assert.equal(waiting.checked, false); // Default unchecked; no automatic waiting/completion steps.
    assert.equal(completion.checked, false);
    waiting.checked = true;
    completion.checked = false;
    await h.confirmButton().click();
    assert.deepEqual(h.operations, [{ operation: 'room.special.run', revision: 'original-confirmation', payload: {
        action: 'purchase.start', roomCode: 'ROOM-A', selectedUids: ['a'], expiresAtMs: 12345,
        runWaitingTask: true, runCompletionAction: false } }]);
    assert.match(h.container.textContent, /受理，等待实际执行/);
});

test('old purchase view displays an unordered list and exact final wait is a separate confirmation', async t => {
    const h = harness(t, { ...purchase, queue: null, waiting: ['b', 'a'], canEndWait: true,
        finalWait: { batchId: 'batch-old', mainUids: ['c'], waitUntilUtc: '2026-12-15T12:00:00Z' } });
    await flush();
    assert.equal(h.container.querySelectorAll('ol').length, 0);
    assert.match(h.container.textContent, /服务器未提供顺序/);
    await h.byText('结束本批离线等待').click();
    assert.match(h.dialog().textContent, /丙（c）.*本批未执行/);
    h.byText('取消', h.dialog()).click();
    assert.equal(h.dialog(), null);
    assert.equal(h.operations.length, 0);
    await h.byText('结束本批离线等待').click();
    await h.confirmButton().click();
    assert.deepEqual(h.operations[0].payload, { action: 'purchase.endWait', roomCode: 'ROOM-A', selectedUids: [], expiresAtMs: 12345 });
});

test('changed, ambiguous, or offline selected source cannot apply an old confirmation', async t => {
    for (const change of [players => players.push({ ...live('a'), clientInstanceId: 'duplicate' }),
        players => { players[0].machineId = 'other-machine'; }, players => { players[0].online = false; }]) {
        const h = harness(t, purchase, { selected: ['a'] });
        await flush();
        await h.byText('一键团购').click();
        const yes = h.confirmButton();
        change(h.session.members);
        await yes.click();
        assert.equal(h.operations.length, 0);
        assert.match(h.container.textContent, /执行端已变化/);
    }
});

test('disconnect and disposal invalidate a pending original confirmation response', async t => {
    let release;
    const h = harness(t, purchase, { selected: ['a'], read(operation, payload, fallback) {
        return payload ? new Promise(resolve => { release = () => resolve(fallback(payload)); }) : fallback(payload);
    } });
    await flush();
    const pending = h.byText('一键团购').click();
    h.session.ready = false;
    await h.widget.refresh();
    h.session.ready = true;
    h.session.state = pot;
    release();
    await pending;
    assert.equal(h.dialog(), null);
    assert.equal(h.operations.length, 0);
    await h.widget.refresh(true);
    assert.ok(h.byText('上线罐子'));
    const next = h.byText('上线罐子').click();
    h.widget.dispose();
    release();
    await next;
    assert.equal(h.dialog(), null);
    assert.equal(h.container.children.length, 0);
});

test('pot selection and self-only online use separate actions and confirmations', async t => {
    const h = harness(t, pot);
    await flush();
    assert.equal(h.byText('一键罐子').disabled, true);
    await h.byText('上线罐子').click();
    assert.match(h.dialog().textContent, /只登记所显示主号/);
    await h.confirmButton().click();
    await flush();
    assert.equal(h.operations[0].payload.action, 'pot.online');
    assert.deepEqual(h.operations[0].payload.selectedUids, []);
    h.checkbox('a').change(true);
    await h.byText('一键罐子').click();
    assert.match(h.dialog().textContent, /主号和小号世界.*最多 6 个/);
    await h.confirmButton().click();
    assert.equal(h.operations[1].payload.action, 'pot.start');
    assert.deepEqual(h.operations[1].payload.selectedUids, ['a']);
});

test('ChuanSan uses executor-configured mains and an unknown result only queries the original receipt', async t => {
    const h = harness(t, chuan, { operate(_req, session) {
        session.pending = { id: 'original-op' };
        return { status: 'unknown', message: '原请求待核对' };
    } });
    await flush();
    assert.match(h.container.textContent, /小号世界 1\/3/);
    await h.byText('一键传三').click();
    assert.match(h.dialog().textContent, /固定 4 人.*小号世界目标 3/);
    await h.confirmButton().click();
    await flush();
    assert.equal(h.operations[0].payload.action, 'chuansan.start');
    assert.deepEqual(h.operations[0].payload.selectedUids, []);
    assert.equal(h.byText('一键传三').disabled, true);
    await h.byText('核对上次操作').click();
    assert.equal(h.session.checks, 1);
    assert.equal(h.operations.length, 1);
    assert.match(h.container.textContent, /原请求已核对/);
});

test('changed room response and malformed action confirmation fail closed', async t => {
    const h = harness(t, pot, { read(operation, payload, fallback) {
        return payload ? { status: 'ok', revision: 'not-from-original', data: { roomCode: 'WRONG', roomType: 'pot', action: 'pot.online', expiresAtMs: 12345 } }
            : fallback(payload);
    } });
    await flush();
    await h.byText('上线罐子').click();
    assert.equal(h.dialog(), null);
    assert.equal(h.operations.length, 0);
    assert.match(h.container.textContent, /未取得本次操作的确认内容/);
});
