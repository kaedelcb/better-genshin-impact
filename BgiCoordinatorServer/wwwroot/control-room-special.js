// 当前控制房间的专用操作。控制器必须提供原房间中本人已授权的精确执行端；本模块不做路由或凭据管理。
(() => {
    'use strict';
    const titles = { purchase: '狗粮团购', pot: '罐子', chuansan: '传三' };
    const actions = {
        'purchase.start': '一键团购', 'purchase.endWait': '结束本批离线等待',
        'pot.start': '一键罐子', 'pot.online': '上线罐子', 'chuansan.start': '一键传三'
    };
    const rows = value => Array.isArray(value) ? value : [];
    const field = (obj, key) => obj?.[key] ?? obj?.[key[0].toUpperCase() + key.slice(1)];
    const uidOf = value => field(value, 'uid');
    const element = (tag, text = '', css = '') => {
        const el = document.createElement(tag);
        el.textContent = text;
        if (css) el.className = css;
        return el;
    };
    function button(text, css, click) {
        const el = element('button', text, css);
        el.type = 'button';
        el.addEventListener('click', click);
        return el;
    }
    function checkbox(text, name) {
        const label = element('label');
        const input = element('input');
        input.type = 'checkbox';
        input.name = name;
        label.append(input, element('span', ' ' + text));
        return { label, input };
    }
    function localTime(value) {
        const date = value ? new Date(value) : null;
        return date && Number.isFinite(date.getTime()) ? date.toLocaleString('zh-CN', { hour12: false }) : '';
    }

    function mount(container, adapter) {
        const panel = element('section', '', 'panel');
        const head = element('div', '', 'panel-header');
        const heading = element('h3', '特殊房间');
        const reload = button('刷新', 'btn btn-secondary', () => refresh(true));
        const checkReceipt = button('核对上次操作', 'btn btn-secondary', reconcile);
        checkReceipt.hidden = true;
        head.append(heading, checkReceipt, reload);
        const summary = element('p', '', 'note');
        const body = element('div');
        const notice = element('p', '', 'note');
        notice.setAttribute('role', 'status');
        const receipt = element('ul');
        receipt.hidden = true;
        panel.append(head, summary, body, notice, receipt);
        container.append(panel);

        let state = null, drawing = '', disposed = false, generation = 0, lastRead = -Infinity, reading = false;
        let flow = null, readIssue = '', checkBusy = false, checkOnPanel = false;
        const selection = new Set();
        const ready = () => !disposed && adapter.ready() === true;
        const roomType = () => field(state, 'roomType');
        const roomCode = () => field(state, 'roomCode');
        const list = () => rows(field(state, 'members'));
        const setNotice = text => { if (notice.textContent !== text) notice.textContent = text; };
        const playerUid = player => field(player, 'playerUid');
        const roomMembers = () => rows(adapter.members());
        function exact(uid) {
            const matches = roomMembers().filter(m => playerUid(m) === uid && field(m, 'online') === true);
            if (matches.length !== 1) return null;
            const key = ['clientInstanceId', 'machineId', 'connectionId'].map(k => field(matches[0], k));
            return key.every(v => typeof v === 'string' && v.length > 0) ? JSON.stringify(key) : null;
        }
        function label(uid, suggested) {
            const name = suggested || field(list().find(m => uidOf(m) === uid), 'name') ||
                field(roomMembers().find(m => playerUid(m) === uid), 'playerName');
            return name && name !== uid ? `${name}（${uid}）` : uid;
        }
        const mainUids = () => rows(field(state, 'mainUids'));
        const selectedMains = () => [...selection].filter(uid => mainUids().includes(uid) && exact(uid));

        function closeDialog(item, restore = false) {
            if (!item.dialog) return;
            const dialog = item.dialog;
            item.dialog = null;
            if (dialog.open) dialog.close();
            dialog.remove();
            if (restore && item.opener.isConnected) item.opener.focus();
        }
        function invalidate() {
            generation++;
            reading = false;
            lastRead = -Infinity;
            if (flow) closeDialog(flow);
            flow = null;
            state = null;
            selection.clear();
            receipt.replaceChildren();
            receipt.hidden = true;
        }
        function labelsForReceipt(result) {
            receipt.replaceChildren();
            for (const row of rows(field(result?.data, 'results')))
                receipt.append(element('li', `${label(uidOf(row), field(row, 'name'))} · ${field(row, 'status') || '未确认'}`));
            receipt.hidden = !receipt.childElementCount;
        }
        async function reconcile() {
            if (!ready() || !adapter.pending?.() || checkBusy || flow || typeof adapter.reconcile !== 'function') return;
            const epoch = generation;
            checkBusy = true;
            draw();
            try {
                const result = await adapter.reconcile();
                if (epoch !== generation || !ready()) return;
                labelsForReceipt(result);
                setNotice(result?.message || '原回执尚未确认；没有重发。');
            } catch {
                if (epoch === generation && ready()) setNotice('原回执暂无法核对；没有重发。');
            } finally {
                checkBusy = false;
                if (epoch === generation && ready()) void refresh(true);
            }
        }
        function draw(force = false) {
            const type = roomType();
            const current = ready();
            const eligible = mainUids().filter(uid => exact(uid));
            const pending = !!adapter.pending?.();
            const signature = JSON.stringify([state, current, flow?.action, eligible, selectedMains(), pending]);
            reload.disabled = !current || !!flow;
            checkReceipt.hidden = !checkOnPanel || !pending || typeof adapter.reconcile !== 'function';
            checkReceipt.disabled = !current || checkBusy || !!flow;
            if (!force && drawing === signature) return;
            drawing = signature;
            const focus = document.activeElement;
            const focusKey = focus?.dataset?.specialKey;
            const focusables = [];
            heading.textContent = Object.hasOwn(titles, type) ? titles[type] : '特殊房间';
            summary.textContent = state ? [field(state, 'summary'), field(state, 'counts'),
                field(state, 'live') === false ? '当前同步未确认，暂不可操作' : ''].filter(Boolean).join(' · ')
                || '当前房间没有团购、罐子或传三专用操作。' : current ? '等待读取执行端状态' : '当前房间或本人执行端未确认';
            body.replaceChildren();
            if (!state) return;

            if (type === 'purchase') {
                const queue = field(state, 'queue');
                const waiting = rows(field(state, 'waiting'));
                const finalWait = field(state, 'finalWait');
                if (Array.isArray(queue) && queue.length > 0) {
                    const order = element('ol');
                    order.setAttribute('aria-label', '当前团购排队顺序');
                    for (const uid of queue) order.append(element('li', label(uid)));
                    body.append(element('h4', '当前排队顺序'), order);
                } else if (queue == null && waiting.length > 0) {
                    const unordered = element('ul');
                    for (const uid of waiting) unordered.append(element('li', label(uid)));
                    body.append(element('h4', '候场名单（服务器未提供顺序）'), unordered);
                } else if (field(state, 'live') === true && Array.isArray(queue)) {
                    body.append(element('p', '当前无人排队', 'note'));
                }
                if (finalWait) {
                    const until = localTime(field(finalWait, 'waitUntilUtc'));
                    const names = rows(field(finalWait, 'mainUids')).map(uid => label(uid));
                    body.append(element('p', `本批最终离线等待：${names.join('、')}${until ? '；截止 ' + until : ''}`, 'note'));
                }
            }
            if (list().length > 0) {
                const roster = element('ul');
                roster.setAttribute('aria-label', '当前房间成员状态');
                for (const member of list()) {
                    const parts = [label(uidOf(member), field(member, 'name')), field(member, 'role'),
                        field(member, 'online') === true ? '在线' : '离线', field(member, 'status')];
                    roster.append(element('li', parts.filter(Boolean).join(' · ')));
                }
                body.append(roster);
            }
            const controls = element('div', '', 'room-owner-actions');
            const addAction = (action, enabled) => {
                const el = button(actions[action], 'btn btn-secondary', () => prepare(action, el));
                el.dataset.specialKey = action;
                el.disabled = !enabled || !current || !!flow || pending;
                controls.append(el);
                focusables.push(el);
                return el;
            };
            if (type === 'purchase' || type === 'pot') {
                const group = element('div', '', 'room-owner-pool');
                group.setAttribute('role', 'group');
                group.setAttribute('aria-label', '选择参与的在线主号');
                const action = `${type}.start`;
                const canStart = () => field(state, 'canRun') === true && selectedMains().length > 0;
                const start = addAction(action, canStart());
                for (const uid of mainUids()) {
                    const online = eligible.includes(uid);
                    const { label: option, input } = checkbox(label(uid) + (online ? '' : ' · 执行端未确认'), 'special-main');
                    input.dataset.specialKey = 'main:' + uid;
                    input.checked = online && selection.has(uid);
                    input.disabled = !online || !current || !!flow || field(state, 'canRun') !== true;
                    input.addEventListener('change', () => {
                        if (input.checked) selection.add(uid); else selection.delete(uid);
                        start.disabled = !canStart() || !ready() || !!flow || !!adapter.pending?.();
                    });
                    focusables.push(input);
                    group.append(option);
                }
                if (mainUids().length > 0) body.append(element('h4', '选择本次主号'), group);
                if (type === 'purchase' && field(state, 'finalWait')) addAction('purchase.endWait', field(state, 'canEndWait') === true);
                if (type === 'pot') addAction('pot.online', field(state, 'canOnline') === true && !!exact(field(state, 'selfUid')));
            } else if (type === 'chuansan') addAction('chuansan.start', field(state, 'canRun') === true);
            body.append(controls);
            if (focusKey && !focus.isConnected) {
                const restored = focusables.find(el => el.dataset.specialKey === focusKey && !el.disabled);
                if (restored) restored.focus(); else if (!reload.disabled) reload.focus();
            }
        }
        async function refresh(force = false) {
            if (disposed) return;
            if (!ready()) {
                if (state || flow || reading) {
                    if (flow) setNotice(flow.sent ? '连接变化，原请求结果待核对，不会重发。' : '连接变化，原确认已取消。');
                    invalidate();
                }
                draw();
                return;
            }
            if (flow || reading || force !== true && Date.now() - lastRead < 2000) { draw(); return; }
            const epoch = generation;
            reading = true;
            lastRead = Date.now();
            try {
                const reply = await adapter.read('room.special.get');
                if (epoch !== generation || !ready()) return;
                if (reply?.status && reply.status !== 'ok' || !reply?.data || typeof field(reply.data, 'roomCode') !== 'string')
                    throw new Error(reply?.message || '执行端未确认当前房间状态。');
                const newRoom = roomCode() !== field(reply.data, 'roomCode') || roomType() !== field(reply.data, 'roomType');
                if (newRoom) {
                    selection.clear();
                    receipt.replaceChildren();
                    receipt.hidden = true;
                }
                state = reply.data;
                if (newRoom) for (const uid of rows(adapter.selectedUids?.())) if (mainUids().includes(uid) && exact(uid)) selection.add(uid);
                for (const uid of selection) if (!mainUids().includes(uid) || !exact(uid)) selection.delete(uid);
                if (readIssue && notice.textContent === readIssue) setNotice('');
                readIssue = '';
            } catch (error) {
                if (epoch !== generation || !ready()) return;
                state = null;
                selection.clear();
                readIssue = error.message || '当前房间未能确认，请刷新。';
                setNotice(readIssue);
            } finally {
                if (epoch === generation) { reading = false; draw(); }
            }
        }

        function sameSource(item) {
            return ready() && flow === item && item.epoch === generation && roomCode() === item.payload.roomCode
                && roomType() === item.roomType && item.targets.every(([uid, address]) => !!address && exact(uid) === address);
        }
        async function prepare(action, opener) {
            if (!ready() || flow || !state || opener.disabled || adapter.pending?.()) return;
            const selectedUids = action === 'purchase.start' || action === 'pot.start' ? selectedMains() : [];
            if ((action === 'purchase.start' || action === 'pot.start') && !selectedUids.length) return;
            // 锁定开始确认时的选择，不沿用晚到的旧状态读取。
            generation++;
            reading = false;
            const item = flow = { action, epoch: generation, roomType: roomType(), opener, sent: false,
                payload: { action, roomCode: roomCode(), selectedUids }, targets: selectedUids.map(uid => [uid, exact(uid)]) };
            if (action === 'pot.online') item.targets = [[field(state, 'selfUid'), exact(field(state, 'selfUid'))]];
            setNotice('正在读取本次确认内容…');
            receipt.replaceChildren();
            receipt.hidden = true;
            draw();
            try {
                const reply = await adapter.read('room.special.get', item.payload);
                if (flow !== item) return;
                if (!sameSource(item)) throw new Error('原房间或成员执行端已变化，未发送。');
                const data = reply?.data;
                const revision = reply?.revision;
                if (reply?.status && reply.status !== 'ok' || !data || field(data, 'action') !== action || field(data, 'roomCode') !== item.payload.roomCode
                    || field(data, 'roomType') !== item.roomType || typeof revision !== 'string' || !revision || !Number.isSafeInteger(field(data, 'expiresAtMs')))
                    throw new Error(reply?.message || '未取得本次操作的确认内容，请刷新后再试。');
                const detail = field(data, 'detail');
                const members = rows(field(detail, 'members'));
                if (!members.length || members.some(m => !uidOf(m))) throw new Error('执行端未返回本次确认的成员，未发送。');
                if (action === 'chuansan.start') item.targets = members.map(m => [uidOf(m), exact(uidOf(m))]);
                if (!sameSource(item)) throw new Error('有主号执行端尚未确认，未发送。');
                const uids = members.map(uidOf);
                if (item.targets.length && (uids.length !== item.targets.length || item.targets.some(([uid], i) => uids[i] !== uid)))
                    throw new Error('返回的确认名单与原选择不同，未发送。');
                item.revision = revision;
                item.payload.expiresAtMs = field(data, 'expiresAtMs');
                setNotice('');
                openConfirmation(item, detail, members);
            } catch (error) {
                if (flow !== item) return;
                finish(item, error.message || '未取得确认内容，本次未发送。');
            }
        }
        function finish(item, text) {
            if (flow !== item) return;
            closeDialog(item);
            flow = null;
            setNotice(text);
            draw(true);
            const opener = [...body.querySelectorAll('button')].find(el => el.dataset.specialKey === item.action);
            if (opener && !opener.disabled) opener.focus();
            else if (!reload.disabled) reload.focus();
        }
        function openConfirmation(item, detail, members) {
            const dialog = item.dialog = element('dialog', '', 'wr-dialog');
            dialog.setAttribute('aria-label', `确认${actions[item.action]}`);
            const head = element('div', '', 'wr-dialog-head');
            head.append(element('h3', `确认${actions[item.action]}`));
            const content = element('div', '', 'wr-menu-content');
            content.append(element('p', `当前房间 ${item.payload.roomCode}`, 'wr-muted'));
            const list = element(item.action === 'purchase.endWait' ? 'ol' : 'ul');
            for (const member of members) {
                const row = element('li');
                row.append(element('strong', label(uidOf(member), field(member, 'name'))));
                for (const [key, prefix] of [['action', ''], ['binding', '绑定团购组：'], ['bulkRoute', '今日批发：'],
                    ['waitingTask', '等待期间任务：'], ['completion', '完成后动作：']]) {
                    const value = field(member, key);
                    if (value) row.append(element('p', prefix + value, 'wr-muted'));
                }
                list.append(row);
            }
            content.append(list);
            let waitingTask, completion;
            switch (item.action) {
                case 'purchase.start': {
                    const wait = checkbox('执行各主号在“绑定”中设置的等待期间任务', 'waiting-task');
                    const after = checkbox('执行各参与成员在“绑定”中设置的完成后动作', 'completion-action');
                    waitingTask = wait.input; completion = after.input;
                    content.append(element('p', '每轮分配三个占位小号。今日批发标记仅供参考，不影响人工团购。', 'note'),
                        wait.label, after.label, element('p', '不勾选等待任务：不额外启动任务，已有任务继续；不勾选完成后动作：本次团购结束后停止。本次选择不修改原绑定。', 'note'));
                    break;
                }
                case 'purchase.endWait': {
                    const deadline = localTime(field(detail, 'waitUntilUtc'));
                    if (deadline) content.append(element('p', `原等待截止 ${deadline}`, 'note'));
                    content.append(element('p', '结束本批对以上离线主号的等待。以上主号记为本批未执行；已完成结果保留，占位小号按原设置收尾。'));
                    break;
                }
                case 'pot.start': {
                    const source = field(detail, 'mainWorlds') ? field(detail, 'holderWorlds') ? '主号和小号' : '主号' : '小号';
                    content.append(element('p', `采集${source}世界，每位主号最多 ${field(detail, 'limit')} 个。小号只提供世界，不跟跑。`));
                    break;
                }
                case 'pot.online':
                    content.append(element('p', '只登记所显示主号的上线请求。是否开跑及采集进度以房间实际状态为准。'));
                    break;
                case 'chuansan.start':
                    content.append(element('p', `固定 ${field(detail, 'partySize')} 人，使用传奇（4人）线路，每组 ${field(detail, 'holdersPerGroup')} 个小号。`
                        + `小号世界目标 ${field(detail, 'holderWorlds')}，不足一组直接结束。`
                        + (field(detail, 'mainWorlds') ? '先打主号世界。' : '不打主号世界。')
                        + (field(detail, 'holdersFollow') ? '小号跟跑。' : '小号原地待机。')));
                    break;
            }
            const footer = element('div', '', 'wr-dialog-actions');
            const cancel = button('取消', 'wr-action', () => finish(item, '已取消，本次未发送。'));
            const confirm = button(item.action === 'purchase.endWait' ? '确认结束等待' : '确认下发', 'wr-action wr-primary', () => {
                if (item.sent || !sameSource(item)) {
                    if (!item.sent) finish(item, '原房间或成员执行端已变化，未发送。');
                    return;
                }
                if (item.action === 'purchase.start') {
                    item.payload.runWaitingTask = waitingTask.checked;
                    item.payload.runCompletionAction = completion.checked;
                }
                return apply(item);
            });
            dialog.addEventListener('cancel', ev => { ev.preventDefault(); finish(item, '已取消，本次未发送。'); });
            footer.append(cancel, confirm);
            dialog.append(head, content, footer);
            document.body.append(dialog);
            dialog.showModal();
            cancel.focus();
        }
        async function apply(item) {
            item.sent = true;
            closeDialog(item);
            setNotice('正在提交原确认…');
            let check = false;
            try {
                const reply = await adapter.operate('room.special.run', item.payload, { expectedRevision: item.revision,
                    label: actions[item.action], onStage: (_, text) => { if (flow === item && ready()) setNotice(text); } });
                if (flow !== item || !ready()) return;
                const status = reply?.status;
                const text = reply?.message || (status === 'ok' ? '执行端已确认原请求，请查看房间实际状态。'
                    : status === 'rejected' || status === 'denied' || status === 'blocked' ? '本次未获受理。'
                    : '原请求结果未确认，不会重发。');
                labelsForReceipt(reply);
                checkOnPanel = !!adapter.pending?.();
                finish(item, text);
                check = true;
            } catch (error) {
                if (flow === item && ready()) {
                    checkOnPanel = !!adapter.pending?.();
                    finish(item, error.message || '原请求结果待核对，不会重发。');
                    check = true;
                }
            } finally {
                if (check) void refresh(true);
                else if (flow === item) void refresh();
            }
        }

        const off = adapter.registerRefresh?.(refresh);
        const timer = setInterval(() => { if (!document.hidden) void refresh(); }, 4000);
        void refresh(true);
        return { refresh, dispose() {
            if (disposed) return;
            disposed = true;
            invalidate();
            clearInterval(timer);
            if (typeof off === 'function') off();
            panel.remove();
        } };
    }

    window.webRoomSpecial = Object.freeze({ mount });
})();
