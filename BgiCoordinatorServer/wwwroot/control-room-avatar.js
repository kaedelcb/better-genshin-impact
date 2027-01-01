// 头像只通过已确认的本人执行端读写；自定义原图只在浏览器内解码和裁剪。
(() => {
    const pick = (obj, key) => obj?.[key] ?? obj?.[key[0].toUpperCase() + key.slice(1)];
    const text = value => typeof value === 'string' ? value : '';
    const roleId = /^[0-9]{8}$/;
    const customId = /^custom-[a-f0-9]{64}-[a-f0-9]{32}$/i;
    const validRing = /^#[a-f0-9]{6}$/i;
    const revision = /^[a-f0-9]{64}$/i;
    const validRoom = /^[A-Za-z0-9_-]{1,128}$/;
    const rings = [['浅蓝', '#8FC1E8'], ['冰蓝', '#9FD1E8'], ['青绿', '#6FD8CE'], ['暖红', '#E88A6F'],
        ['紫色', '#C9A0E8'], ['金色', '#D9A84E'], ['草绿', '#A8D878']];
    let dialogNumber = 0;

    function element(tag, label = '', className = '') {
        const node = document.createElement(tag);
        if (label) node.textContent = label;
        if (className) node.className = className;
        return node;
    }
    function button(label, className = 'btn btn-secondary') {
        const node = element('button', label, className);
        node.type = 'button';
        return node;
    }
    function labelled(label, control, className = 'field') {
        const node = element('label', label, className);
        node.append(control);
        return node;
    }
    function statusNode(className) {
        const node = element('p', '', className);
        node.setAttribute('role', 'status');
        return node;
    }
    function fallbackAvatar(uid) {
        const names = ['Furina', 'Ayaka', 'Kazuha', 'Zhongli'];
        const hash = [...uid].reduce((n, c) => (n * 31 + c.charCodeAt(0)) >>> 0, 0);
        return `gengdi-avatars/${names[hash % names.length]}.png`;
    }
    const avatarAsset = id => `gengdi-avatars/${id}.png`;
    function previewImage(width) {
        const image = element('img', '', 'avatar');
        image.alt = '';
        Object.assign(image.style, { width: `${width}px`, height: `${width}px` });
        image.addEventListener('error', () => {
            const fallback = image.dataset.fallback;
            if (fallback && image.getAttribute('src') !== fallback) image.src = fallback;
        });
        return image;
    }
    function paintAvatar(image, member, serverUrl, id = member.avatarId, ring = member.ring) {
        const fallback = fallbackAvatar(member.uid);
        image.dataset.avatarUrl = '';
        image.dataset.fallback = fallback;
        image.style.borderColor = validRing.test(ring) ? ring : '';
        image.src = roleId.test(id) ? avatarAsset(id) : fallback;
        // 与成员卡共用固定 PNG 取图、缓存及失败降级；不把协调服务器地址直接设为 img.src。
        if (customId.test(id) && typeof loadSyncedAvatar === 'function') {
            image.dataset.avatarUrl = `${serverUrl}/api/member-avatars/${id}.png`;
            loadSyncedAvatar(image);
        }
    }
    function roomServer(value) {
        if (!/^https?:\/\//i.test(value) || /[\s\\?#]/.test(value)) throw new Error('执行端返回的协调服务器地址无效。');
        const url = new URL(value);
        if (!['https:', 'http:'].includes(url.protocol) || url.username || url.password || !url.hostname)
            throw new Error('执行端返回的协调服务器地址无效。');
        return window.webRooms?.normalizeServer?.(value) ?? url.href.replace(/\/+$/, '');
    }
    function readSnapshot(reply, targetUid) {
        const raw = reply.data;
        const roomCode = text(pick(raw, 'roomCode')), size = pick(raw, 'size');
        const list = pick(raw, 'members'), catalogItems = pick(raw, 'catalog');
        if (reply.status !== 'ok' || !validRoom.test(roomCode) || pick(raw, 'ownerUid') !== targetUid
            || size !== 128 || !Array.isArray(list) || !Array.isArray(catalogItems))
            throw new Error('执行端头像数据不完整，未采用。');
        const serverUrl = roomServer(text(pick(raw, 'serverUrl')));
        const members = new Map();
        for (const item of list) {
            const uid = text(pick(item, 'uid')), rev = text(pick(item, 'revision'));
            if (!uid || uid.length > 128 || !revision.test(rev) || members.has(uid))
                throw new Error('执行端头像数据中的成员身份未确认，未采用。');
            members.set(uid, { uid, name: text(pick(item, 'name')) || uid, online: pick(item, 'online') === true,
                avatarId: text(pick(item, 'avatarId')), ring: text(pick(item, 'ring')), revision: rev });
        }
        const catalog = new Map();
        for (const item of catalogItems) {
            const id = text(pick(item, 'id'));
            if (!roleId.test(id)) continue;
            catalog.set(id, { id, name: text(pick(item, 'name')), englishName: text(pick(item, 'englishName')), ring: text(pick(item, 'ring')) });
        }
        if (!members.has(targetUid) || !catalog.size) throw new Error('执行端未确认本人成员或角色头像目录。');
        return { roomCode, serverUrl, size, members, catalog, key: JSON.stringify([serverUrl, roomCode]) };
    }

    async function imageFromFile(file) {
        if (!file.size || file.size > 20 * 1024 * 1024) throw new Error('请选择不超过 20 MB 的图片。');
        const header = new Uint8Array(await file.slice(0, 8).arrayBuffer());
        const startsWith = signature => signature.every((byte, i) => header[i] === byte);
        const formats = [
            ['image/png', [137, 80, 78, 71, 13, 10, 26, 10]], ['image/jpeg', [255, 216, 255]], ['image/bmp', [66, 77]],
            ['image/gif', [71, 73, 70, 56, 55, 97]], ['image/gif', [71, 73, 70, 56, 57, 97]]
        ];
        const format = formats.find(([, signature]) => startsWith(signature));
        if (!format) throw new Error('请选择 PNG、JPG、BMP 或 GIF 图片。');
        const blob = file.slice(0, file.size, format[0]);
        function check(width, height) {
            if (!width || !height || width * height > 40_000_000) throw new Error('图片尺寸过大或无效，请换一张图片。');
        }
        // Bitmap 冻结 GIF 等动画的首帧，确保调整时预览和提交使用同一帧。
        if (typeof createImageBitmap === 'function') {
            let bitmap;
            try { bitmap = await createImageBitmap(blob); }
            catch { throw new Error('无法读取图片，请换一张图片。'); }
            try { check(bitmap.width, bitmap.height); return bitmap; }
            catch (error) { bitmap.close(); throw error; }
        }
        const url = URL.createObjectURL(blob);
        try {
            const image = element('img');
            image.src = url;
            try { await image.decode(); } catch { throw new Error('无法读取图片，请换一张图片。'); }
            check(image.naturalWidth, image.naturalHeight);
            const canvas = element('canvas');
            canvas.width = image.naturalWidth; canvas.height = image.naturalHeight;
            const context = canvas.getContext('2d');
            if (!context) throw new Error('浏览器未能生成头像预览。');
            context.drawImage(image, 0, 0);
            return canvas;
        } finally { URL.revokeObjectURL(url); }
    }
    function cropImage(canvas, image, zoom, horizontal, vertical) {
        const { width, height } = image;
        const side = Math.max(1, Math.floor(Math.min(width, height) / zoom));
        const x = Math.floor((width - side) * horizontal), y = Math.floor((height - side) * vertical);
        const context = canvas.getContext('2d');
        if (!context) throw new Error('浏览器未能生成头像预览。');
        context.clearRect(0, 0, canvas.width, canvas.height);
        context.drawImage(image, x, y, side, side, 0, 0, canvas.width, canvas.height);
    }
    function cropPixels(canvas) {
        const bytes = canvas.getContext('2d').getImageData(0, 0, canvas.width, canvas.height).data;
        let binary = '';
        for (let i = 0; i < bytes.length; i += 8192) binary += String.fromCharCode(...bytes.subarray(i, i + 8192));
        return btoa(binary);
    }
    function range(min, max, value) {
        const input = element('input');
        input.type = 'range';
        input.min = min; input.max = max; input.step = '.05'; input.value = value;
        input.style.accentColor = 'var(--gold)';
        return input;
    }

    function openEditor(host, snapshot, member, submit, current, closed) {
        const dialog = element('dialog', '', 'wr-dialog');
        if (typeof dialog.showModal !== 'function') throw new Error('当前浏览器不支持头像选择窗口。');
        const heading = element('h1', '更换成员头像'); heading.id = `room-avatar-title-${++dialogNumber}`;
        Object.assign(heading.style, { fontSize: '18px', color: 'var(--gold)' });
        dialog.setAttribute('aria-labelledby', heading.id);
        dialog.style.overscrollBehavior = 'contain';
        const header = element('header', '', 'wr-dialog-head');
        const titles = element('div');
        titles.append(heading, element('p', `${member.name} · 房间 ${snapshot.roomCode}`, 'wr-muted'));
        header.append(titles);
        const fields = element('div', '', 'wr-fields');
        const preview = element('div', '', 'room-owner-actions');
        const image = previewImage(82);
        const canvas = element('canvas', '', 'avatar');
        Object.assign(canvas.style, { width: '82px', height: '82px' });
        canvas.width = canvas.height = snapshot.size;
        canvas.hidden = true;
        canvas.setAttribute('aria-hidden', 'true');
        const caption = element('p', '当前头像');
        preview.append(image, canvas, caption);
        const file = element('input');
        file.type = 'file'; file.accept = 'image/png,image/jpeg,image/bmp,image/gif,.png,.jpg,.jpeg,.bmp,.gif';
        const fileLabel = labelled('导入自定义图片（仅裁剪后的像素会提交）', file, '');
        const reset = button('恢复默认', 'wr-action');
        const custom = element('div', '', 'room-owner-form'); custom.hidden = true;
        const zoom = range(1, 4, 1), horizontal = range(0, 1, .5), vertical = range(0, 1, .5);
        const ring = element('select');
        for (const [name, color] of rings) {
            const option = element('option', name); option.value = color; ring.append(option);
        }
        ring.value = rings[0][1];
        custom.append(labelled('裁剪缩放', zoom, ''), labelled('水平位置', horizontal, ''),
            labelled('垂直位置', vertical, ''), labelled('描边颜色', ring, ''));
        const search = element('input');
        search.type = 'search'; search.autofocus = true;
        const choices = element('div');
        choices.setAttribute('role', 'group'); choices.setAttribute('aria-label', '角色头像');
        Object.assign(choices.style, { display: 'grid', gridTemplateColumns: 'repeat(auto-fill, minmax(88px, 1fr))', gap: '8px' });
        const catalogStatus = statusNode('wr-muted');
        fields.append(preview, fileLabel, reset, custom, labelled('搜索角色名称（中文或英文）', search, ''), catalogStatus, choices);
        const footer = element('footer', '', 'wr-dialog-actions');
        const status = statusNode('wr-room-status');
        Object.assign(status.style, { flex: '1 0 100%', maxHeight: 'min(7em, 22vh)', overflow: 'auto' });
        const cancel = button('取消', 'wr-action'), save = button('保存头像', 'wr-action wr-primary');
        footer.append(status, cancel, save);
        dialog.append(header, fields, footer);
        host.append(dialog);
        let disposed = false, busy = false, stale = false, importing = false, imageEpoch = 0, draft = null, source = null;
        let outcome = '', unconfirmed = false;
        const active = () => !disposed && dialog.open && current();
        const say = (value, tone = '') => { status.textContent = value; status.dataset.state = tone; };
        function setControls() {
            const locked = !active() || busy || stale;
            file.disabled = reset.disabled = search.disabled = zoom.disabled = horizontal.disabled = vertical.disabled = ring.disabled = locked;
            cancel.disabled = busy;
            save.disabled = locked || importing || draft === null;
            for (const tile of choices.children) tile.disabled = locked;
        }
        function showPreview() {
            if (source && draft === 'custom') {
                cropImage(canvas, source, +zoom.value, +horizontal.value, +vertical.value);
                zoom.setAttribute('aria-valuetext', `${zoom.value} 倍`);
                horizontal.setAttribute('aria-valuetext', `${Math.round(+horizontal.value * 100)}%`);
                vertical.setAttribute('aria-valuetext', `${Math.round(+vertical.value * 100)}%`);
                canvas.style.borderColor = ring.value;
                canvas.hidden = custom.hidden = false;
                image.hidden = true;
                caption.textContent = `自定义头像 · ${snapshot.size} × ${snapshot.size}`;
            } else {
                image.hidden = false;
                canvas.hidden = custom.hidden = true;
                const id = draft ?? member.avatarId, item = snapshot.catalog.get(id);
                paintAvatar(image, member, snapshot.serverUrl, id, draft === null ? member.ring : item?.ring || '');
                caption.textContent = item?.name || (customId.test(id) ? '自定义头像' : '系统默认头像');
            }
        }
        function markChoice() {
            for (const tile of choices.children) {
                const selected = tile.dataset.avatarId === (draft ?? member.avatarId);
                tile.setAttribute('aria-pressed', String(selected));
                tile.classList.toggle('selected', selected);
            }
        }
        function select(id) {
            if (!active() || busy || stale) return;
            ++imageEpoch; importing = false;
            draft = id === member.avatarId ? null : id;
            source?.close?.(); source = null;
            showPreview(); markChoice(); setControls(); say('');
        }
        function renderChoices() {
            const query = search.value.trim().toLowerCase();
            const nodes = [];
            for (const option of snapshot.catalog.values()) {
                if (!option.name.toLowerCase().includes(query) && !option.englishName.toLowerCase().includes(query)) continue;
                const tile = button('', 'wr-action room-owner-item');
                tile.dataset.avatarId = option.id;
                tile.style.alignItems = 'center';
                const thumbnail = previewImage(46); thumbnail.loading = 'lazy'; thumbnail.src = avatarAsset(option.id);
                thumbnail.style.borderColor = validRing.test(option.ring) ? option.ring : '';
                tile.append(thumbnail, element('span', option.name || option.englishName));
                tile.addEventListener('click', () => select(option.id)); nodes.push(tile);
            }
            choices.replaceChildren(...nodes);
            catalogStatus.textContent = nodes.length ? '' : '没有匹配的角色。';
            markChoice(); setControls();
        }
        search.addEventListener('input', renderChoices);
        reset.addEventListener('click', () => select(''));
        for (const slider of [zoom, horizontal, vertical, ring]) slider.addEventListener('input', () => {
            if (active() && !busy && !stale) showPreview();
        });
        file.addEventListener('change', async () => {
            const chosen = file.files?.[0]; file.value = '';
            if (!chosen || !active() || busy || stale) return;
            const token = ++imageEpoch;
            importing = true; setControls(); say('正在从本机读取图片…');
            let original;
            try {
                original = await imageFromFile(chosen);
                if (!active() || token !== imageEpoch) return;
                cropImage(canvas, original, 1, .5, .5);
                source?.close?.(); source = original; original = null; draft = 'custom';
                zoom.value = 1; horizontal.value = vertical.value = .5;
                ring.value = rings.find(([, color]) => color === member.ring)?.[1] || rings[0][1];
                showPreview(); markChoice(); say('可调整裁剪位置、缩放和描边颜色。');
            } catch (error) { if (active() && token === imageEpoch) say(error.message, 'failed'); }
            finally {
                original?.close?.();
                if (token === imageEpoch) { importing = false; setControls(); }
            }
        });
        cancel.addEventListener('click', () => { if (!busy) dialog.close(); });
        dialog.addEventListener('cancel', event => {
            if (busy) { event.preventDefault(); say('正在等待保存回执，暂不能关闭。'); }
        });
        save.addEventListener('click', async () => {
            if (!active() || busy || stale || importing || draft === null) return;
            const payload = { roomCode: snapshot.roomCode, targetUid: member.uid, id: draft };
            if (draft === 'custom') {
                try { payload.pixels = cropPixels(canvas); payload.ring = ring.value; }
                catch { say('无法生成头像像素，请重新导入或选择角色头像。', 'failed'); return; }
            }
            busy = true; setControls(); say('正在请求保存头像…');
            try {
                const reply = await submit(payload, member.revision, (stage, message) => {
                    if (active() && stage !== 'done') say(message);
                });
                if (!active()) return;
                if (reply.status === 'ok') {
                    outcome = reply.message || '协调服务器已确认保存头像。';
                    busy = false;
                    dialog.close('saved');
                } else {
                    unconfirmed = reply.status === 'unknown' || reply.status === 'accepted';
                    stale = true;
                    outcome = unconfirmed ? '头像保存结果待确认。请重新读取原成员头像并核对上次保存；不会自动重发。' :
                        `${reply.message || '本次未保存头像。'} 请重新读取后再编辑。`;
                    cancel.textContent = '关闭';
                    say(outcome, unconfirmed ? 'unconfirmed' : 'failed');
                }
            } catch {
                if (!active()) return;
                stale = unconfirmed = true;
                outcome = '未收到保存回执。请重新读取原成员头像并核对；不会自动重发。';
                cancel.textContent = '关闭';
                say(outcome, 'unconfirmed');
            } finally { busy = false; setControls(); }
        });
        function dispose() {
            if (disposed) return;
            disposed = true; ++imageEpoch;
            source?.close?.(); source = null;
            if (dialog.open) dialog.close();
            dialog.remove();
        }
        dialog.addEventListener('close', () => {
            if (disposed) return;
            const saved = dialog.returnValue === 'saved';
            dispose(); closed(saved, outcome, unconfirmed);
        });
        dialog.showModal();
        showPreview(); renderChoices();
        return dispose;
    }

    function mount(host, adapter) {
        const { uid, instanceId, machineId } = adapter.target;
        const scopedRoom = adapter.roomCode?.() || '';
        const fixedMember = text(adapter.memberUid);
        const panel = element('section', '', 'panel room-owner-form');
        const status = statusNode('note');
        const info = element('p', '头像将同步到同一协调服务器的助手和网页。', 'note');
        const select = element('select');
        const selection = labelled('活动房间成员', select, '');
        const preview = element('div', '', 'room-owner-actions');
        const image = previewImage(64), description = element('p'); preview.append(image, description);
        const actions = element('div', '', 'room-owner-actions');
        const open = button('更换头像', 'btn btn-primary'), reload = button('重新读取');
        actions.append(open, reload);
        panel.append(element('h3', '成员头像'), info, selection, preview, actions, status);
        host.append(panel);
        let disposed = false, loading = false, editor = null, generation = 0;
        let selectedUid = fixedMember || uid, originalKey = text(adapter.target.source?.roomKey), snapshot = null;
        let uncertain = '', mustRead = false, wasPending = false;
        const pending = () => adapter.pending?.();
        const current = () => !disposed && panel.isConnected && adapter.ready()
            && adapter.target.uid === uid && adapter.target.instanceId === instanceId && adapter.target.machineId === machineId
            && !(scopedRoom && adapter.roomCode?.() !== scopedRoom)
            && !(snapshot && adapter.roomCode?.() && adapter.roomCode() !== snapshot.roomCode);
        function update() {
            const ready = current(), member = snapshot?.members.get(selectedUid), item = pending();
            wasPending = !!item;
            selection.hidden = !snapshot || !!fixedMember;
            select.disabled = !ready || loading || !!editor;
            preview.hidden = !member;
            if (member) {
                paintAvatar(image, member, snapshot.serverUrl);
                const avatar = snapshot.catalog.get(member.avatarId)?.name || (customId.test(member.avatarId) ? '自定义头像' : '系统默认头像');
                description.textContent = `${member.name} · ${avatar}`;
            } else image.dataset.avatarUrl = '';
            open.disabled = !ready || !member || loading || !!editor || !!item || mustRead;
            reload.disabled = !ready || loading || !!editor;
        }
        async function load(notice = '') {
            const epoch = ++generation;
            const message = notice || uncertain;
            if (!current()) { status.textContent = '原执行端或活动房间未确认，请重新选择。'; update(); return false; }
            snapshot = null; loading = true; update();
            status.textContent = message || '正在读取原活动房间成员头像…';
            try {
                const reply = await adapter.read('room.avatar.get');
                if (!current() || epoch !== generation) return false;
                if (reply.targetInstanceId !== instanceId) throw new Error('执行端实例已变化，未采用回复。');
                const value = readSnapshot(reply, uid);
                const visibleRoom = adapter.roomCode?.() || scopedRoom;
                if (visibleRoom && value.roomCode !== visibleRoom || originalKey && value.key !== originalKey)
                    throw new Error('原执行端所在房间或协调服务器已变化，请重新打开。');
                originalKey = value.key;
                snapshot = value;
                info.textContent = `活动房间 ${value.roomCode} · 头像将同步到同一协调服务器的助手和网页。`;
                const options = [...value.members.values()].sort((a, b) => (b.uid === uid) - (a.uid === uid)
                    || a.name.localeCompare(b.name, 'zh-Hans') || a.uid.localeCompare(b.uid));
                select.replaceChildren(...options.map(member => {
                    const option = element('option', `${member.name} · ${member.uid}${member.uid === uid ? '（本人）' : !member.online ? '（离线）' : ''}`);
                    option.value = member.uid;
                    return option;
                }));
                mustRead = false;
                if (!value.members.has(selectedUid)) {
                    const option = element('option', '原成员已不在活动房间');
                    option.value = selectedUid; select.prepend(option);
                    status.textContent = '原成员已不在活动房间。' + (fixedMember ? '请回到成员卡重新选择。' : '请选择当前成员。');
                } else status.textContent = message;
                select.value = selectedUid;
                return true;
            } catch (error) {
                if (current() && epoch === generation) status.textContent = (message ? `${message} ` : '') + (error.message || '未读取到头像，请重试。');
                return false;
            } finally { if (epoch === generation) { loading = false; update(); } }
        }
        select.addEventListener('change', () => { selectedUid = select.value; update(); });
        reload.addEventListener('click', () => { if (current() && !loading && !editor) void load(); });
        open.addEventListener('click', () => {
            const base = snapshot, member = base?.members.get(selectedUid);
            if (!current() || !member || editor || loading || mustRead || pending()) return;
            const same = () => current() && snapshot === base && selectedUid === member.uid;
            try {
                editor = openEditor(panel, base, member, async (payload, expectedRevision, onStage) => {
                    if (!same()) return {status:'rejected',message:'原执行端或成员已变化，未提交。'};
                    const reply = await adapter.operate('room.avatar.save', payload,
                        {expectedRevision, onStage, label:`保存 ${member.name} 的头像`});
                    if (reply.status === 'ok' && (reply.targetInstanceId !== instanceId || pick(reply.data,'roomCode') !== base.roomCode
                        || pick(reply.data,'targetUid') !== member.uid)) return {status:'unknown'};
                    return reply;
                }, same, (saved, outcome, unconfirmed) => {
                    editor = null;
                    if (saved) { uncertain = ''; void load(outcome); }
                    else {
                        if (outcome) {
                            status.textContent = outcome;
                            if (unconfirmed) uncertain = outcome;
                            mustRead = true;
                        }
                        update();
                    }
                });
            } catch (error) { status.textContent = error.message; }
            update();
        });
        void load();
        return {
            refresh() {
                if (!current() && !disposed) {
                    ++generation; loading = false;
                    editor?.(); editor = null; snapshot = null;
                    status.textContent = '原执行端或活动房间未确认；如已提交，请在原房间核对。';
                    update();
                } else if (!disposed && !editor && !loading && wasPending && !pending()) {
                    // 共享本人操作入口确认或解除待核对后，先读回最新头像，不能拿旧草稿继续写。
                    uncertain = '';
                    void load();
                }
            },
            dispose() { disposed = true; ++generation; editor?.(); panel.remove(); }
        };
    }
    window.webRoomAvatar = { mount };
})();
