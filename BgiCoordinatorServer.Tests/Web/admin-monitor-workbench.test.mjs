import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const source = readFileSync(new URL('../../BgiCoordinatorServer/wwwroot/admin-monitor-ui.js', import.meta.url), 'utf8');

// Exercise the production request lifecycle without duplicating its implementation or
// needing a browser. Rendering is observed separately; these checks concern stale data.
function harness(mode = 'live') {
    let now = 0, nextTimer = 0;
    const timers = new Map(), elements = new Map(), requests = [], clipboard = [], logRequests = [];
    const element = id => {
        if (!elements.has(id)) elements.set(id, {
            value: id === 'historyDate' ? '2026-10-29' : '', textContent: '', hidden: false,
            options: [], replaceChildren(...options) { this.options = options; },
            add(option) { this.options.push(option); }, close() {}
        });
        return elements.get(id);
    };
    const schedule = (callback, delay) => {
        const id = ++nextTimer;
        timers.set(id, { at: now + delay, callback });
        return id;
    };
    const context = vm.createContext({
        document: { getElementById: element, createElement() { return { listeners: {}, addEventListener(type, callback) { this.listeners[type] = callback; } }; } },
        openLogs(code, date, selection, label) { logRequests.push({ code, date, selection, label }); },
        setLogRange(start, end) { logRequests.push({ start, end }); },
        navigator: { clipboard: { async writeText(text) { clipboard.push(text); } } },
        fetch(url, options) {
            return new Promise((resolve, reject) => requests.push({
                url, options, resolve(data) { resolve({ ok: true, status: 200, json: async () => data }); }, reject
            }));
        },
        Option: class { constructor(text, value) { this.text = text; this.value = value; } },
        URLSearchParams, AbortController,
        AbortSignal: { timeout(delay) { const controller = new AbortController(); schedule(() => controller.abort(), delay); return controller.signal; } },
        setTimeout: schedule, clearTimeout: id => timers.delete(id),
        location: { replace() { assert.fail('successful test response must not redirect to login'); } }
    });
    vm.runInContext(source, context, { filename: 'admin-monitor-ui.js' });
    vm.runInContext(`
        view = ${JSON.stringify(mode)};
        function beijingMinute(time = Date.parse('2026-10-29T04:00:00Z')) { return new Date(time + 8 * 3600000).toISOString().slice(0, 16); }
        globalThis.renderCount = 0;
        render = () => { globalThis.renderCount++; };
        globalThis.api = {
            load, loadDaily, saveRoomNote, copyRoomCode, liveFilter, entries, purchaseHistoryLogButton, purposeLabel, liveRoomActive,
            purchaseRoomState, purchaseHostText, purchaseSummaryText, purchaseStateText, purchaseLiveState, purchaseMemberNotes, currentTaskText,
            editRoom(code) { activeNoteCode = code; },
            seedHistory(data) { dailySnapshot = data; selected.history = 'history:OLD001'; },
            inspect() { return { snapshot, dailySnapshot, historyLoading, liveLoading, selectedHistory: selected.history, renderCount }; }
        };
    `, context);
    return {
        api: context.api, requests, element, clipboard, logRequests,
        setDate(value) { element('historyDate').value = value; },
        advance(milliseconds) {
            now += milliseconds;
            for (const [id, timer] of [...timers]) if (timer.at <= now) { timers.delete(id); timer.callback(); }
        }
    };
}

const liveData = count => ({ capturedAtUtc: '2026-10-29T01:00:00Z', connectedControlRoomCount: count,
    connectedControlMemberCount: count * 4, totalRoomCount: count, startedRoomCount: 1, controlRooms: [], rooms: [] });
const historyData = date => ({ date, dates: [date], rooms: [], unlinkedRooms: [], warnings: [] });

function purchaseRoom(ended = false) {
    const members = [
        { uid: 'A', name: '主号甲', online: false, purchase: { uid: 'A', role: 'main', state: ended ? 'Succeeded' : 'Finishing', wholesale: 'A' } },
        { uid: 'B', name: '主号乙', online: true, taskRunning: true, currentTaskName: '等待期间普通任务', purchase: { uid: 'B', role: 'main', state: ended ? 'Succeeded' : 'Waiting', wholesale: 'A' } },
        { uid: 'C', name: '主号丙', online: true, taskRunning: null, purchase: { uid: 'C', role: 'main', state: ended ? 'Failed' : 'Collecting' } },
        { uid: 'D', name: '主号丁', online: false, purchase: { uid: 'D', role: 'main', state: 'SkippedWholesaleB', wholesale: 'B', completionActionRequested: true } },
        { uid: 'X', name: '小号甲', online: true, purchase: { uid: 'X', role: 'holder', state: 'Positioned' } }
    ];
    return { purpose: 'purchase', onlineCount: 3, members, autoHoeingRunning: true, // Busy UI must not borrow this legacy hoeing flag.
        purchase: { batchId: 'batch', ended, batchStartedAtUtc: '2026-10-29T01:00:00Z', currentHostUid: ended ? null : 'C',
            currentRoundId: ended ? null : 'batch:2', members: members.map(m => m.purchase) },
        purchaseSummary: ended ? { mainCount: 4, settledCount: 4, completedCount: 2, skippedCount: 1, abnormalCount: 1, cancelledCount: 0, pendingCount: 0 }
            : { mainCount: 4, settledCount: 1, completedCount: 0, skippedCount: 1, abnormalCount: 0, cancelledCount: 0, pendingCount: 3 } };
}

test('ChuanSan rooms keep their purpose and never borrow hoeing execution status', () => {
    const { api, element } = harness();
    const room = { purpose: 'chuansan', onlineCount: 1, autoHoeingRunning: true };
    const entry = { type: 'control', room };
    element('filter').value = 'all';
    element('roomType').value = 'hoeing';
    assert.equal(api.liveFilter(entry), false);
    element('roomType').value = 'chuansan';
    assert.equal(api.purposeLabel(room), '传三');
    assert.equal(api.liveFilter(entry), true);
    assert.equal(api.liveRoomActive(entry), false);
    element('filter').value = 'started';
    assert.equal(api.liveFilter(entry), false);
});

test('purchase card keeps the current holder-group host distinct from prior cleanup and skipped members', () => {
    const { api } = harness(), room = purchaseRoom();
    assert.deepEqual(Array.from(api.purchaseRoomState(room)), ['占位组服务中', 'running']);
    assert.match(api.purchaseHostText(room), /主号丙.*第 2 轮/);
    assert.equal(api.purchaseStateText(room.members[0].purchase), '独立收尾');
    assert.equal(api.purchaseStateText(room.members[3].purchase), '无需团购（批发B）');
    assert.match(api.purchaseSummaryText(room), /主号结清 1 \/ 4.*实际完成 0.*批发B跳过 1/);
    assert.equal(api.currentTaskText(room.members[1]), '等待期间普通任务');
    assert.equal(api.currentTaskText(room.members[2]), '任务状态待确认');
    assert.equal(api.currentTaskText(room.members[0]), '—');
    assert.deepEqual(Array.from(api.purchaseMemberNotes(room.members[3].purchase)), ['批发收尾：额外B', '后动作已请求']);
    const ended = purchaseRoom(true);
    assert.deepEqual(Array.from(api.purchaseRoomState(ended)), ['上一批已结清', 'finished']);
    assert.match(api.purchaseSummaryText(ended), /^上一批 · /);
    assert.doesNotMatch(api.purchaseSummaryText({ ...ended, purpose: undefined }), /上一批/);
    assert.match(api.purchaseSummaryText(ended), /实际完成 2.*批发B跳过 1.*异常\/未执行 1/);
});

test('manual purchase counts participants separately and does not claim a requested follow-up completed', () => {
    const { api } = harness(), room = purchaseRoom(true);
    room.purchaseSummary = {roomMainCount: 4, mainCount: 3, settledCount: 3, pendingCount: 0,
        completedCount: 1, skippedCount: 0, partialCount: 1, failedCount: 0, notExecutedCount: 1, cancelledCount: 0};
    const summary = api.purchaseSummaryText(room);
    assert.match(summary, /房间主号 4 · 本批参与 3 · 已结清 3 · 未结清 0/);
    assert.match(summary, /采集成功 1.*部分完成 1.*未执行 1.*后动作已请求 1 人，实际完成待确认/);
});

test('a live holder is not classified by the last batch or just by the transport', () => {
    const { api } = harness();
    const holder = { online: true, purchase: { role: 'holder', state: 'offline' } };
    for (const [purchaseReadiness, label] of [['ready','已报名待命'], ['resetPending','等待执行重置'],
        ['awaitingOnline','等待上线确认'], ['withdrawn','未报名/已撤回'], ['releasePending','等待原轮释放']])
        assert.equal(api.purchaseLiveState({ ...holder, purchaseReadiness }), label);
    assert.equal(api.purchaseLiveState({ ...holder, purchaseReadiness: 'ready', online: false }), '等待重连');
    assert.equal(api.purchaseStateText(holder.purchase), '未报名/已撤回');
    const main = { online: true, purchaseReadiness: 'idle', purchase: { role: 'main', state: 'Cancelled', reason: 'manual_stop' } };
    assert.equal(api.purchaseLiveState(main), '待报名');
    assert.equal(api.purchaseStateText(main.purchase), '已取消');
});

test('purpose and purchase status filters preserve existing control/world and hoeing semantics', () => {
    const h = harness(), old = { type: 'control', room: { autoHoeingRunning: true, onlineCount: 1 } },
        world = { type: 'game', room: { status: 'started', onlineCount: 1 } },
        purchase = { type: 'control', room: purchaseRoom() }, ended = { type: 'control', room: purchaseRoom(true) };
    const choose = (type, filter) => { h.element('roomType').value = type; h.element('filter').value = filter; };
    const matching = (...entries) => entries.filter(entry => h.api.liveFilter(entry));
    choose('control', 'all');
    assert.deepEqual(matching(old, world, purchase), [old, purchase]);
    choose('game', 'all');
    assert.deepEqual(matching(old, world, purchase), [world]);
    choose('hoeing', 'all');
    assert.deepEqual(matching(old, world, purchase), [old, world]);
    choose('purchase', 'all');
    assert.deepEqual(matching(old, world, purchase, ended), [purchase, ended]);
    choose('all', 'started');
    assert.deepEqual(matching(old, world, purchase, ended), [old, world]);
    choose('all', 'purchaseActive');
    assert.deepEqual(matching(old, world, purchase, ended), [purchase]);
    choose('all', 'purchaseEnded');
    assert.deepEqual(matching(old, world, purchase, ended), [ended]);
    choose('all', 'today');
    assert.deepEqual(matching(purchase, ended), [purchase, ended]);
    ended.room.purchase.batchStartedAtUtc = '2026-10-28T01:00:00Z';
    assert.deepEqual(matching(purchase, ended), [purchase]);
    ended.room.purchase.batchEndedAtUtc = '2026-10-29T03:00:00Z';
    assert.deepEqual(matching(purchase, ended), [purchase, ended]);
});

test('purchase history keeps its own room/batch selection even when the same code has hoeing history', () => {
    const h = harness('history');
    const old = { code: 'TEAM01', hoeing: { runs: [{ id: 'old-run', members: [{ uid: 'old-user' }] }] }, worlds: [] };
    const purchase = { code: 'TEAM01', batches: [{ view: { ...purchaseRoom(true).purchase, batchId: 'purchase-batch' }, endedAtUtc: '2026-10-29T03:00:00Z' }] };
    h.api.seedHistory({ ...historyData('2026-10-29'), rooms: [old], purchaseRooms: [purchase], unlinkedRooms: ['OTHER1'] });
    const keys = () => Array.from(h.api.entries(), entry => entry.key);
    assert.deepEqual(keys(), ['history:TEAM01', 'purchase-history:TEAM01', 'unlinked']);
    h.element('search').value = 'purchase-batch';
    assert.deepEqual(keys(), ['purchase-history:TEAM01']);
    h.element('search').value = 'old-user';
    assert.deepEqual(keys(), ['history:TEAM01']);
});

test('purchase history opens the actual Beijing batch time range as direct room logs, not a hoeing world batch', () => {
    const h = harness('history');
    const batch = { view: { batchId: 'purchase-batch', batchStartedAtUtc: '2026-10-28T15:50:00Z' }, endedAtUtc: '2026-10-28T16:15:00Z' };
    const button = h.api.purchaseHistoryLogButton('TEAM01', '2026-10-29', batch);
    button.listeners.click();
    assert.equal(h.logRequests[0].code, 'TEAM01');
    assert.equal(h.logRequests[0].selection.direct, true);
    assert.equal('batch' in h.logRequests[0].selection, false);
    assert.match(h.logRequests[0].label, /非单一批次过滤/);
    assert.deepEqual(h.logRequests[1], { start: '2026-10-28T23:50', end: '2026-10-29T00:15' });
});

test('a live response taking twelve seconds survives the ten-second poll', async () => {
    const h = harness(), first = h.api.load();
    h.advance(10_000);
    await h.api.load();
    assert.equal(h.requests.length, 1, 'a poll must not start another request or invalidate the first');
    h.advance(2_000);
    const data = liveData(6);
    h.requests[0].resolve(data);
    await first;
    assert.equal(h.api.inspect().snapshot, data);
    assert.equal(h.element('controlRooms').textContent, 6);
    assert.equal(h.api.inspect().liveLoading, false);
    assert.equal(h.api.inspect().renderCount, 1);

    const next = h.api.load();
    assert.equal(h.requests.length, 2, 'later refreshes must remain available after completion');
    h.requests[1].resolve(liveData(7));
    await next;
    assert.equal(h.api.inspect().snapshot.connectedControlRoomCount, 7);
});

test('copy writes exactly the original room code and announces success', async () => {
    const h = harness();
    await h.api.copyRoomCode('4AB123');
    assert.deepEqual(h.clipboard, ['4AB123']);
    assert.equal(h.element('roomFeedback').textContent, '已复制房间号 4AB123');
    h.advance(3_500);
    assert.equal(h.element('roomFeedback').textContent, '');
});

test('a live response started before saving a note cannot restore stale notes', async () => {
    const h = harness(), beforeSave = h.api.load();
    h.api.editRoom('TEAM01');
    h.element('roomNoteInput').value = '晚班';
    const saving = h.api.saveRoomNote({ preventDefault() {} });
    assert.equal(h.requests[1].options.method, 'PUT');
    h.requests[1].resolve({ note: '晚班' });
    await saving;
    h.requests[0].resolve({ ...liveData(1), controlRooms: [{ code: 'TEAM01', note: '旧备注' }] });
    await beforeSave;
    assert.equal(h.api.inspect().snapshot, null);
    assert.equal(h.requests.length, 3, 'a completed save must trigger a fresh snapshot');
    h.requests[2].resolve({ ...liveData(1), controlRooms: [{ code: 'TEAM01', note: '晚班' }] });
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(h.api.inspect().snapshot.controlRooms[0].note, '晚班');
});

test('a same-date history response taking twelve seconds survives the ten-second poll', async () => {
    const h = harness('history'), first = h.api.loadDaily();
    h.advance(10_000);
    await h.api.loadDaily();
    assert.equal(h.requests.length, 1);
    h.advance(2_000);
    const data = historyData('2026-10-29');
    h.requests[0].resolve(data);
    await first;
    assert.equal(h.api.inspect().dailySnapshot, data);
    assert.equal(h.api.inspect().historyLoading, false);
    assert.equal(h.element('historyDates').value, '2026-10-29');
});

test('switching dates rejects the old response regardless of response order', async () => {
    for (const newerFirst of [false, true]) {
        const h = harness('history');
        h.setDate('2026-10-28');
        const oldRequest = h.api.loadDaily();
        h.setDate('2026-10-29');
        const newRequest = h.api.loadDaily();
        assert.equal(h.requests.length, 2);
        assert.equal(h.requests[0].options.signal.aborted, true, 'changing the date cancels the old transport');

        // Resolve aborted requests too: cancellation cannot be the only stale-data guard.
        if (newerFirst) {
            h.requests[1].resolve(historyData('2026-10-29'));
            await newRequest;
            h.requests[0].resolve(historyData('2026-10-28'));
            await oldRequest;
        } else {
            h.requests[0].resolve(historyData('2026-10-28'));
            await oldRequest;
            assert.equal(h.api.inspect().dailySnapshot, null);
            assert.equal(h.api.inspect().historyLoading, true, 'old completion must not finish the new loading state');
            h.requests[1].resolve(historyData('2026-10-29'));
            await newRequest;
        }
        assert.equal(h.api.inspect().dailySnapshot.date, '2026-10-29');
        assert.equal(h.element('historyDates').value, '2026-10-29');
        assert.equal(h.api.inspect().historyLoading, false);
    }
});

test('clearing the date clears the previous room and rejects an outstanding response', async () => {
    const h = harness('history');
    h.api.seedHistory(historyData('2026-10-28'));
    const outstanding = h.api.loadDaily();
    h.setDate('');
    await h.api.loadDaily();
    assert.equal(h.requests.length, 1, 'an empty date must not issue a request');
    assert.equal(h.requests[0].options.signal.aborted, true);
    assert.equal(h.api.inspect().dailySnapshot, null);
    assert.equal(h.api.inspect().selectedHistory, null);
    assert.equal(h.api.inspect().historyLoading, false);
    assert.equal(h.element('viewHint').textContent, '请选择有效的历史日期');

    h.requests[0].resolve(historyData('2026-10-29'));
    await outstanding;
    assert.equal(h.api.inspect().dailySnapshot, null, 'the old response must not restore stale room cards');
    assert.equal(h.api.inspect().selectedHistory, null);
    assert.equal(h.element('viewHint').textContent, '请选择有效的历史日期');
});
