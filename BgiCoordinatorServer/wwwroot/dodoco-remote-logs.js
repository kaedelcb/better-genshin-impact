// 嘟嘟可「远程日志」：对应 PC RemoteMemberLogsWindow 的独立面板。
// 日志来源是本房间（复用主连接）或「协助房间」（独立旁观连接，只读日志；不注册执行端、不接收命令，
// 本房间连接、耕地机和槲寄生继续使用原房间）。请求单独登记，切换顶部成员不会打断面板里的下载。
const rl = { built:false, src:'own', assist:null, connecting:null, pending:new Map(), files:[], fileDate:undefined, selected:-1, member:'', listUid:'', busy:false, version:0, mainEpoch:0, backups:null, backupError:'', backupRequest:0, pack:null };
const RL_HISTORY_KEY = 'bgi.dodoco.assistRooms.v1';
const RL_FULL_DAY_MARKER = 'assistant_runtime.0000-00-00.full-day-scope.log';
const RL_BACKUP_BLOCK = 192 * 1024;
const RL_ARCHIVE_LIMIT = 400 * 1024 * 1024;
const RL_TODAY = () => roomLogLocalDate(Date.now());

function rlValidDay(day) {
    if (typeof day !== 'string' || !/^\d{4}-\d{2}-\d{2}$/.test(day) || day.length !== 10 || day.startsWith('0000')) return false;
    const parsed = new Date(day + 'T00:00:00Z');
    return Number.isFinite(parsed.getTime()) && parsed.toISOString().slice(0, 10) === day;
}
function rlRequestId(day) {
    if (!day) return newRequestId();
    if (!rlValidDay(day)) throw new Error('完整日志日期无效。');
    // randomUUID 在非 HTTPS 站点不一定可用；PC 只识别 32 位十六进制后缀。
    const suffix = Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, '0')).join('');
    return `full.${day.replaceAll('-', '')}.${suffix}`;
}

function rlSource() { return rl.src === 'assist' ? rl.assist : 'own'; }
function rlSourceReady(source) { return source === 'own' ? !!roomReady && !!connection : !!source && source === rl.assist && source.ready === true; }
function rlPlayers(source = rlSource()) {
    const list = source === 'own' ? players : (source?.players || []);
    return [...new Map((Array.isArray(list) ? list : []).filter(p => p && p.playerUid && !String(p.playerUid).startsWith('web_')).map(p => [p.playerUid, p])).values()]
        .sort((a, b) => String(a.playerName || a.playerUid).localeCompare(String(b.playerName || b.playerUid), 'zh-CN'));
}
function rlRoomCode(source = rlSource()) { return source === 'own' ? roomCode : source?.room || ''; }
function rlCapture(source = rlSource()) {
    return { source, code:rlRoomCode(source), conn:source === 'own' ? connection : source?.conn, version:rl.version,
        epoch:source === 'own' ? rl.mainEpoch : source?.epoch };
}
function rlCurrent(ctx) {
    if (!ctx || ctx.source !== rlSource() || !rlSourceReady(ctx.source)) return false;
    const now = rlCapture(ctx.source);
    return now.version === ctx.version && now.conn === ctx.conn && now.code === ctx.code && now.epoch === ctx.epoch;
}
function rlLabel() {
    if (rl.connecting) return '正在连接协助房间…';
    if (rl.src === 'assist') return `协助房间：${rl.assist?.room || ''}${rl.assist?.ready ? '' : '（未连接）'}`;
    return roomReady ? `本房间${roomCode ? '：' + roomCode : ''}` : '本房间（未连接）';
}

// ---------- 请求：按来源连接发送，应答只认同一来源、同一成员、同一 requestId ----------
async function rlSend(ctx, name, payload) {
    if (!rlCurrent(ctx)) throw new Error('日志房间连接未就绪。');
    try { checkGatewayError(await ctx.conn.invoke('Dispatch', makeEnvelope('command', name, { ...payload, roomCode:ctx.code }))); }
    catch (e) { if (!rlCurrent(ctx)) throw new Error('日志房间连接已变化，结果未确认。'); throw e; }
    if (!rlCurrent(ctx)) throw new Error('日志房间连接已变化，结果未确认。');
}
function rlWait(kind, uid, requestId, source, timeout, fileName) {
    const promise = new Promise((resolve, reject) => {
        const p = { kind, uid, requestId, source, fileName, resolve, reject, chunks: [], total: 0, bytes: 0, timer: null };
        p.expire = () => { clearTimeout(p.timer); p.timer = setTimeout(() => { if (rl.pending.delete(requestId)) reject(new Error('等待成员响应超时；可能离线、未开启共享或版本不支持。')); }, timeout); };
        p.expire(); rl.pending.set(requestId, p);
    });
    promise.catch(() => {});
    return promise;
}
function rlFinish(p, error, value) {
    if (!rl.pending.delete(p.requestId)) return;
    clearTimeout(p.timer); if (error) p.reject(new Error(error)); else p.resolve(value);
}
function rlCancel(message, source) { for (const p of [...rl.pending.values()]) if (!source || p.source === source) rlFinish(p, message); }
function rlEvent(env, source) {
    const x = env?.payload || {}, p = rl.pending.get(x.requestId);
    if (!p || p.source !== source || x.uid !== p.uid) return;
    if (env.name === 'log.fileList' && p.kind === 'files') {
        if (!Array.isArray(x.files)) return rlFinish(p, '成员返回的文件列表无效。');
        rlFinish(p, null, x.files.slice(0, 200));
    } else if (env.name === 'log.fileChunk' && p.kind === 'download') {
        if (x.fileName !== p.fileName) return;
        if (x.done && x.totalChunks === 0) return rlFinish(p, '成员正忙、拒绝共享或文件超限，无法确定具体原因。');
        if (!Number.isInteger(x.seq) || !Number.isInteger(x.totalChunks) || x.totalChunks < 1 || x.totalChunks > 400 || x.seq !== p.chunks.length || (p.total && p.total !== x.totalChunks) || typeof x.chunkBase64 !== 'string' || x.chunkBase64.length > 256 * 1024) return rlFinish(p, '日志分块缺失或格式无效。');
        if (typeof x.done !== 'boolean' || x.done !== (x.seq === x.totalChunks - 1)) return rlFinish(p, '日志分块结束标记无效。');
        p.total = x.totalChunks; p.bytes += x.chunkBase64.length;
        if (p.bytes > 100 * 1024 * 1024) return rlFinish(p, '压缩日志超过网页处理上限。');
        p.chunks.push(x.chunkBase64); p.expire();
        if (typeof p.progress === 'function') p.progress(p.chunks.length / p.total);
        if (x.done) { if (p.chunks.length !== p.total) return rlFinish(p, '日志分块不完整。'); rlFinish(p, null, p.chunks); }
    }
}
// 与 PC 共用房间备份协议；不接受客户端路径，不为网页注册执行端身份。
async function rlBackupCommand(ctx, action, payload = {}) {
    if (!rlCurrent(ctx)) throw new Error('日志房间未连接。');
    const response = await ctx.conn.invoke('Dispatch', makeEnvelope('command', 'log.backup', { ...payload, roomCode:ctx.code, action }));
    if (!rlCurrent(ctx)) throw new Error('日志房间连接已变化，结果未确认。');
    if (typeof response?.payload?.error === 'string') throw new Error(response.payload.error);
    checkGatewayError(response);
    if (!response?.payload) throw new Error('服务器未返回房间日志结果。');
    return response.payload;
}
async function rlListBackups(ctx) {
    const reply = await rlBackupCommand(ctx, 'list');
    if (!rlValidDay(reply.day) || !Array.isArray(reply.members)) throw new Error('服务器未提供房间日志备份列表。');
    const members = reply.members.filter(m => typeof m?.uid === 'string' && m.uid && !m.uid.startsWith('web_')).map(m => ({
        uid:m.uid, name:typeof m.name === 'string' && m.name ? m.name : m.uid,
        version:typeof m.version === 'string' && /^[a-f0-9]{32}$/i.test(m.version) ? m.version : ''
    }));
    return { day:reply.day, members, canNotify:reply.canNotify === true || reply.canNotify == null && reply.canUpload === true };
}
async function rlRefreshBackups(ctx = rlCapture()) {
    const request = ++rl.backupRequest;
    if (!rlCurrent(ctx)) return;
    let list = null, error = '';
    try { list = await rlListBackups(ctx); } catch (e) { error = e.message; }
    if (request === rl.backupRequest && rlCurrent(ctx)) { rl.backups = list; rl.backupError = error; rlRender(); }
    return list;
}
function rlPackMembers(source, backups) {
    const members = new Map(rlPlayers(source).map(p => [p.playerUid, { uid:p.playerUid, name:p.playerName || p.playerUid, online:p.online === true }]));
    for (const backup of backups?.members || []) {
        const member = members.get(backup.uid) || { uid:backup.uid, name:backup.name, online:false };
        members.set(backup.uid, { ...member, backup:backup.version ? backup : null });
    }
    return [...members.values()].sort((a, b) => a.name.localeCompare(b.name, 'zh-CN'));
}
async function rlReadBackup(ctx, day, backup, current, limit) {
    const parts = [];
    for (let i = 0; i < 400; i++) {
        if (!current()) throw new Error('已取消下载。');
        const r = await rlBackupCommand(ctx, 'get', { day, targetUid:backup.uid, version:backup.version, offset:i*RL_BACKUP_BLOCK });
        if (typeof r.data !== 'string' || !r.data || r.data.length > RL_BACKUP_BLOCK*4/3 || typeof r.last !== 'boolean') throw new Error('备份分块无效。');
        const bytes = Uint8Array.from(atob(r.data), c => c.charCodeAt(0));
        if (!bytes.length || bytes.length > RL_BACKUP_BLOCK || (!r.last && bytes.length !== RL_BACKUP_BLOCK)) throw new Error('备份分块不完整。');
        parts.push(bytes);
        if (r.last) return roomLogBackupEntries(new Blob(parts), limit, current);
    }
    throw new Error('备份超过允许大小或未传完。');
}

// 启动器有独立配对，不占用成员 UID。文件名在本地由日期生成，服务端不接收远程路径。
let rlHosts = [];
function rlHostStatus(h) {
    if (!h.online) return h.backup ? '离线，已备份' : '离线，未备份';
    return h.shared == null ? '版本不支持' : h.shared ? '在线' : '未共享';
}
async function rlListHosts(ctx) {
    const reply = await rlBackupCommand(ctx, 'hostList');
    if (!Array.isArray(reply.devices) || !rlValidDay(reply.day)) throw new Error('服务端不支持启动器日志');
    return reply.devices.filter(h => typeof h?.id === 'string' && /^[a-f0-9]{32}$/i.test(h.id) && Array.isArray(h.files)).map(h => ({
        ...h, day:reply.day, playerUid:'host:'+h.id, playerName:`小号启动器 · ${h.name} · ${h.id.slice(0,6)} · ${rlHostStatus(h)}`
    }));
}
async function rlRefreshHosts(ctx = rlCapture()) {
    if (!rlCurrent(ctx)) return;
    try { const hosts = await rlListHosts(ctx); if (rlCurrent(ctx)) rlHosts = hosts; }
    catch { if (rlCurrent(ctx)) rlHosts = []; }
    rlRender();
}
function rlRefreshRoom() {
    const ctx = rlCapture();
    rlRefreshHosts(ctx);
    rlRefreshBackups(ctx);
}
async function rlHostDownload(ctx, uid, day, stopped) {
    const args = { targetUid:uid.slice(5), day };
    const opened = await rlBackupCommand(ctx, 'hostOpen', args);
    if (!/^[a-f0-9]{32}$/i.test(opened.version)) throw new Error('启动器未确认请求');
    args.version = opened.version;
    const chunks = [], expires = Date.now() + 50000;
    let finished = false;
    try {
        for (let offset = 0; offset < 4*1024*1024; offset += 98304) {
            let r;
            do {
                if (!rlCurrent(ctx) || stopped()) throw new Error('已取消下载');
                if (Date.now() >= expires) throw new Error('启动器响应超时');
                r = await rlBackupCommand(ctx, 'hostRead', { ...args, offset });
                if (r.pending) await new Promise(resolve => setTimeout(resolve, 500));
            } while (r.pending);
            if (typeof r.data !== 'string' || !r.data.length || r.data.length > 131072 || (!r.last && r.data.length !== 131072)) throw new Error('启动器日志分块无效');
            chunks.push(r.data);
            if (r.last) {
                finished = true;
                const bytes = await roomLogGunzip(chunks, 16*1024*1024);
                if (!rlCurrent(ctx) || stopped()) throw new Error('已取消下载');
                return { bytes, backup:opened.backup };
            }
        }
        throw new Error('启动器日志过大');
    } finally {
        if (!finished && rlCurrent(ctx)) rlBackupCommand(ctx, 'hostCancel', args).catch(() => {});
    }
}
async function rlRequestFiles(ctx, uid, day) {
    if (uid.startsWith('host:')) {
        const host = (await rlListHosts(ctx)).find(h => h.playerUid === uid);
        if (!host) throw new Error('房间配对已变化');
        if (!host.backup && (!host.online || !host.shared)) throw new Error(rlHostStatus(host));
        return host.files.filter(f => rlValidDay(f?.day)).map(f => ({
            name:`host_launcher.${f.day}.log`, size:f.size, lastWrite:f.day+'T00:00:00', backup:host.backup
        }));
    }
    const id = rlRequestId(day), wait = rlWait('files', uid, id, ctx.source, 20000);
    try { await rlSend(ctx, 'log.requestFiles', { targetUid:uid, requestId:id }); return await wait; }
    catch (e) { const p = rl.pending.get(id); if (p) rlFinish(p, e.message); throw e; }
}
async function rlRequestDownload(ctx, uid, fileName, progress, day, limit) {
    if (uid.startsWith('host:')) {
        const match = /^host_launcher\.(\d{4}-\d{2}-\d{2})\.log$/.exec(fileName);
        if (!match) throw new Error('无效启动器日志名');
        return (await rlHostDownload(ctx, uid, match[1], () => !d('rlDialog')?.open)).bytes;
    }
    const id = rlRequestId(day), wait = rlWait('download', uid, id, ctx.source, 30000, fileName);
    rl.pending.get(id).progress = progress;
    try { await rlSend(ctx, 'log.requestDownload', { targetUid:uid, requestId:id, fileName }); return await roomLogGunzip(await wait, limit); }
    catch (e) { const p = rl.pending.get(id); if (p) rlFinish(p, e.message); throw e; }
}

// ---------- 本房间连接变化（control-room.js 调用） ----------
function rlConnection(online) {
    if (!online) {
        rl.mainEpoch++;
        if (rl.src === 'own') rlResetRequests('本房间连接已断开，结果未确认。');
        else rlCancel('本房间连接已断开，结果未确认。', 'own');
    }
    if (rl.src === 'own' && online) {
        rlStatus('已连接本房间，请选择成员获取日志列表。');
        if (d('rlDialog')?.open) rlRefreshRoom();
    }
    rlRender();
}
function rlMembersChanged() { if (rl.src === 'own') rlRender(); }

// ---------- 协助房间：独立旁观连接 ----------
function rlAssistPlayers(assist, update) {
    if (!update || typeof update !== 'object') return;
    const wasReady = assist.ready;
    if (update.full) { assist.players = Array.isArray(update.players) ? update.players : []; assist.ready = true; assist.error = ''; }
    else {
        if (!assist.ready) return;
        const byUid = new Map(assist.players.map(p => [p.playerUid, p]));
        for (const p of update.changed || []) if (p && p.playerUid) byUid.set(p.playerUid, p);
        for (const uid of update.removed || []) byUid.delete(uid);
        assist.players = [...byUid.values()];
    }
    if (rl.assist === assist) { if (!wasReady && assist.ready && d('rlDialog')?.open) rlRefreshRoom(); rlRender(); }
}
async function rlCloseAssist(assist) {
    if (!assist || assist.closed) return;
    assist.closed = true; assist.ready = false;
    rlCancel('日志房间已切换，原请求结果未确认。', assist);
    try { await assist.conn?.stop(); } catch { /* 释放失败不影响本房间 */ }
}
async function rlConnectAssist(room, pass) {
    if (rl.connecting) return false;
    room = String(room || '').trim();
    if (!room || !pass) { rlStatus('请输入房间号和密码。'); return false; }
    let address = '/gateway';
    if (window.bgiLocalBridge) { try { address = window.bgiLocalBridge.gatewayUrl(); } catch (e) { rlStatus(e.message); return false; } }
    const assist = { room, conn:null, players:[], ready:false, error:'', closed:false, epoch:0, uid:'web_logviewer_' + newRequestId() };
    const builder = new signalR.HubConnectionBuilder();
    assist.conn = (window.bgiLocalBridge ? builder.withUrl(address, { withCredentials: false }) : builder.withUrl(address))
        .withAutomaticReconnect([0, 2000, 10000, 30000]).build();
    let settle; const first = new Promise(resolve => settle = resolve);
    assist.conn.on('evt', env => {
        if (!env || typeof env !== 'object' || assist.closed) return;
        if (env.name === 'control.playersUpdated') { rlAssistPlayers(assist, env.payload); if (env.payload?.full) settle(null); }
        else if (env.name === 'control.joinRejected') {
            assist.ready = false; assist.error = '连接被拒绝：' + (env.payload?.reason || '加入被拒绝');
            settle(assist.error); if (rl.assist === assist) { rlResetRequests(assist.error); rlRender(); }
        } else rlEvent(env, assist);
    });
    // 与 PC 相同：独立 web_ 身份 + isRemote，不进入成员列表、不接收任务命令。
    const join = async () => {
        checkGatewayError(await assist.conn.invoke('Query', makeEnvelope('query', 'session.hello', { clientKind: 'web', clientVersion: WEB_CLIENT_VERSION, protocolVersion: PROTOCOL_VERSION, capabilities: [] })));
        checkGatewayError(await assist.conn.invoke('Dispatch', makeEnvelope('command', 'control.joinRoom', { roomCode: room, password: pass, playerUid: assist.uid, playerName: '日志协助', allowedUids: [], isRemote: true, clientInstanceId: '' })));
    };
    const dropped = message => {
        assist.ready = false; assist.players = []; assist.error = message; assist.epoch++;
        if (rl.assist === assist) { rlResetRequests(message); rlRender(); }
        else rlCancel(message, assist);
    };
    assist.conn.onreconnecting(() => { if (!assist.closed) dropped('协助房间已断线，等待重连；也可返回本房间。'); });
    assist.conn.onreconnected(() => { if (!assist.closed) join().catch(e => dropped('重新加入协助房间失败：' + e.message)); });
    assist.conn.onclose(() => { if (!assist.closed) dropped('协助房间连接已关闭，请返回本房间或重新连接。'); });

    const token = { assist }; rl.connecting = token; rlStatus('正在连接协助房间…'); rlRender();
    let timer = null;
    try {
        await assist.conn.start(); await join();
        // join 的应答不代表认证成功；收到认证后的完整成员快照才切换面板。
        const rejection = await Promise.race([first, new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('连接协助房间超时，请检查房间与网络。')), 15000); })]);
        if (rejection) throw new Error(rejection);
        if (!assist.ready) throw new Error(assist.error || '协助房间连接已断开。');
        if (rl.connecting !== token) { await rlCloseAssist(assist); return false; }
        const old = rl.assist;
        rlResetRequests('日志房间已切换，原请求结果未确认。');
        rl.assist = assist; rl.src = 'assist'; rlRefreshRoom();
        rlStatus(rlPlayers(assist).some(p => p.online) ? '已连接协助房间，请选择成员获取日志列表。' : '已连接协助房间，当前没有在线成员。');
        if (old) rlCloseAssist(old);
        return true;
    } catch (e) {
        await rlCloseAssist(assist);
        if (rl.connecting === token) rlStatus(/^连接/.test(e.message) ? e.message : '连接协助房间失败：' + e.message);
        return false;
    } finally {
        clearTimeout(timer);
        if (rl.connecting === token) rl.connecting = null;
        rlRender();
    }
}
function rlReturnToOwn() {
    rl.connecting = null;
    const old = rl.assist;
    rlResetRequests('已返回本房间，原请求结果未确认。');
    rl.assist = null; rl.src = 'own'; rlRefreshRoom();
    if (old) rlCloseAssist(old);
    rlStatus('已返回本房间，请选择成员获取日志列表。');
    rlRender();
}
function rlResetRequests(message) {
    rlHosts = []; rl.backups = null; rl.backupError = ''; rl.backupRequest++;
    if (roomLogs.running) roomLogs.cancel = true;
    rl.version++; rlCancel(message);
    rl.files = []; rl.fileDate = undefined; rl.selected = -1; rl.listUid = ''; rl.member = ''; rl.busy = false;
    rlStatus(message); rlProgress(undefined);
    roomLogs.lastStatus = ''; roomLogs.lastProgress = undefined;
    if (rl.built) { d('roomLogStatus').hidden = true; d('roomLogProgress').hidden = true; rlDrawFiles(); }
}

// ---------- 协助房间记录：按服务器地址分开，保存在此浏览器 ----------
function rlHistoryScope() { try { return window.bgiLocalBridge ? window.bgiLocalBridge.gatewayUrl() : location.origin; } catch { return location.origin; } }
function rlHistoryAll() { const all = JSON.parse(localStorage.getItem(RL_HISTORY_KEY) || '[]'); if (!Array.isArray(all)) throw new Error('房间记录格式无效'); return all; }
function rlHistory() {
    try { const scope = rlHistoryScope(); return rlHistoryAll().filter(r => r && r.scope === scope && typeof r.room === 'string').sort((a, b) => (b.lastUsed || 0) - (a.lastUsed || 0)); }
    catch { return []; }
}
function rlRemember(room, pass) {
    try {
        const scope = rlHistoryScope(), all = rlHistoryAll().filter(r => !(r && r.scope === scope && r.room === room)); // 损坏的记录不覆盖
        all.push({ scope, room, password: pass, lastUsed: Date.now() });
        localStorage.setItem(RL_HISTORY_KEY, JSON.stringify(all)); return '';
    } catch (e) { return '；房间记录保存失败：' + e.message; }
}
function rlForget(room) {
    try { const scope = rlHistoryScope(); localStorage.setItem(RL_HISTORY_KEY, JSON.stringify(rlHistoryAll().filter(r => !(r && r.scope === scope && r.room === room)))); return true; }
    catch (e) { rlAssistStatus('删除记录失败：' + e.message); return false; }
}

// ---------- 面板 ----------
// 日志浏览左栏的入口（dodoco-web.js 渲染时调用）；本机直连页同样可用，经服务器或协助房间读取。
function roomLogMount(host) {
    if (!host) return;
    const box = document.createElement('section');
    box.className = 'dd-room-logs';
    box.innerHTML = `<div class="dd-room-logs-head"><div><h3>远程日志</h3><p id="rlEntryHint" class="dodoco-hint"></p></div><button id="rlEntry" class="dd-btn" title="打开远程成员日志窗口，选择成员、获取列表并下载日志">远程日志</button></div>`;
    host.appendChild(box);
    d('rlEntry').onclick = rlOpenDialog;
    rlEntryHint();
}
function rlEntryHint() {
    const el = d('rlEntryHint'); if (!el) return;
    el.textContent = roomLogs.running ? '日志收集中…' : rl.src === 'assist' ? `${rlLabel()} · 可返回本房间` : '浏览单个日志、打包成员整日原始日志或下载全房间当天日志，也可协助其他房间';
}
function rlBuild() {
    if (rl.built) return;
    rl.built = true;
    const dlg = document.createElement('dialog');
    dlg.id = 'rlDialog'; dlg.className = 'dd-rl-dialog'; dlg.setAttribute('aria-labelledby', 'rlTitle');
    dlg.innerHTML = `<header class="dd-rl-head"><div class="dd-rl-title"><h2 id="rlTitle">远程成员日志</h2><span id="rlRoomLabel" class="dd-rl-room"></span></div><div class="dd-actions"><button id="rlAssistToggle" class="dd-btn dd-btn-sm" title="输入房间号和密码，仅切换日志面板">协助房间</button><button id="rlReturn" class="dd-btn dd-btn-sm" hidden>返回本房间</button><button id="rlClose" class="dd-btn dd-btn-sm dd-btn-quiet">关闭</button></div></header>
<form id="rlAssistForm" class="dd-rl-assist" hidden><h3>查看其他房间成员日志</h3><p class="dodoco-hint">仅切换此日志面板；本房间的连接、耕地机和槲寄生继续使用原房间。</p><div id="rlHistoryRow" class="dd-rl-history" hidden><label class="dd-field dd-grow"><span>已记录房间</span><select id="rlHistory"></select></label><button type="button" id="rlForget" class="dd-btn dd-btn-sm dd-btn-quiet">删除此记录</button></div><div class="dd-rl-cred"><label class="dd-field"><span>被协助房间号</span><input id="rlRoom" autocomplete="off"></label><label class="dd-field"><span>房间密码</span><input id="rlPassword" type="password" autocomplete="off"></label></div><p class="dodoco-hint">成功连接后记录在此浏览器（含密码），可随时删除。</p><p id="rlAssistStatus" class="dd-rl-assist-status" role="status"></p><div class="dd-actions dd-rl-assist-actions"><button type="button" id="rlAssistCancel" class="dd-btn dd-btn-quiet">取消</button><button type="submit" id="rlConnect" class="dd-btn dd-btn-primary">连接</button></div></form>
<div class="dd-actions dd-rl-batch"><button id="rlPackStart" class="dd-btn dd-btn-sm" type="button">打包成员完整日志</button><button id="roomLogStart" class="dd-btn dd-btn-sm" type="button" title="收集当前日志房间当天的 BGI、助手和小号启动器日志；离线成员仅取得可用的当天分房备份">下载全房间当天日志</button><button id="roomLogCancel" class="dd-btn dd-btn-sm dd-btn-quiet" type="button" hidden>取消批量下载</button></div>
<section id="rlBackupControls" class="dd-rl-backup" hidden><p id="rlBackupHint" class="dodoco-hint"></p><div class="dd-actions"><button id="rlNotify" class="dd-btn dd-btn-sm" type="button" hidden>通知全员备份</button><button id="rlManageBackup" class="dd-btn dd-btn-sm" type="button" hidden>打开日志备份管理</button></div></section>
<progress id="roomLogProgress" class="dd-rl-bar" max="1" value="0" aria-label="批量下载进度" hidden></progress>
<div class="dd-rl-filters"><label class="dd-field dd-grow"><span>成员</span><select id="rlMember" title="选择在线执行端、离线备份成员或已配对的启动器"></select></label><label class="dd-field"><span>日期</span><select id="rlDate" title="按文件最后修改日期筛选"></select></label><button id="rlFetch" class="dd-btn" title="向选中成员请求日志文件列表（需对方开启「共享日志文件」）">获取列表</button></div>
<div id="rlFiles" class="dodoco-file-list dd-rl-files" aria-label="远程日志文件"></div>
<div class="dd-rl-messages"><p id="rlStatus" class="dodoco-status" role="status"></p><p id="roomLogStatus" class="dd-room-logs-status" role="status" hidden></p></div>
<footer class="dd-rl-foot"><div class="dd-actions"><button id="rlDownload" class="dd-btn dd-btn-primary" title="保存到浏览器下载目录，并在日志浏览中打开">下载</button><button id="rlOpen" class="dd-btn" title="不保存文件，直接在日志浏览中查看">在日志浏览中打开</button><span id="rlCount" class="dodoco-hint"></span></div><progress id="rlProgress" class="dd-rl-bar" max="1" value="0" hidden></progress></footer>`;
    document.body.appendChild(dlg);
    d('rlClose').onclick = () => dlg.close();
    d('rlAssistToggle').onclick = () => rlShowAssist(d('rlAssistForm').hidden);
    d('rlAssistCancel').onclick = () => rlShowAssist(false);
    d('rlReturn').onclick = rlReturnToOwn;
    d('rlHistory').onchange = rlFillHistory;
    d('rlRoom').oninput = () => { const sel = d('rlHistory'); if (sel.value && d('rlRoom').value.trim() !== sel.value) { sel.value = ''; d('rlPassword').value = ''; d('rlForget').disabled = true; } };
    d('rlForget').onclick = () => { const room = d('rlHistory').value; if (room && rlForget(room)) { rlLoadHistory(false); d('rlRoom').value = ''; d('rlPassword').value = ''; rlAssistStatus('已删除该房间的记录。'); } };
    d('rlAssistForm').onsubmit = async e => {
        e.preventDefault();
        const room = d('rlRoom').value.trim(), pass = d('rlPassword').value;
        rlAssistStatus('正在连接…');
        const ok = await rlConnectAssist(room, pass);
        d('rlPassword').value = '';
        if (ok) { const warn = rlRemember(room, pass); if (warn) rlStatus(d('rlStatus').textContent + warn); rlShowAssist(false); }
        else rlAssistStatus(d('rlStatus').textContent);
        rlRender();
    };
    d('rlMember').onchange = e => {
        rl.member = e.target.value;
        if (rl.listUid !== rl.member) { rl.files = []; rl.listUid = ''; rl.selected = -1; rlDrawFiles(); }
        rlRender();
    };
    d('rlDate').onchange = e => { rl.fileDate = e.target.value; rl.selected = -1; rlDrawFiles(); rlRender(); };
    d('rlFetch').onclick = rlFetch;
    d('rlDownload').onclick = () => rlTakeFile(true);
    d('rlOpen').onclick = () => rlTakeFile(false);
    d('roomLogStart').onclick = () => roomLogRun();
    d('rlPackStart').onclick = rlOpenPack;
    d('rlNotify').onclick = rlNotifyBackup;
    d('rlManageBackup').onclick = () => {
        if (!rlCanManageBackup() || rl.busy || roomLogs.running) return;
        dlg.close(); showProduct('gengdi'); webOpenOwnerView('logs');
    };
    d('roomLogCancel').onclick = () => {
        roomLogs.cancel = true;
        rlCancel('已取消批量下载。');
        roomLogSetStatus('正在取消…');
    };
}
function rlOpenDialog() {
    rlBuild();
    const dlg = d('rlDialog');
    if (!rl.statusText) rlStatus(rlSourceReady(rlSource()) ? '请选择成员获取日志列表。' : rl.src === 'own' ? '本房间未连接；可点「协助房间」连接其他房间查看成员日志。' : '协助房间未连接。');
    rlRender(); rlDrawFiles();
    if (roomLogs.lastStatus) roomLogSetStatus(roomLogs.lastStatus);
    if (!dlg.open) dlg.showModal();
    rlRefreshRoom();
}
function rlShowAssist(show) {
    const form = d('rlAssistForm'); if (!form) return;
    form.hidden = !show; d('rlAssistToggle').classList.toggle('active', show);
    if (show) { rlAssistStatus(''); rlLoadHistory(true); (d('rlPassword').value ? d('rlConnect') : d('rlRoom')).focus(); }
}
function rlAssistStatus(text) { const el = d('rlAssistStatus'); if (el) el.textContent = text; }
function rlLoadHistory(selectLatest) {
    const entries = rlHistory(), sel = d('rlHistory');
    sel.innerHTML = '<option value="">（不使用记录）</option>' + entries.map(r => `<option value="${de(r.room)}">${de(r.room)}</option>`).join('');
    d('rlHistoryRow').hidden = !entries.length;
    sel.value = selectLatest && entries.length ? entries[0].room : '';
    rlFillHistory();
}
function rlFillHistory() {
    const room = d('rlHistory').value, entry = rlHistory().find(r => r.room === room);
    d('rlForget').disabled = !entry;
    if (!entry) return;
    d('rlRoom').value = entry.room; d('rlPassword').value = typeof entry.password === 'string' ? entry.password : '';
    rlAssistStatus(entry.password ? '已填入记录，可直接连接或选择其他房间。' : '这条记录没有密码，请重新输入。');
}
function rlStatus(text) { rl.statusText = text; const el = d('rlStatus'); if (el) el.textContent = text; }
function rlProgress(value) { const bar = d('rlProgress'); if (!bar) return; bar.hidden = value === undefined; if (value !== undefined) bar.value = value; }
function rlCanSingle() { return rlSourceReady(rlSource()) && !rl.busy && !roomLogs.running && !rl.connecting; }
function rlOfflineMember(uid) {
    const backup = rl.backups?.members.find(m => m.uid === uid);
    return backup && !rlPlayers().some(p => p.playerUid === uid && p.online) ? backup : null;
}
function rlRender() {
    rlEntryHint();
    if (!rl.built) return;
    const source = rlSource(), ready = rlSourceReady(source), canUse = rlCanSingle();
    const options = ready ? rlPackMembers(source, rl.backups).filter(m => m.online || rl.backups?.members.some(b => b.uid === m.uid)) : [];
    const members = options.map(m => ({playerUid:m.uid, playerName:m.name + (m.online ? '' : m.backup ? ' · 离线，已备份' : ' · 离线，无可用备份')}));
    if (ready) members.push(...rlHosts);
    d('rlRoomLabel').textContent = rlLabel();
    d('rlReturn').hidden = !(rl.src === 'assist' || rl.connecting);
    d('rlConnect').disabled = !!rl.connecting;
    if (rl.member && !members.some(p => p.playerUid === rl.member)) {
        rl.member = ''; rl.files = []; rl.selected = -1; rl.listUid = ''; rlDrawFiles();
    }
    const sel = d('rlMember'), offline = rlOfflineMember(rl.member);
    sel.innerHTML = `<option value="">${ready ? (members.length ? '选择成员或启动器' : '没有可选成员') : '房间未连接'}</option>` + members.map(p => `<option value="${de(p.playerUid)}" ${p.playerUid === rl.member ? 'selected' : ''}>${de(p.playerName || p.playerUid)}</option>`).join('');
    sel.disabled = !canUse;
    d('rlDate').disabled = !canUse || !!offline;
    const fetch = d('rlFetch'), fetchLabel = offline ? '下载当天备份' : '获取列表';
    fetch.disabled = !canUse || !rl.member || !!offline && !offline.version;
    if (fetch.textContent !== fetchLabel) { fetch.textContent = fetchLabel; rlDrawFiles(); }
    fetch.title = offline ? '只含备份时已有的本房间分段，不是全天原始日志' : '向选中成员请求日志文件列表（需对方开启「共享日志文件」）';
    const file = rlShownFiles()[rl.selected]?.[0];
    d('rlDownload').disabled = d('rlOpen').disabled = !canUse || !!offline || !file || rl.listUid !== rl.member;
    d('rlPackStart').disabled = !canUse;
    rlSyncBackupControls();
    rlPackSync();
    roomLogSyncButtons();
}
function rlCanManageBackup() {
    return rl.src === 'own' && typeof webOpenOwnerView === 'function' && !!window.webRoomLogTools
        && (rlSourceReady('own') || window.bgiLocalBridge?.available);
}
function rlSyncBackupControls() {
    const panel = d('rlBackupControls'), notify = d('rlNotify'), manage = d('rlManageBackup'), list = rl.backups;
    const showNotify = rl.src === 'own' && list?.canNotify === true, showManage = rlCanManageBackup();
    panel.hidden = !list && !showManage;
    notify.hidden = !showNotify;
    notify.disabled = !showNotify || !rlCanSingle();
    manage.hidden = !showManage;
    manage.disabled = !showManage || rl.busy || !!rl.connecting || roomLogs.running;
    d('rlBackupHint').textContent = list ? `当天房间备份：${list.day}（北京时间，只含备份时已有的本房间日志）。`
        : showManage ? '在日志备份管理中可通过本人授权的执行端备份本机日志和通知全员。' : '';
}
function rlNotifyStatus(reply) {
    const {notified, launchers = 0} = reply || {};
    if (!Number.isSafeInteger(notified) || notified < 0 || !Number.isSafeInteger(launchers) || launchers < 0) throw new Error('未收到有效的通知回执。');
    return notified || launchers ? `已向 ${notified} 个在线执行端、${launchers} 个启动器发出备份通知；上传结果待确认。` : '没有可通知的在线执行端或启动器。';
}
async function rlNotifyBackup() {
    if (rl.src !== 'own' || !rlCanSingle() || rl.backups?.canNotify !== true) return;
    const ctx = rlCapture();
    rl.busy = true; rlRender(); rlStatus('正在通知本房间在线成员和启动器…');
    try {
        const list = await rlListBackups(ctx);
        if (!list.canNotify) throw new Error('仅本房间登记的成员可通知备份。');
        const result = await rlBackupCommand(ctx, 'notify', { day:list.day });
        if (rlCurrent(ctx)) rlStatus(rlNotifyStatus(result));
    } catch (e) { if (rlCurrent(ctx)) rlStatus('备份通知未确认：' + e.message); }
    finally { if (rl.version === ctx.version) { rl.busy = false; rlRender(); } }
}

function rlBuildPack() {
    const dlg = document.createElement('dialog');
    dlg.id = 'rlPackDialog'; dlg.className = 'dd-rl-dialog'; dlg.setAttribute('aria-labelledby', 'rlPackTitle');
    dlg.innerHTML = `<header class="dd-rl-head"><div class="dd-rl-title"><h2 id="rlPackTitle">打包成员完整日志</h2><span id="rlPackRoom" class="dd-rl-room"></span></div><button id="rlPackClose" class="dd-btn dd-btn-sm dd-btn-quiet" type="button">关闭</button></header>
<form id="rlPackForm" class="dd-rl-pack"><p class="dodoco-hint">在线成员提供所选日期的 BGI 和助手原始日志，包括入房前、离房后、其他房间和未连接期间，需对方开启共享。离线成员仅能取得同一天的本房间备份，不是全天原始日志。</p>
<div class="dd-rl-filters"><label class="dd-field"><span>日志日期</span><input id="rlPackDay" type="date" required></label><button id="rlPackAll" type="button" class="dd-btn dd-btn-sm">全选</button><button id="rlPackNone" type="button" class="dd-btn dd-btn-sm dd-btn-quiet">取消全选</button></div>
<fieldset class="dd-rl-picks"><legend>成员</legend><div id="rlPackMembers" class="dd-rl-pick-list"></div></fieldset>
<p id="rlPackStatus" class="dodoco-status" role="status"></p><div class="dd-actions dd-rl-assist-actions"><button id="rlPackDownload" type="submit" class="dd-btn dd-btn-primary">下载 ZIP</button></div></form>`;
    document.body.appendChild(dlg);
    d('rlPackClose').onclick = () => dlg.close();
    dlg.addEventListener('close', () => { if (!dlg.open) rl.pack = null; });
    d('rlPackForm').oninput = rlPackSync;
    const check = selected => { for (const input of d('rlPackMembers').querySelectorAll('input')) input.checked = selected; rlPackSync(); };
    d('rlPackAll').onclick = () => check(true);
    d('rlPackNone').onclick = () => check(false);
    d('rlPackForm').onsubmit = e => {
        e.preventDefault();
        const pack = rl.pack, day = d('rlPackDay').value;
        if (!pack || d('rlPackDownload').disabled || !rlCurrent(pack.ctx) || !rlValidDay(day) || day > RL_TODAY()) return;
        const selected = [...d('rlPackMembers').querySelectorAll('input:checked')].map(el => pack.members[Number(el.value)].uid);
        if (!selected.length) return;
        dlg.close();
        roomLogRun({ mode:'full', date:day, ctx:pack.ctx, selected });
    };
    return dlg;
}
async function rlOpenPack() {
    if (!rlCanSingle()) return;
    const dlg = d('rlPackDialog') || rlBuildPack();
    const pack = { ctx:rlCapture(), loading:true, members:[] };
    rl.pack = pack;
    d('rlPackRoom').textContent = rlLabel();
    const date = d('rlPackDay'); date.value = date.max = RL_TODAY();
    d('rlPackMembers').replaceChildren();
    dlg.showModal(); rlPackSync();
    await rlRefreshBackups(pack.ctx);
    if (rl.pack !== pack || !dlg.open || !rlCurrent(pack.ctx)) return;
    pack.members = rlPackMembers(pack.ctx.source, rl.backups);
    d('rlPackMembers').innerHTML = pack.members.map((m, i) => `<label class="dd-rl-pick"><input type="checkbox" value="${i}" checked><span><strong>${de(m.name)}</strong><small>${de(m.uid)} · <span data-pack-info="${i}"></span></small></span></label>`).join('');
    pack.loading = false;
    rlPackSync();
}
function rlPackSync() {
    const pack = rl.pack;
    if (!pack || !d('rlPackDialog')?.open) return;
    const day = d('rlPackDay').value, current = rlCurrent(pack.ctx) && d('rlDialog').open;
    const inputs = [...d('rlPackMembers').querySelectorAll('input')], picked = inputs.filter(el => el.checked).length;
    const choose = current && !pack.loading && !!inputs.length;
    d('rlPackDay').disabled = !current;
    d('rlPackAll').disabled = !choose || picked === inputs.length;
    d('rlPackNone').disabled = !choose || !picked;
    d('rlPackDownload').disabled = !choose || !picked || !rlValidDay(day) || day > RL_TODAY();
    for (const [i, el] of [...d('rlPackMembers').querySelectorAll('[data-pack-info]')].entries()) {
        const m = pack.members[i];
        el.textContent = m.online ? '在线 · 读取所选日期原始日志' : !rl.backups ? '离线 · 房间备份未确认，不完整' : m.backup && day === rl.backups.day
            ? '离线 · 可读取当天分房备份，不完整' : '离线 · 无所选日期的可用备份，不完整';
        inputs[i].disabled = !choose;
    }
    d('rlPackStatus').textContent = !current ? '日志房间连接已变化，请关闭后重新选择。' : pack.loading ? '正在读取当前房间的成员和备份…' : !inputs.length
        ? '当前房间没有可识别的成员。' : !day || day > RL_TODAY() ? '请选择不晚于今天的日期。'
            : `已选 ${picked} / ${inputs.length} 人。${rl.backupError ? '房间备份不可用：' + rl.backupError : ''}`;
}

function rlShownFiles() {
    return rl.files.map((f, i) => [f, i]).filter(([f]) => !rl.fileDate || roomLogLocalDate(f.lastWrite) === rl.fileDate);
}
function rlDrawFiles() {
    const host = d('rlFiles'), dateSel = d('rlDate'); if (!host) return;
    const offline = rlOfflineMember(rl.member);
    if (offline) {
        host.innerHTML = `<p class="dd-empty">${offline.version ? '成员离线，可下载当天的本房间备份；只含备份时已有的分段。' : '成员离线，当前没有可下载的房间备份。'}</p>`;
        d('rlCount').textContent = '';
        return;
    }
    const today = RL_TODAY(), dates = [...new Set(rl.files.map(f => roomLogLocalDate(f.lastWrite)).filter(Boolean))].sort().reverse();
    if (rl.fileDate === undefined) rl.fileDate = rl.files.length && !dates.includes(today) ? '' : today;
    const options = [...new Set([today, ...dates])].sort().reverse();
    dateSel.innerHTML = '<option value="">全部日期</option>' + options.map(x => `<option value="${x}">${x}${x === today ? '（今天）' : ''}</option>`).join('');
    dateSel.value = rl.fileDate;
    const shown = rlShownFiles(), size = n => { n = Number(n) || 0; return n >= 1048576 ? (n / 1048576).toFixed(1) + ' MB' : n >= 1024 ? Math.round(n / 1024) + ' KB' : n + ' 字节'; };
    const when = v => { const t = new Date(v); return Number.isFinite(t.getTime()) ? t.toLocaleString('zh-CN', { hour12: false }) : String(v || ''); };
    host.innerHTML = shown.length ? shown.map(([f], k) => `<button class="dodoco-file${k === rl.selected ? ' active' : ''}" data-rl-file="${k}" aria-pressed="${k === rl.selected}"><span class="dd-file-name">${de(f.name)}</span><small>${de(when(f.lastWrite))} · ${size(f.size)}</small></button>`).join('')
        : `<p class="dd-empty">${rl.files.length ? (rl.fileDate ? `${rl.fileDate} 没有日志文件，可选择其他日期或全部日期` : '没有日志文件') : rl.listUid ? '成员返回空列表：可能未开启「共享日志文件」，也可能没有可共享的日志' : '选择成员后点「获取列表」'}</p>`;
    host.querySelectorAll('[data-rl-file]').forEach(b => { b.onclick = () => { rl.selected = Number(b.dataset.rlFile); rlDrawFiles(); rlRender(); }; b.ondblclick = () => rlTakeFile(false); });
    d('rlCount').textContent = rl.files.length ? `显示 ${shown.length} 个` : '';
}
async function rlFetch() {
    const ctx = rlCapture(), uid = rl.member;
    if (!uid || !rlCanSingle()) return;
    const offline = rlOfflineMember(uid);
    if (offline) {
        if (offline.version) await roomLogRun({mode:'backup', date:rl.backups.day, ctx, selected:[uid]});
        return;
    }
    rl.busy = true; rl.files = []; rl.selected = -1; rl.listUid = ''; rl.fileDate = undefined; rlDrawFiles(); rlRender();
    rlStatus('正在等待成员返回日志列表…');
    try {
        const files = await rlRequestFiles(ctx, uid);
        if (!rlCurrent(ctx) || uid !== rl.member || rlOfflineMember(uid)) return;
        rl.files = files; rl.listUid = uid; rl.fileDate = undefined;
        rlStatus(files.length ? (files[0].backup ? '已取得启动器当天备份列表，显示压缩大小。' : `返回 ${files.length} 个日志文件。`) : '成员返回空列表：可能未开启「共享日志文件」，也可能没有可共享的日志。');
    } catch (e) { if (rlCurrent(ctx)) rlStatus('获取日志列表未完成：' + e.message); }
    finally { if (ctx.version === rl.version) { rl.busy = false; rlDrawFiles(); rlRender(); } }
}
async function rlTakeFile(save) {
    const file = rlShownFiles()[rl.selected]?.[0], ctx = rlCapture(), uid = rl.listUid;
    if (!file || !uid || !rlCanSingle() || uid !== rl.member || rlOfflineMember(uid)) return;
    const member = rlPlayers(ctx.source).concat(rlHosts).find(p => p.playerUid === uid), who = member?.playerName || uid, where = ctx.source === 'own' ? '本房间' : `协助房间 ${ctx.code}`;
    rl.busy = true; rlRender(); rlProgress(0); rlStatus(`正在接收 ${who} 的 ${file.name}…`);
    try {
        const bytes = await rlRequestDownload(ctx, uid, file.name, value => { if (rlCurrent(ctx)) rlProgress(value); });
        if (!rlCurrent(ctx)) return;
        if (save) dodocoSave(bytes, file.name, 'text/plain');
        rlStatus(`${save ? '已发起下载' : '已读取'} ${file.name}（${who}），已在日志浏览中打开。`);
        rlShowInViewer(file.name, bytes, `${where} · ${who}`);
    } catch (e) { if (rlCurrent(ctx)) rlStatus(`${save ? '下载' : '读取'}未完成：` + e.message); }
    finally { if (ctx.version === rl.version) { rl.busy = false; rlProgress(undefined); rlRender(); } }
}
function rlShowInViewer(name, bytes, from) {
    d('rlDialog')?.close();
    if (!dodoco.active) showProduct('dodoco');
    if (dodoco.tab !== 'files') { dodocoStopAuto(); dodoco.tab = 'files'; if (dodoco.target === '*') dodoco.target = ''; dodocoRender(); dodocoSyncSubscription(); }
    dodocoLoadBlob(name, { file: new Blob([bytes]) }, '远程日志：' + from);
}

// ---------- 批量日志（所选成员整日、当天房间分段或单个离线备份） ----------
function roomLogSetStatus(text, progress) {
    roomLogs.lastStatus = text; if (progress !== undefined) roomLogs.lastProgress = progress;
    const box = d('roomLogStatus'); if (box) { box.hidden = false; box.textContent = text; }
    const bar = d('roomLogProgress'); if (bar && roomLogs.lastProgress !== undefined) { bar.hidden = !roomLogs.running; bar.value = roomLogs.lastProgress; }
}
function roomLogSyncButtons() {
    const start = d('roomLogStart'), stop = d('roomLogCancel');
    if (start) start.disabled = !rlCanSingle();
    if (stop) stop.hidden = !roomLogs.running;
    const bar = d('roomLogProgress'); if (bar && !roomLogs.running) bar.hidden = true;
}
function roomLogComplete(r) { return !!(r.bgi && r.assistant && !r.failed && !r.partial && !r.truncated && !r.stopped); }
function roomLogResultText(text) { return String(text).replace(/[\u0000-\u001f\u007f]+/g, ' '); }
async function roomLogCollectMember(job, member, state, update, folder) {
    const {mode, date, ctx, backups, running, remaining, add} = job;
    if (!member.online || mode === 'backup') {
        if (!member.backup || backups?.day !== date) {
            state.messages.push(mode === 'backup' ? `服务器未确认 ${date} 有可用的本房间备份。`
                : backups ? `未取得所选日期原始日志；离线且无 ${date} 可用的本房间备份，不完整。`
                    : '未取得所选日期原始日志；成员离线，房间备份无法确认，不完整。');
            return;
        }
        update(`正在读取 ${state.name} 的当天分房备份…`);
        const files = await rlReadBackup(ctx, date, member.backup, running, Math.min(roomLogFileLimit, remaining()));
        if (!running()) return;
        for (const f of files) {
            add(`${folder}分房备份（不完整）/${f.name}`, f.data);
            state[roomLogBgi.test(f.name) ? 'bgi' : 'assistant']++;
        }
        state.partial = true;
        state.messages.push('仅取得备份时已有的本房间分段，不含入房前、离房后、其他房间和未连接期间，不完整。');
        return;
    }
    const fullDay = mode === 'full' ? date : undefined;
    update(`正在获取 ${state.name} 的${fullDay ? ` ${date} 完整` : '当天房间'}日志列表…`);
    const files = await rlRequestFiles(ctx, member.uid, fullDay);
    if (!running()) return;
    if (fullDay && !files.some(f => f?.name === RL_FULL_DAY_MARKER)) {
        state.messages.push('未确认完整日志范围：对方未开启日志共享或助手版本不支持；未使用本房间分段代替。');
        return;
    }
    if (!files.length) { state.messages.push('收到空列表：对方可能未开启共享或没有可分享日志，无法区分。'); return; }
    if (files.length >= 200) { state.truncated = true; state.messages.push('已达到协议列表上限（200 项），可能还有未上报文件，不能确认完整。'); }
    const picked = [...new Map(files.filter(f => roomLogAllowed(f?.name) && (fullDay || roomLogLocalDate(f.lastWrite) === date))
        .map(f => [f.name.toLowerCase(), f])).values()].sort((a, b) => a.name.localeCompare(b.name));
    if (!picked.length) { state.messages.push(`未找到 ${date} 可下载的 BGI 或助手日志。`); return; }
    for (let i = 0; i < picked.length && running(); i++) {
        const file = picked[i];
        update(`正在下载 ${state.name}：${file.name}（${i + 1}/${picked.length}）`, i / picked.length);
        try {
            const limit = Math.min(roomLogFileLimit, remaining());
            if (!Number.isSafeInteger(file.size) || file.size < 0 || file.size > limit) throw new Error('文件大小无效或超过网页打包上限。');
            const data = await rlRequestDownload(ctx, member.uid, file.name, undefined, fullDay, limit);
            if (!running()) break;
            add(folder + file.name, data);
            state[roomLogBgi.test(file.name) ? 'bgi' : 'assistant']++;
        } catch (e) {
            if (!running()) break;
            state.failed++; state.messages.push(`${file.name}：下载失败，${e.message}`);
        }
        // 对端在最后一块上传 ACK 后才释放忙标记；与 PC 下载间隔一致。
        if (running() && i < picked.length - 1) await new Promise(resolve => setTimeout(resolve, 200));
    }
    if (running()) {
        const missing = [state.bgi ? '' : 'BGI', state.assistant ? '' : '助手'].filter(Boolean);
        if (missing.length) state.messages.push(`未取得 ${missing.join(' 和 ')}日志。`);
        if (roomLogComplete(state)) state.messages.push(fullDay ? '已取得所选日期完整 BGI 和助手日志。' : '已取得当天本房间 BGI 和助手日志。');
    } else { state.stopped = true; state.messages.push('本成员收集未完成。'); }
}
async function roomLogRun({mode = 'room', date = RL_TODAY(), ctx = rlCapture(), selected = []} = {}) {
    if (roomLogs.running) return;
    if (!rlCurrent(ctx)) { roomLogSetStatus('日志房间未连接，无法收集日志。'); return; }
    if (rl.busy || rl.connecting) { roomLogSetStatus('请等待当前日志请求结束再试。'); return; }
    if (!rlValidDay(date) || mode !== 'backup' && date > RL_TODAY() || mode !== 'room' && !selected.length) return;
    const initial = rlPackMembers(ctx.source, rl.backups), results = [], entries = [], hostResults = [];
    const generation = ++roomLogs.generation, room = ctx.code || '本房间';
    const current = () => generation === roomLogs.generation && rlCurrent(ctx);
    const running = () => current() && !roomLogs.cancel;
    const label = mode === 'full' ? '成员完整日志' : mode === 'backup' ? '当天分房备份' : '全房间当天日志';
    let size = 0;
    const remaining = () => RL_ARCHIVE_LIMIT - size;
    const add = (name, data) => {
        if (data.length > remaining()) throw new Error('所选日志超过网页单包 400 MiB 上限。');
        size += data.length; entries.push({ name, data });
    };
    roomLogs.running = true; roomLogs.cancel = false; rlRender();
    roomLogSetStatus(`正在核对 ${date} 的${label}来源…`, 0);
    try {
        let backups = null, backupError = '';
        try { backups = await rlListBackups(ctx); } catch (e) { backupError = e.message; }
        if (!current()) return;
        const byUid = new Map(rlPackMembers(ctx.source, backups).map(m => [m.uid, m]));
        for (const m of initial) if (!byUid.has(m.uid)) byUid.set(m.uid, { ...m, online:false, backup:null });
        const members = mode === 'room' ? [...byUid.values()] : selected.map(uid => byUid.get(uid) || { uid, name:uid, online:false });
        for (const [i, m] of members.entries()) {
            const r = { uid:m.uid, name:m.name, bgi:0, assistant:0, failed:0, partial:false, truncated:false, messages:[] };
            results.push(r);
            if (!running()) { r.messages.push('已取消，尚未开始该成员。'); continue; }
            const folder = `成员-${String(i + 1).padStart(2, '0')}-${roomLogSafe(m.name, 40)}-${roomLogSafe(m.uid, 48)}/`;
            try {
                await roomLogCollectMember({mode, date, ctx, backups, running, remaining, add}, m, r,
                    (text, step = 0) => roomLogSetStatus(text, (i + step) / members.length), folder);
            } catch (e) { r.failed++; r.messages.push((m.online && mode !== 'backup' ? '收集失败：' : '分房备份未取得：') + e.message); }
        }
        if (mode === 'room' && running()) {
            try {
                for (const host of await rlListHosts(ctx)) {
                    if (!running()) break;
                    try {
                        roomLogSetStatus(`正在收集 ${host.playerName}`);
                        if (!host.files.some(f => f?.day === host.day)) throw new Error('无当天可下载日志');
                        const received = await rlHostDownload(ctx, host.playerUid, host.day, () => !running());
                        if (!running()) break;
                        add(`小号启动器/${roomLogSafe(host.name,32)}-${host.id}/host_launcher.${host.day}.log`, received.bytes);
                        hostResults.push(`${host.playerName}：${received.backup ? '已下载离线备份' : '已下载当天日志'}`);
                    } catch (e) { hostResults.push(`${host.playerName}：${e.message}`); }
                }
            } catch (e) { hostResults.push('启动器列表不可用，' + e.message); }
        }
        // A disconnected original room may export bytes already requested by the user. Never
        // publish them on a different room/connection or issue new requests after that disconnect.
        const interrupted = !current();
        const sameRoom = generation === roomLogs.generation && ctx.source === rlSource()
            && ctx.code === rlRoomCode(ctx.source) && ctx.conn === rlCapture(ctx.source).conn;
        if (interrupted && (!sameRoom || !entries.length)) return;
        const cancelled = roomLogs.cancel || interrupted, total = entries.length;
        const complete = results.filter(roomLogComplete).length, partial = results.filter(r => r.partial).length;
        const reason = r => r.messages.length ? r.messages.map(roomLogResultText).join('；') : '未取得日志。';
        const details = results.map(r => `${roomLogResultText(r.name)}：${reason(r)}`).concat(hostResults, backupError ? ['备份列表不可用：' + backupError] : []);
        const scope = mode === 'full' ? '在线成员：所选日期的本机 BGI 和助手原始日志，含其他房间和未连接期间；离线时仅使用同日分房备份，明确为不完整。'
            : mode === 'backup' ? '仅含房间备份时已有的分段，不是全天原始日志。' : '当天分房日志按修改日期收集，启动器按北京时间；离线成员仅有同日分房备份。';
        const completion = interrupted ? '原房间连接中断，仅导出已取得的文件' : cancelled ? '已取消批量下载' : `${label}收集结束`;
        let download = '';
        if (mode === 'room' || total > 0 && (!cancelled || interrupted)) {
            const lines = [`房间：${roomLogResultText(room)}${ctx.source === 'own' ? '' : '（协助房间）'}`, `日志日期：${date}`, `范围：${scope}`,
                `状态：${completion}`, `取得 ${total} 个文件；两类日志均收齐 ${complete}/${members.length} 人，仅有不完整分房备份 ${partial} 人。`, ''];
            for (const r of results) lines.push(`${roomLogResultText(r.name)}（UID：${roomLogResultText(r.uid)}）`,
                `  BGI：${r.bgi} 个；助手：${r.assistant} 个；失败：${r.failed} 项；${roomLogComplete(r) ? '两类已取得' : '不完整'}`, '  ' + reason(r), '');
            lines.push(...hostResults.map(roomLogResultText));
            if (backupError) lines.push('备份列表不可用：' + roomLogResultText(backupError));
            entries.push({ name:'下载结果.txt', data:new TextEncoder().encode('\ufeff' + lines.join('\r\n')) });
            const zipName = `房间-${roomLogSafe(room, 40)}-${date}-${label}${interrupted ? '（中断，仅已取得）' : mode === 'full' && complete < members.length ? '（含未完整项）' : ''}.zip`;
            dodocoSave(roomLogZip(entries), zipName, 'application/zip');
            download = `浏览器已发起 ZIP 下载（内含“下载结果.txt”）。`;
        }
        roomLogSetStatus(`${completion}：取得 ${total} 个日志文件。${mode === 'full' ? '完整' : ''}取得两类日志 ${complete}/${members.length} 人。${partial ? `${partial} 人仅有不完整分房备份。` : ''}${download || '未生成 ZIP。'}\n` + details.join('\n'), cancelled ? undefined : 1);
    } catch (e) { if (current()) roomLogSetStatus(`${label}未完成：${e.message}`); }
    finally { if (generation === roomLogs.generation) { roomLogs.running = false; rlRender(); } }
}
