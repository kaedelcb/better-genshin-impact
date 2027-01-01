// Edit the current owner's actual BGI configuration group, not room-scoped execution overrides.
(() => {
    const GET = 'room.groupConfig.get', SAVE = 'room.groupConfig.save';
    const unconfirmed = '保存结果未确认，不会自动重发。请点本人执行端旁的「刷新」，再核对上次操作。';
    const pick = (data, key) => data?.[key] ?? data?.[key[0].toUpperCase() + key.slice(1)];
    const fields = [
        ['enabled', '使用本组地图追踪设置'],
        ['autoPickEnabled', '自动拾取'],
        ['autoRunEnabled', '自动冲刺'],
        ['autoSkipEnabled', '进入剧情时自动脱离'],
        ['autoEatEnabled', '自动吃药（需装备便携营养袋）'],
        ['autoFightEnabled', '启用本组自动战斗设置'],
        ['enablePickupTargetCount', '拾够后提前结束节点动作'],
        ['mainAvatarIndex', '主要行走角色的队伍位置', 'slot'],
        ['useGadgetIntervalMs', '小道具使用间隔（毫秒，0 为不使用）', 'interval'],
    ];
    const slots = ['', '1', '2', '3', '4'], maxGadgetInterval = 600000;
    const validValue = (kind, value) => kind === 'slot' ? slots.includes(value)
        : kind === 'interval' ? Number.isInteger(value) && value >= 0 && value <= maxGadgetInterval
        : typeof value === 'boolean';
    const make = (tag, text, className) => {
        const node = document.createElement(tag);
        if (text) node.textContent = text;
        if (className) node.className = className;
        return node;
    };

    function mount(host, adapter) {
        const {uid, instanceId, machineId, name} = adapter.target;
        const room = adapter.roomCode?.() || '';
        let disposed = false, reachable = false, generation = 0, busy = false;
        let groups = [], selected = '', editor = null;
        const panel = make('section', '', 'panel');
        const status = make('p', '', 'note');
        status.setAttribute('role', 'status');
        const menu = make('div', '', 'room-owner-actions');
        const groupLabel = make('label', '配置组', 'field');
        const select = make('select');
        groupLabel.append(select);
        const reload = make('button', '重新读取', 'btn btn-secondary');
        reload.type = 'button';
        menu.append(reload);
        const body = make('div');
        panel.append(make('h3', '配置组设置'), make('p', `执行端：${name || uid}（${uid}）`, 'note'),
            groupLabel, menu, status, body);
        host.append(panel);

        const current = () => !disposed && panel.isConnected && !!uid && !!instanceId && !!machineId
            && adapter.target.uid === uid && adapter.target.instanceId === instanceId && adapter.target.machineId === machineId
            && (!room || adapter.roomCode?.() === room) && adapter.ready() === true;
        const applies = seq => seq === generation && current();
        const sameTarget = reply => pick(reply?.data, 'uid') === uid && pick(reply.data, 'instanceId') === instanceId
            && pick(reply.data, 'machineId') === machineId && (!reply.targetInstanceId || reply.targetInstanceId === instanceId);
        const say = text => { status.textContent = text; };
        function syncControls() {
            const connected = current();
            select.disabled = !connected || busy || !groups.length;
            reload.disabled = !connected || busy;
            if (!editor) return;
            editor.fieldset.disabled = !connected || busy || editor.locked || !editor.canWrite;
            editor.save.disabled = editor.fieldset.disabled || !editor.hasDraft();
        }
        function setGroups(values) {
            groups = values;
            select.replaceChildren(new Option('请选择配置组', ''), ...groups.map(group => new Option(group, group)));
            select.value = selected;
        }
        function clearEditor() {
            editor = null;
            body.replaceChildren();
        }

        async function readGroups(preferred = '') {
            if (!current() || busy) return;
            const seq = ++generation;
            const handBackFocus = document.activeElement === reload;
            busy = true;
            selected = '';
            clearEditor();
            setGroups([]);
            syncControls();
            say('正在从所选执行端读取配置组…');
            try {
                const reply = await adapter.read(GET);
                if (!applies(seq)) return;
                const names = pick(reply.data, 'groups');
                if (!sameTarget(reply) || !Array.isArray(names) || names.some(name => typeof name !== 'string' || !name))
                    throw new Error('执行端的配置组列表未确认。');
                setGroups([...new Set(names)]);
                if (groups.includes(preferred)) selected = preferred;
                else if (!preferred && groups.length === 1) selected = groups[0];
                select.value = selected;
                if (selected) await readGroup(seq, selected);
                else if (!groups.length) say('此执行端的 BGI 尚无配置组，请先在 BGI 的调度器中创建。');
                else if (preferred) say('原配置组不在当前列表中，请重新选择。');
                else say('请选择要查看的配置组。');
            } catch (error) {
                if (applies(seq)) say(error.message || '未能读取配置组，请重新读取。');
            } finally {
                if (seq === generation) {
                    busy = false;
                    syncControls();
                    if (handBackFocus && current() && document.activeElement === document.body) reload.focus();
                }
            }
        }

        async function readGroup(seq, group) {
            say('正在读取配置组…');
            const reply = await adapter.read(GET, {groupName: group});
            if (!applies(seq)) return;
            render(reply, group, seq);
            say('已读取当前配置组。');
        }

        function render(reply, group, seq, submitted = null) {
            const revision = pick(reply, 'revision'), values = pick(reply.data, 'values');
            if (!sameTarget(reply) || pick(reply.data, 'groupName') !== group || typeof revision !== 'string' || !revision
                || !values || typeof values !== 'object' || Array.isArray(values)
                || submitted && Object.entries(submitted).some(([key, value]) => !Object.hasOwn(values, key) || values[key] !== value))
                throw new Error('返回的设置不属于原执行端或配置组，未采用。');
            const canWrite = pick(reply.data, 'canWrite') === true;
            const form = make('form', '', 'mt-quick-start-form');
            form.append(make('p', '修改会保存到原配置组，共用该组的房间和单机任务都会采用。其他组级参数、脚本和任务顺序请在 BGI 或任务中心设置。', 'note'));
            if (!canWrite) form.append(make('p', pick(reply.data, 'readOnlyReason') || '此配置组当前仅供查看。', 'note'));
            const fieldset = make('fieldset');
            fieldset.append(make('legend', '地图追踪'));
            const controls = new Map();
            for (const [key, text, kind] of fields) {
                const original = Object.hasOwn(values, key) ? values[key] : undefined;
                if (!validValue(kind, original)) continue;
                const input = make(kind === 'slot' ? 'select' : 'input');
                const label = make('label', '', kind ? '' : 'check-row');
                input.name = key;
                if (kind === 'slot') {
                    input.add(new Option('不指定', ''));
                    for (const slot of slots.slice(1)) input.add(new Option(`${slot} 号位`, slot));
                    input.value = original;
                } else if (kind === 'interval') {
                    input.type = 'number';
                    input.min = '0'; input.max = String(maxGadgetInterval); input.step = '1'; input.required = true;
                    input.value = String(original);
                } else {
                    input.type = 'checkbox'; input.checked = original;
                }
                const title = make('span', text);
                if (kind) label.append(title, input); else label.append(input, title);
                fieldset.append(label);
                controls.set(key, {input, kind, original});
            }
            if (controls.size < fields.length)
                form.append(make('p', '有旧版字段当前无法在网页安全显示或保存，已保留原值。请在 BGI 本机核对。', 'note'));
            if (controls.size) {
                fieldset.append(make('p', '关闭本组地图追踪设置后沿用原地图追踪条件。拾够提前结束只适用于设置了拾取数量的路线节点。', 'note'));
                form.append(fieldset);
            }
            const save = make('button', '保存配置组设置', 'btn btn-primary');
            save.type = 'submit';
            if (canWrite && controls.size) form.append(save);
            const valueOf = ({input, kind}) => kind === 'slot' ? input.value : kind === 'interval' ? input.valueAsNumber : input.checked;
            const state = {fieldset, save, canWrite, locked:false,
                hasDraft: () => [...controls.values()].some(control => valueOf(control) !== control.original)};
            form.addEventListener('input', syncControls);
            form.addEventListener('change', syncControls);
            form.addEventListener('submit', async event => {
                event.preventDefault();
                if (!applies(seq) || editor !== state || busy || !canWrite || state.locked || !state.hasDraft()) return;
                const changes = {};
                for (const [key, control] of controls) {
                    const value = valueOf(control);
                    if (!validValue(control.kind, value)) {
                        say('请填写 0–600000 毫秒的整数，再保存。');
                        control.input.reportValidity();
                        return;
                    }
                    if (value !== control.original) changes[key] = value;
                }
                busy = true;
                syncControls();
                say('正在保存并从执行端读回核对…');
                try {
                    const result = await adapter.operate(SAVE, {groupName: group, changes},
                        {expectedRevision: revision, timeout: 25000, label: '保存配置组设置'});
                    if (!applies(seq)) return;
                    if (result.status === 'ok') {
                        render(result, group, seq, changes);
                        say(result.message || '已读回并核对保存结果。');
                    } else {
                        state.locked = true;
                        const uncertain = !['rejected', 'denied', 'blocked'].includes(result.status);
                        say(uncertain ? unconfirmed : result.message || '保存被拒绝，请重新读取并确认修改。');
                    }
                } catch {
                    if (applies(seq)) {
                        state.locked = true;
                        say(unconfirmed);
                    }
                } finally {
                    if (seq === generation) {
                        busy = false;
                        syncControls();
                        if (current() && document.activeElement === document.body) reload.focus();
                    }
                }
            });
            clearEditor();
            editor = state;
            body.append(form);
            syncControls();
        }

        function discardDraft() { return !editor?.hasDraft() || confirm('放弃尚未保存的修改？'); }
        select.addEventListener('change', async () => {
            if (!current() || busy || !discardDraft()) { select.value = selected; return; }
            selected = select.value;
            clearEditor();
            if (!groups.includes(selected)) { say('请选择要查看的配置组。'); return; }
            const seq = ++generation;
            busy = true;
            syncControls();
            try { await readGroup(seq, selected); }
            catch (error) { if (applies(seq)) say(error.message || '未能读取配置组，请重新读取。'); }
            finally { if (seq === generation) { busy = false; syncControls(); } }
        });
        reload.addEventListener('click', () => {
            if (!busy && current() && discardDraft()) void readGroups(selected);
        });
        function refresh() {
            if (disposed) return;
            if (!current()) {
                if (reachable) ++generation;
                reachable = busy = false;
                selected = '';
                clearEditor();
                setGroups([]);
                say('原执行端连接未确认，不能读取或保存配置组。');
            } else if (!reachable) {
                reachable = true;
                void readGroups();
            }
            syncControls();
        }
        refresh();
        return {refresh, dispose() { disposed = true; ++generation; panel.remove(); }};
    }

    window.webRoomGroupConfig = {mount};
})();
