import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../BgiCoordinatorServer/wwwroot/control-room-group-config.js', import.meta.url), 'utf8');
const GET = 'room.groupConfig.get';
const SAVE = 'room.groupConfig.save';
const identity = { uid: 'member-1', instanceId: 'instance-a', machineId: 'machine-a', name: '甲' };
const groupReply = (groupName, values = { enabled: true, autoPickEnabled: true, mainAvatarIndex: '', useGadgetIntervalMs: 0 }, extra = {}) => ({
    status: 'ok', revision: 'rev-one', data: { ...identity, groupName, canWrite: true, values, ...extra }
});
const listReply = groups => ({ status: 'ok', data: { ...identity, groups } });
const turn = () => new Promise(resolve => setImmediate(resolve));

function fixture() {
    let ready = true, room = 'ROOM-1', confirm = true;
    const load = [], save = [];
    const queue = (list, operation, payload, options) => new Promise((resolve, reject) => {
        list.push({ operation, payload, options, resolve, reject });
    });
    class Element {
        children = [];
        attributes = {};
        events = new Map();
        disabled = false;
        value = '';
        checked = false;
        ownText = '';
        constructor(tagName) { this.tagName = tagName; }
        append(...nodes) { for (const node of nodes) { node.parent = this; this.children.push(node); } }
        add(node) { this.append(node); }
        replaceChildren(...nodes) { for (const node of this.children) node.parent = null; this.children = []; this.append(...nodes); }
        remove() { if (this.parent) this.parent.children = this.parent.children.filter(node => node !== this); this.parent = null; }
        setAttribute(name, value) { this.attributes[name] = value; }
        addEventListener(name, listener) { this.events.set(name, listener); }
        dispatch(name) { return this.events.get(name)?.({ preventDefault() {} }); }
        focus() { document.activeElement = this; }
        reportValidity() { this.focus(); }
        set textContent(text) { this.ownText = text; this.replaceChildren(); }
        get textContent() { return this.ownText + this.children.map(node => node.textContent).join(''); }
        get valueAsNumber() { return this.value ? Number(this.value) : NaN; }
        get isConnected() { return this === document.body || this.parent?.isConnected === true; }
        all() { return [this, ...this.children.flatMap(child => child.all())]; }
    }
    class Option extends Element {
        constructor(text, value) { super('option'); this.textContent = text; this.value = value; }
    }
    const document = { body: new Element('body'), createElement: tag => new Element(tag) };
    document.activeElement = document.body;
    const window = {};
    vm.runInNewContext(source, { window, document, Option, confirm: () => confirm });
    const target = { ...identity };
    const view = window.webRoomGroupConfig.mount(document.body, {
        target, ready: () => ready, roomCode: () => room,
        read: (...args) => queue(load, ...args), operate: (...args) => queue(save, ...args),
    });
    const find = predicate => document.body.all().find(predicate);
    const select = () => find(el => el.tagName === 'select');
    const form = () => find(el => el.tagName === 'form');
    const input = name => find(el => el.name === name);
    const button = text => find(el => el.tagName === 'button' && el.textContent === text);
    const status = () => find(el => el.attributes.role === 'status').textContent;
    const choose = name => { select().value = name; return select().dispatch('change'); };
    const toggle = name => { const control = input(name); control.checked = !control.checked; form().dispatch('input'); };
    const flushList = async groups => { load[0].resolve(listReply(groups)); await turn(); };
    const openGroup = async (reply, name = '目标配置组') => { await flushList([name]); load[1].resolve(reply ?? groupReply(name)); await turn(); };
    return { document, target, view, load, save, select, form, input, button, status, choose, toggle, flushList, openGroup,
        setReady(value) { ready = value; view.refresh(); }, setRoom(value) { room = value; view.refresh(); },
        setConfirm(value) { confirm = value; } };
}
const plain = value => JSON.parse(JSON.stringify(value));

test('reads groups from selected executor and submits only changed allowlisted fields with latest revision', async () => {
    const f = fixture();
    assert.equal(f.load[0].operation, GET);
    assert.equal(f.load[0].payload, undefined);
    assert.match(f.status(), /正在.*读取/);
    const group = '<img src=x onerror=alert(1)>';
    await f.flushList([group, '另一个组']);
    assert.equal(f.select().children[1].textContent, group);
    assert.equal(f.load.length, 1);
    const opened = f.choose(group);
    assert.deepEqual(plain(f.load[1].payload), { groupName: group });
    f.load[1].resolve(groupReply(group, { autoPickEnabled: true, mainAvatarIndex: '', useGadgetIntervalMs: 1000,
        shellConfig: { command: 'not-a-field' }, unknown: 'not-a-field' }));
    await opened;
    assert.equal(f.input('shellConfig'), undefined);
    assert.equal(f.input('unknown'), undefined);
    assert.doesNotMatch(f.document.body.textContent, /not-a-field/);
    assert.equal(f.button('保存配置组设置').disabled, true);
    f.toggle('autoPickEnabled');
    f.input('mainAvatarIndex').value = '3';
    const saving = f.form().dispatch('submit');
    assert.equal(f.save[0].operation, SAVE);
    assert.deepEqual(plain(f.save[0].payload), { groupName: group, changes: { autoPickEnabled: false, mainAvatarIndex: '3' } });
    assert.equal(f.save[0].options.expectedRevision, 'rev-one');
    f.save[0].resolve({ ...groupReply(group, { autoPickEnabled: false, mainAvatarIndex: '3', useGadgetIntervalMs: 1000 }), revision: 'rev-two' });
    await saving;
    assert.match(f.status(), /已读回/);
    assert.equal(f.button('保存配置组设置').disabled, true);
    f.input('useGadgetIntervalMs').value = '2500';
    const again = f.form().dispatch('submit');
    assert.equal(f.save[1].options.expectedRevision, 'rev-two');
    assert.deepEqual(plain(f.save[1].payload.changes), { useGadgetIntervalMs: 2500 });
    f.save[1].resolve({ status: 'rejected', message: '原生配置修订已变化，请重新读取。' });
    await again;
    assert.match(f.status(), /原生配置修订已变化/);
    assert.equal(f.button('保存配置组设置').disabled, true);
});

test('invalid number is not sent and protected groups remain read-only', async () => {
    const f = fixture();
    await f.openGroup();
    f.input('useGadgetIntervalMs').value = '600001';
    await f.form().dispatch('submit');
    assert.match(f.status(), /0–600000/);
    assert.equal(f.save.length, 0);
    assert.equal(f.document.activeElement, f.input('useGadgetIntervalMs'));
    const readOnly = fixture();
    await readOnly.openGroup(groupReply('目标配置组', { enabled: true }, {canWrite: false, readOnlyReason: '执行中的配置组只读'}));
    assert.match(readOnly.document.body.textContent, /执行中的配置组只读/);
    assert.equal(readOnly.button('保存配置组设置'), undefined);
    await readOnly.form().dispatch('submit');
    assert.equal(readOnly.save.length, 0);
});

test('disconnect and reconnect discard stale replies and drafts, even for the same saved names', async () => {
    const f = fixture();
    await f.flushList(['目标配置组']);
    f.setReady(false);
    assert.equal(f.select().disabled, true);
    assert.match(f.status(), /连接未确认/);
    f.setReady(true);
    assert.equal(f.load.length, 3);
    f.load[1].resolve(groupReply('目标配置组'));
    await turn();
    assert.equal(f.form(), undefined);
    f.load[2].resolve(listReply(['新配置组']));
    await turn();
    f.load[3].resolve(groupReply('新配置组'));
    await turn();
    assert.equal(f.select().value, '新配置组');
    f.toggle('enabled');
    f.setRoom('ROOM-2');
    assert.equal(f.form(), undefined);
    assert.equal(f.save.length, 0);
});

test('rejects a response from a different owner/instance and never treats misbound save readback as success', async () => {
    const f = fixture();
    await f.openGroup(groupReply('目标配置组', undefined, { instanceId:'another-instance' }));
    assert.equal(f.form(), undefined);
    assert.match(f.status(), /不属于/);
    const g = fixture();
    await g.openGroup();
    g.toggle('enabled');
    const pending = g.form().dispatch('submit');
    g.save[0].resolve(groupReply('目标配置组')); // 'ok' but returns the original field value
    await pending;
    assert.match(g.status(), /未确认.*不会自动重发/);
    await g.form().dispatch('submit');
    assert.equal(g.save.length, 1);
});

test('does not auto-retry an uncertain mutation and restores original group on cancelled discard', async () => {
    const f = fixture();
    await f.flushList(['原组', '另一个组']);
    let opening = f.choose('原组');
    f.load[1].resolve(groupReply('原组'));
    await opening;
    f.toggle('enabled');
    f.setConfirm(false);
    await f.choose('另一个组');
    assert.equal(f.select().value, '原组');
    assert.equal(f.load.length, 2);
    let waiting = f.form().dispatch('submit');
    f.save[0].resolve({ status: 'unknown', message: 'transport interrupted' });
    await waiting;
    assert.equal(f.button('保存配置组设置').disabled, true);
    assert.match(f.status(), /不会自动重发/);
    await f.form().dispatch('submit');
    assert.equal(f.save.length, 1);
    f.view.dispose();
    assert.equal(f.form(), undefined);
});
