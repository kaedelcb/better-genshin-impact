// The browser edits only the original executor's bound group/room. The assistant and BGI validate the native revision and ownership.
(() => {
    const pick = (o, k) => o?.[k] ?? o?.[k[0].toUpperCase() + k.slice(1)];
    const elem = (tag, text, cls) => {
        const el = document.createElement(tag);
        if (text) el.textContent = text;
        if (cls) el.className = cls;
        return el;
    };
    const kinds = {hoeing:'联机锄地', purchase:'狗粮团购', pot:'罐子', chuansan:'传三'};

    function mount(host, adapter) {
        let closed = false, busy = false, version = 0, base, draft = false;
        const panel = elem('section', '', 'panel');
        const heading = elem('h3', '房间执行设置');
        const status = elem('p', '正在核对当前执行端…', 'note'); status.setAttribute('role', 'status');
        const menu = elem('div', '', 'room-owner-actions');
        const body = elem('div', '', 'room-exec-fields');
        const reload = elem('button', '重新读取', 'btn btn-secondary'); reload.type = 'button'; menu.append(reload);
        panel.append(heading, status, menu, body); host.append(panel);
        const current = () => !closed && panel.isConnected && adapter.ready();
        function resetBody() { body.replaceChildren(); draft = false; }
        async function read(group = null, refreshTarget = false) {
            const seq = ++version;
            if (!current()) { status.textContent = '原执行端连接未确认，请重新选择。'; return; }
            resetBody(); reload.disabled = true;
            status.textContent = '正在读取原执行端和 BGI 配置…';
            try {
                if (refreshTarget || !base) {
                    const reply = await adapter.read('room.execution.web.get');
                    const roomType = pick(reply.data, 'roomType'), roomCode = pick(reply.data, 'roomCode'), uid = pick(reply.data, 'uid');
                    if (!current() || seq !== version) return;
                    if (!Object.hasOwn(kinds, roomType) || !roomCode || uid !== adapter.target.uid) throw new Error('执行端返回的房间或成员未确认。');
                    base = {roomType, roomCode, uid};
                }
                const reply = await adapter.read('room.execution.web.get', {...base, groupName:group});
                if (!current() || seq !== version) return;
                render(reply.data, seq);
            } catch (error) {
                if (current() && seq === version) status.textContent = error.message;
            } finally { if (seq === version) reload.disabled = false; }
        }
        function render(raw, seq) {
            const snapshot = pick(raw, 'snapshot'), values = pick(snapshot, 'values'), fields = pick(raw, 'fields') || [];
            if (pick(snapshot, 'roomCode') !== base.roomCode || pick(snapshot, 'uid') !== base.uid
                || pick(snapshot,'instanceId') !== adapter.target.instanceId || pick(values,'roomType') !== base.roomType)
                throw new Error('返回的配置不属于原执行端和房间，未采用。');
            heading.textContent = '房间执行设置 · ' + kinds[base.roomType];
            status.textContent = `房间 ${base.roomCode} · ${adapter.target.name || base.uid}`;
            const group = pick(values,'group') || null, groups = pick(snapshot,'groups') || [];
            const session = pick(snapshot,'session'), related = pick(snapshot,'relatedRooms') || [];
            const form = elem('form'); body.replaceChildren(form); draft = false;
            const groupLabel = elem('label', '原配置组');
            const groupSelect = elem('select');
            groupSelect.add(new Option(group ? '请选择配置组' : '无可用绑定组 / 仅本房设置', ''));
            for (const g of groups) groupSelect.add(new Option(g, g));
            groupSelect.value = group || '';
            groupSelect.addEventListener('change', () => {
                if (busy || draft && !confirm('放弃尚未保存的更改？')) { groupSelect.value = group || ''; return; }
                void read(groupSelect.value || null);
            });
            groupLabel.append(groupSelect); form.append(groupLabel);
            const taskMatches = (pick(values,'tasks') || []).filter(t => pick(t,'enabled') === true);
            const task = taskMatches.length === 1 ? taskMatches[0] : null;
            const personal = pick(values,'personal');
            const metadata = new Map(fields.map(f => [pick(f,'key'), f]));
            const scopes = [];
            if (group && task) {
                scopes.push({title:'原配置组', values:pick(values,'groupValues'), options:pick(values,'groupOptions'), revision:pick(values,'revision')});
                scopes.push({title:pick(task,'name') || '本组任务', taskId:pick(task,'taskId'), values:pick(task,'values'), options:pick(values,'taskOptions'), revision:pick(values,'revision')});
            } else if (!group && personal) {
                scopes.push({title:'本房个人设置', values:pick(personal,'values'), options:pick(personal,'options'), revision:pick(personal,'revision'), registration:pick(personal,'registration')});
            } else {
                form.append(elem('p', group ? '配置组内不是唯一启用的对应任务，不能在这里修改。' : '执行端未返回本房个人设置。请在任务编排中核对绑定。', 'note'));
            }
            const globalRevision = pick(values,'globalRevision');
            if (globalRevision) scopes.push({title:'BGI 全局设置', global:true, values:pick(values,'defaults'), options:pick(values,'globalOptions'), revision:globalRevision});
            for (const scope of scopes) {
                const fieldset = elem('fieldset'); fieldset.append(elem('legend',scope.title));
                const editable = !!scope.revision && !!session && (scope.global || pick(snapshot,'canWrite') === true);
                const changes = new Map(), invalid = new Set();
                const scopeValues = scope.values || {};
                for (const [key, saved] of Object.entries(scopeValues)) {
                    const item = metadata.get(key);
                    if (!item && !scope.registration) continue;
                    if (item && !scope.registration && (!!pick(item,'global') !== !!scope.global || !scope.global && !!pick(item,'group') === !!scope.taskId)) continue;
                    const label = elem('label',pick(item,'label') || key);
                    const opts = scope.options?.[key];
                    const hasChoices = Array.isArray(opts) && opts.length > 0;
                    const input = elem(hasChoices ? 'select' : 'input'); input.disabled = !editable;
                    const original = saved == null ? '' : String(saved);
                    if (hasChoices) {
                        if (saved == null) input.add(new Option('继承', ''));
                        for (const option of opts) input.add(new Option(String(option), String(option)));
                        if (![...input.options].some(o => o.value === original)) input.add(new Option(original, original));
                    }
                    const percentage = key === '结束比例' && !hasChoices;
                    if (percentage) { input.type = 'number'; input.min = '0'; input.max = '100'; input.step = 'any'; }
                    input.value = percentage && original !== '' && Number.isFinite(Number(original))
                        ? String(parseFloat((Number(original) * 100).toPrecision(14))) : original;
                    input.addEventListener('input', () => {
                        const value = percentage && input.value !== '' && input.validity.valid ? String(Number(input.value) / 100) : input.value;
                        if (percentage && (!input.validity.valid || input.value === '')) invalid.add(key); else invalid.delete(key);
                        if (value === original || percentage && Number(value) === Number(original) && value !== '') changes.delete(key);
                        else changes.set(key,value);
                        update();
                    });
                    label.append(input);
                    const hint = pick(item,'hint'); if (hint) label.append(elem('small', hint, 'note'));
                    if (scope.registration) {
                        const inherit = elem('button','恢复继承','btn btn-secondary'); inherit.type = 'button'; inherit.disabled = !editable;
                        inherit.addEventListener('click', () => {
                            invalid.delete(key);
                            if (saved == null) changes.delete(key); else changes.set(key,null);
                            if (hasChoices && ![...input.options].some(o => o.value === '')) input.add(new Option('继承', ''));
                            input.value = ''; update();
                        });
                        label.append(inherit);
                    }
                    fieldset.append(label);
                }
                if (fieldset.childElementCount <= 1) continue;
                const save = elem('button', '保存' + scope.title, 'btn btn-primary'); save.type = 'button'; save.disabled = true;
                function update() { save.disabled = !editable || !changes.size || busy || !!originalWrite || invalid.size > 0; form.dispatchEvent(new Event('change')); }
                const check = elem('button', '核对原保存', 'btn btn-secondary'); check.type = 'button'; check.hidden = true;
                let originalWrite = null;
                fieldset.append(save,check);
                fieldset.addEventListener('change', () => { save.disabled = !editable || !changes.size || busy || !!originalWrite || invalid.size > 0; });
                check.addEventListener('click', async () => {
                    if (!current() || busy || !originalWrite || seq !== version) return;
                    busy = true; check.disabled = true;
                    try {
                        const reply = await adapter.read('room.execution.web.get', originalWrite.query);
                        if (!current() || seq !== version) return;
                        const state = pick(pick(reply.data,'snapshot'),'values');
                        const receipt = pick(state,'receipt');
                        if (pick(receipt,'operationId') !== originalWrite.requestId || !['saved','rejected'].includes(pick(receipt,'status'))) {
                            status.textContent = '执行端未确认原保存结果，没有再次提交。'; return;
                        }
                        const saved = pick(receipt,'status') === 'saved';
                        const liveRevision = scope.global ? pick(state,'globalRevision') : scope.registration ? pick(pick(state,'personal'),'revision') : pick(state,'revision');
                        if (!saved && liveRevision !== scope.revision) {
                            status.textContent = '原保存未确认，且当前配置修订已变化，请核对实际配置。'; return;
                        }
                        if (adapter.pending()?.id === originalWrite.durableId) adapter.acknowledgeUnknown();
                        if (saved) render(reply.data, seq);
                        else { originalWrite = null; check.hidden = true; update(); }
                        status.textContent = saved ? (pick(receipt,'revision') === liveRevision ? '原保存已确认成功。' : '原保存已成功，但其后又有新修改；已显示最新配置。')
                            : '执行端已确认原保存未写入，请检查后再提交。';
                    } catch (error) { if (current()) status.textContent = error.message; }
                    finally { busy = false; check.disabled = false; if (!originalWrite) update(); }
                });
                fieldset.hasDraft = () => changes.size > 0;
                save.addEventListener('click', async () => {
                    if (!current() || seq !== version || !editable || busy || !changes.size || originalWrite || invalid.size) return;
                    if (Array.from(form.querySelectorAll('fieldset')).some(other => other !== fieldset && other.hasDraft?.())) {
                        status.textContent = '每次只保存一个设置分区。请恢复其他分区的字段原值，或重新读取后逐个修改。'; return;
                    }
                    const impact = scope.global ? '\n此项影响执行端其他房间和单机任务。'
                        : !scope.registration && related.length ? '\n同时影响共用配置组的房间：' + related.join('、') : '';
                    if (!confirm(`保存「${scope.title}」的 ${changes.size} 项修改？${impact}`)) return;
                    const requestId = Array.from(crypto.getRandomValues(new Uint8Array(16)), n => n.toString(16).padStart(2,'0')).join('');
                    const payload = {target:{...base,groupName:group}, instance:pick(snapshot,'instanceId'), session,
                        revision:scope.revision, taskId:scope.taskId || null, changes:Object.fromEntries(changes),
                        operationId:requestId, relatedRooms:related, registration:scope.registration || null, global:scope.global === true,
                        groupRevision:scope.registration ? pick(values,'revision') || null : null};
                    busy = true; groupSelect.disabled = reload.disabled = fieldset.disabled = true;
                    try {
                        const reply = await adapter.operate('room.execution.web.save', payload, {requestId, label:scope.title,timeout:65000});
                        if (!current() || seq !== version) return;
                        if (reply.status === 'ok') render(reply.data, seq);
                        else if (reply.status === 'unknown' || reply.status === 'accepted') {
                            const epoch = pick(raw,'receiptEpoch'), registration = pick(snapshot,'roomRegistration');
                            originalWrite = {requestId, durableId:adapter.operationId('room.execution.web.save',requestId),
                                query:{...payload.target,receipt:{operationId:requestId,instance:payload.instance,registration,
                                    scope:scope.global?'global':scope.registration?'personal':'group',taskId:payload.taskId,
                                    expectedConfigRevision:scope.revision,epoch}}};
                            check.hidden = !epoch || !registration;
                        }
                        status.textContent = reply.message || (reply.status === 'ok' ? '保存成功。' : '原操作尚未确认，请核对后重新读取。');
                    } catch (error) { if (current()) status.textContent = error.message; }
                    finally {
                        busy = false; groupSelect.disabled = reload.disabled = fieldset.disabled = false;
                        save.disabled = !changes.size || !!originalWrite || invalid.size > 0;
                    }
                });
                form.append(fieldset);
            }
            form.addEventListener('change', () => { draft = Array.from(form.querySelectorAll('fieldset')).some(el => el.hasDraft?.()); });
            form.addEventListener('submit', e => e.preventDefault());
        }
        reload.addEventListener('click', () => {
            if (!busy && (!draft || confirm('放弃尚未保存的更改？'))) void read(null,true);
        });
        void read(null,true);
        return { dispose:() => { closed = true; panel.remove(); } };
    }
    window.webRoomExecution = {mount};
})();
