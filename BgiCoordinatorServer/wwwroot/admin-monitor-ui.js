'use strict';
const $ = id => document.getElementById(id);
const labels = { started: '已开锄', waiting: '等待开锄', disconnected: '无人在线', finished: '本轮结束' };
const memberStates = { Waiting: '等待', Ready: '就绪', Pathing: '路径中', WaitingAtSync: '同步等待', Fighting: '战斗中' };
let snapshot = null, dailySnapshot = null, view = 'live';
const selected = { live: null, history: null }, queries = { live: '', history: '' }, openBatches = new Map();
let historyRequest = 0, liveRequest = 0, historyLoading = false, archiveLoaded = false, archiveRooms = [], unlinkedPage = 0;
let liveDetailOpen = false, noteRevision = 0, activeNoteCode = null, savingNote = false;
let roomFeedbackTimer;
let liveLoading = false, historyDateLoading = null, historyController = null;
function node(tag, className, value) {
  const item = document.createElement(tag);
  if (className) item.className = className;
  if (value !== undefined) item.textContent = String(value);
  return item;
}
function action(text, handler, className = 'button') {
  const button = node('button', className, text); button.type = 'button';
  button.addEventListener('click', handler); return button;
}
function roomCodeTitle(tag, room, isAssistant) {
  const title = node(tag, 'mono', room.code);
  if (!isAssistant) return title;

  const row = node('div', 'room-code-title');
  const copy = action('', () => copyRoomCode(room.code), 'room-code-copy');
  copy.dataset.roomAction = 'copy';
  copy.title = `复制房间号 ${room.code}`;
  copy.setAttribute('aria-label', copy.title);
  row.append(title, copy);
  return row;
}

async function copyRoomCode(code) {
  let copied = false;
  try {
    await navigator.clipboard.writeText(code);
    copied = true;
  } catch {
    // 兼容仍通过 HTTP 访问监控的浏览器。
    const focus = document.activeElement;
    const input = node('textarea', 'clipboard-buffer');
    input.value = code;
    input.readOnly = true;
    document.body.append(input);
    try {
      input.select();
      copied = document.execCommand('copy');
    } catch { /* 在下方提供手动复制提示。 */ }
    finally {
      input.remove();
      focus?.focus({ preventScroll: true });
    }
  }
  showRoomFeedback(copied ? `已复制房间号 ${code}` : `复制失败，请手动复制 ${code}`);
}

function showRoomFeedback(message) {
  const status = $('roomFeedback');
  status.textContent = message;
  clearTimeout(roomFeedbackTimer);
  roomFeedbackTimer = setTimeout(() => { status.textContent = ''; }, 3500);
}

function roomNoteButton(room, showNote = false) {
  const label = room.note ? '编辑备注' : '添加备注';
  const note = showNote ? room.note : null;
  const button = action(note || label, () => {
    activeNoteCode = room.code;
    $('roomNoteCode').textContent = room.code;
    $('roomNoteInput').value = room.note || '';
    $('roomNoteError').textContent = '';
    $('roomNoteDialog').showModal();
  }, 'text-button room-note-button');
  button.dataset.roomAction = 'note';
  button.disabled = snapshot?.controlRoomNotesUnavailable === true;
  button.setAttribute('aria-label', note ? `${note} · ${label} · ${room.code}` : `${label} · ${room.code}`);
  if (note) button.title = `${note} · ${label}`;
  return button;
}

function roomNoteText(note) {
  const line = node('span', 'room-note');
  line.append(node('span', 'room-note-label', '备注'), node('span', '', note));
  return line;
}

async function saveRoomNote(event) {
  event.preventDefault();
  if (savingNote) return;
  const code = activeNoteCode, input = $('roomNoteInput'), save = $('roomNoteSave');
  const error = $('roomNoteError'), note = input.value.trim();
  savingNote = true;
  input.readOnly = $('roomNoteCancel').disabled = save.disabled = true;
  save.textContent = '正在保存…';
  error.textContent = '';
  try {
    const response = await fetch(`/api/admin/control-rooms/${encodeURIComponent(code)}/note`, {
      method: 'PUT', credentials: 'same-origin', headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ note }), signal: AbortSignal.timeout(15000)
    });
    if (response.status === 401) { location.replace('/admin/login'); return; }
    if (!response.ok) {
      const problem = await response.json().catch(() => null);
      throw new Error(problem?.detail || '保存备注失败，请重试。');
    }
    const saved = await response.json();
    const room = snapshot?.controlRooms.find(room => room.code === code);
    if (room) room.note = saved.note;
    noteRevision++;
    $('roomNoteDialog').close();
    if (view === 'live') render();
    showRoomFeedback(saved.note ? '已保存房间备注' : '已清除房间备注');
    load();
  } catch (failure) {
    error.textContent = failure.name === 'TimeoutError' ? '保存请求超时，请重试。' :
      failure instanceof TypeError ? '无法连接服务器，请重试。' : failure.message;
    input.focus({ preventScroll: true });
  } finally {
    savingNote = false;
    input.readOnly = $('roomNoteCancel').disabled = save.disabled = false;
    save.textContent = '保存备注';
  }
}

function cell(value, sub) {
  const box = node('div', 'value', value);
  if (sub !== undefined) box.append(node('span', 'sub', sub)); return box;
}
function pill(text, state = '') { return node('span', 'pill ' + state, text); }
function matches(value, query) { return String(value || '').toLowerCase().includes(query); }
function heartbeat(time) {
  if (!time) return '未上报';
  const age = Math.max(0, Math.floor((Date.now() - Date.parse(time)) / 1000));
  return age < 60 ? `${age}秒前` : `${Math.floor(age / 60)}分钟前`;
}
function duration(start) {
  if (!start) return '未记录';
  const seconds = Math.max(0, Math.floor((Date.now() - Date.parse(start)) / 1000));
  const hours = Math.floor(seconds / 3600), minutes = Math.floor(seconds % 3600 / 60);
  return hours ? `${hours}小时${minutes}分` : `${minutes}分`;
}
function route(room) {
  const numbers = room.members.filter(m => m.online && m.routeNumber !== null).map(m => m.routeNumber);
  if (!numbers.length || room.totalRoutes === null) return '未上报';
  const min = Math.min(...numbers), max = Math.max(...numbers);
  return `第 ${min}${min === max ? '' : '–' + max} / ${room.totalRoutes} 条`;
}
function isPurchaseRoom(room) { return room.purpose === 'purchase'; }
function potState(room) {
  return room.pot?.active ? pill('罐子执行中', 'running') : pill(room.pot ? '罐子 · 空闲' : '罐子 · 状态待确认');
}
function purposeLabel(room) {
  if (room.purpose === 'pot') return '罐子';
  if (room.purpose === 'chuansan') return '传三';
  if (isPurchaseRoom(room)) return '狗粮团购';
  return room.purpose === 'unknown' ? '用途未确认' : '联机锄地';
}
function hasPurchaseBatch(room) { return Boolean(room.purchase?.batchId); }
function purchaseActive(room) { return hasPurchaseBatch(room) && !room.purchase.ended; }
function liveRoomActive(entry) {
  return entry.type === 'game' ? entry.room.status === 'started' :
    entry.room.purpose === 'pot' ? Boolean(entry.room.pot?.active) :
    entry.room.purpose === 'chuansan' ? false :
    isPurchaseRoom(entry.room) ? purchaseActive(entry.room) : entry.room.autoHoeingRunning;
}
const purchaseStateLabels = {
  Waiting: '轮候/待上线', Preparing: '准备团购', Gathering: '集合', Collecting: '团购采集中',
  Finishing: '独立收尾', Ending: '结清处理中', Succeeded: '已完成', Partial: '部分完成', Failed: '异常失败',
  SkippedWholesaleB: '无需团购（批发B）', NotExecuted: '未执行', Cancelled: '已取消',
  Reserved: '本轮预留', Positioning: '正在站位', Positioned: '实际到位', Recovering: '恢复占位', Releasing: '退队/释放中', Released: '本轮已释放',
  Deferred: '顺延待补轮', waiting: '等待服务', offline: '未报名/已撤回', idle: '待命'
};
function purchaseRoleText(member) { return member?.role === 'main' ? '主号' : member?.role === 'holder' ? '占位小号' : '角色待确认'; }
function purchaseStateText(member) {
  if (member?.role === 'main') {
    if (member.participating === false && member.state !== 'idle') return '本次未参与';
    if (member.state === 'Waiting' && member.registered != null) return member.registered ? '已登记排队' : '等待登记';
  }
  return purchaseStateLabels[member?.state] || '状态待确认';
}
function purchaseLiveState(member) {
  const current = member.purchaseReadiness;
  if (!current) return purchaseStateText(member.purchase);
  if (current === 'ready') return member.online ? '已报名待命' : '等待重连';
  return ({ resetPending: '等待执行重置', releasePending: '等待原轮释放', awaitingOnline: '等待上线确认',
    withdrawn: '未报名/已撤回', disconnected: '等待重连', idle: '待报名', completionPending: '等待执行收尾' })[current] || '状态待确认';
}
function purchaseReasonText(reason) {
  return ({ wholesale_extra_b: '当天批发采用收尾额外B', manual_stop: '人工停止', manual_reset: '人工重置',
    manual_work_priority: '已让位给新的人工任务', host_preparation_timeout: '主号准备超时',
    holder_left_before_main_arrived: '主号到达前占位小号已离队',
    holders_preparation_timeout: '等待小号准备超时', gathering_recovery_timeout: '集合恢复超时',
    final_online_wait_timeout: '最后等待主号上线超时', region_invalid: '部分占位区域不可用' })[reason] || reason || '';
}
function purchaseMemberNotes(member) {
  const notes = [];
  if (member?.role === 'main' && member.wholesale) notes.push(({ A: '批发收尾：额外A', B: '批发收尾：额外B', Unknown: '批发收尾未确认' })[member.wholesale] || member.wholesale);
  if (member?.completionActionRequested) notes.push('后动作已请求');
  const reason = purchaseReasonText(member?.reason);
  if (reason) notes.push(reason);
  return notes;
}
function purchaseRoomState(room) {
  if (!hasPurchaseBatch(room)) return ['团购批次待上报', 'waiting'];
  if (room.purchase.ended) return [isPurchaseRoom(room) ? '上一批已结清' : '批次已结清', 'finished'];
  if (room.purchase.activeRounds?.length > 1) return [`${room.purchase.activeRounds.length} 组服务中`, 'running'];
  if (room.purchase.waitReason) return ['团购等待', 'waiting'];
  if (room.purchase.currentHostUid) return ['占位组服务中', 'running'];
  if (room.purchase.members.some(member => member.state === 'Finishing')) return ['独立收尾中', 'running'];
  return ['团购未结清', 'preparing'];
}
function purchaseSummaryText(room) {
  const s = room.purchaseSummary;
  if (!s) return '暂无团购批次';
  const scope = isPurchaseRoom(room) && room.purchase?.ended ? '上一批 · ' : '';
  // 旧协调服没有本批参与分母，不把全房人数标成本批已选人数。
  if (s.roomMainCount == null) return `${scope}主号结清 ${s.settledCount} / ${s.mainCount} · 实际完成 ${s.completedCount} · 批发B跳过 ${s.skippedCount} · 异常/未执行 ${s.abnormalCount} · 取消 ${s.cancelledCount} · 未结清 ${s.pendingCount}`;
  const abnormal = s.notExecutedCount == null ? `异常/未执行 ${s.abnormalCount}` :
    `部分完成 ${s.partialCount} · 失败 ${s.failedCount} · 未执行 ${s.notExecutedCount}`;
  const requested = room.purchase?.members?.filter(m => m.completionActionRequested).length || 0;
  const followup = requested ? ` · 后动作已请求 ${requested} 人，实际完成待确认` : '';
  return `${scope}房间主号 ${s.roomMainCount ?? s.mainCount} · 本批参与 ${s.mainCount} · 已结清 ${s.settledCount} · 未结清 ${s.pendingCount} · 采集成功 ${s.completedCount} · 批发B跳过 ${s.skippedCount} · ${abnormal} · 取消 ${s.cancelledCount}${followup}`;
}
function purchaseHostText(room) {
  if (!hasPurchaseBatch(room)) return '';
  const rounds = room.purchase.activeRounds;
  if (rounds?.length && (rounds.length > 1 || room.purchase.members.filter(m => m.role === 'holder').length > 3))
    return rounds.map(r => `主号 ${r.mainUid} · 占位 ${r.holderUids.join('、')}`).join('；');
  const uid = room.purchase.currentHostUid;
  if (!uid) return '占位组：当前无当班主号';
  const name = room.members.find(member => member.uid === uid)?.name;
  const roundId = room.purchase.currentRoundId || '';
  const roundNumber = roundId.startsWith(room.purchase.batchId + ':') ? roundId.slice(room.purchase.batchId.length + 1) : '';
  return `占位组服务主号：${name && name !== uid ? `${name}（${uid}）` : uid}` + (/^\d+$/.test(roundNumber) ? ` · 第 ${roundNumber} 轮` : '');
}
function purchaseWaitText(room) {
  const p = room.purchase;
  if (!p?.waitReason) return '';
  return p.waitReason + (p.waitUntilUtc ? ' · 等待截止 ' + new Date(p.waitUntilUtc).toLocaleString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false }) : '');
}
function currentTaskText(member) {
  if (!member.online) return '—';
  if (member.taskRunning == null) return '任务状态待确认';
  if (!member.taskRunning) return '未运行任务';
  const task = [...new Set([member.currentTaskGroupName, member.currentTaskName].filter(Boolean))].join(' / ') || '执行中（名称未上报）';
  return task + (member.taskPaused ? '（暂停）' : '');
}
function memberSummary(members, purchase = false) {
  const list = node('div', 'member-summary');
  for (const m of members || []) {
    const state = m.reconnecting ? 'reconnecting' : m.online ? '' : 'offline';
    const role = purchase ? ` · ${purchaseRoleText(m.purchase)} · ${purchaseLiveState(m)}` : '';
    list.append(node('span', 'member-chip ' + state, (m.name || m.uid || '未命名') + role +
      (m.reconnecting ? '（重连中）' : m.online ? '' : '（离线）')));
  }
  return list;
}
function logButton(text, code, date, selection = { direct: true }, label = '仅此房间号自身保存的日志') {
  return action(text, () => openLogs(code, date, selection, label), 'button compact');
}
function worldRow(world, date) {
  const row = node('div', 'world-row'), info = node('div', 'world-info');
  info.append(node('strong', 'mono', `世界房间 ${world.code}`),
    node('div', 'history-note', `房主：${world.hostName || world.hostUid || '旧记录未保存'}${world.hostName && world.hostUid ? ' · UID ' + world.hostUid : ''}`),
    node('div', 'history-note', `建房 ${AdminHoeingHistory.time(world.createdAtUtc, date)} · ${world.endedAtUtc ? '结束 ' + AdminHoeingHistory.time(world.endedAtUtc, date) : '结束时间未记录'}`));
  if (!world.hasSavedLogs) info.append(node('div', 'history-warning', '当天未发现此房间日志文件'));
  row.append(info, logButton('下载日志', world.code, date, { session: world.sessionId }, '仅此世界房间会话'));
  return row;
}
function summaryLine(items) {
  const line = node('div', 'summary-line'); for (const text of items) line.append(node('span', '', text)); return line;
}
function heading(text, button) {
  const line = node('div', 'section-head'); line.append(node('h3', '', text)); if (button) line.append(button); return line;
}
function memberTable(members, game, totalRoutes) {
  const wrap = node('div', 'table-wrap'), table = node('table', 'member-table'), head = node('tr'), thead = node('thead'), body = node('tbody');
  for (const text of ['成员', '连接', game ? '游戏状态' : '助手状态', '当前线路', '最近心跳']) head.append(node('th', '', text));
  thead.append(head);
  for (const m of members) {
    const row = node('tr'), name = node('td'); name.append(cell(m.name || '未命名', 'UID ' + (m.uid || '未上报'))); row.append(name);
    for (const text of [m.reconnecting ? '重连中' : m.online ? '在线' : '离线',
      m.online ? (game ? (memberStates[m.status] || m.status) : (m.autoHoeingRunning ? '锄地中' : '已连接')) : '—',
      m.online ? (game ? (m.routeNumber !== null && totalRoutes !== null ? `第 ${m.routeNumber} / ${totalRoutes} 条` : '未上报') :
        (m.autoHoeingRunning ? (m.routeDisplay || m.progress || '未上报') : '—')) : '—', heartbeat(m.lastHeartbeatUtc)]) row.append(node('td', '', text));
    body.append(row);
  }
  table.append(thead, body); wrap.append(table); return wrap;
}
function purchaseMemberTable(members, ended) {
  const wrap = node('div', 'table-wrap'), table = node('table', 'member-table'), head = node('tr'), thead = node('thead'), body = node('tbody');
  for (const text of ['成员', '连接', '团购角色', '团购状态', '当前本机任务', '最近心跳']) {
    const th = node('th', '', text); th.scope = 'col'; head.append(th);
  }
  thead.append(head);
  for (const m of members) {
    const row = node('tr'), name = node('td'), state = node('td');
    name.append(cell(m.name || m.uid || '未命名', 'UID ' + (m.uid || '未上报')));
    state.append(node('div', 'value', purchaseLiveState(m)));
    if (ended && m.purchaseReadiness) {
      if (m.purchase?.role === 'main' && m.purchase.state !== 'idle')
        state.append(node('span', 'sub', '上一批：' + [purchaseStateText(m.purchase), ...purchaseMemberNotes(m.purchase)].join(' · ')));
    } else {
      for (const note of purchaseMemberNotes(m.purchase)) state.append(node('span', 'sub', note));
    }
    row.append(name, node('td', '', m.online ? '在线' : '离线'), node('td', '', purchaseRoleText(m.purchase)), state,
      node('td', '', currentTaskText(m)), node('td', '', heartbeat(m.lastHeartbeatUtc)));
    body.append(row);
  }
  table.append(thead, body); wrap.append(table); return wrap;
}
function purchaseBatchDetails(room, historical = false) {
  const section = node('div');
  if (!hasPurchaseBatch(room)) {
    section.append(node('p', 'history-note', '暂无已上报的团购批次。'));
    return section;
  }
  const p = room.purchase;
  section.append(node('div', 'batch-code', '批次 ID：' + p.batchId));
  if (p.batchStartedAtUtc) section.append(node('p', 'history-note', '批次开始：' + new Date(p.batchStartedAtUtc).toLocaleString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false })));
  if (p.batchEndedAtUtc) section.append(node('p', 'history-note', '批次结清：' + new Date(p.batchEndedAtUtc).toLocaleString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false })));
  if (p.currentRoundId) section.append(node('div', 'batch-code', '当前轮次 ID：' + (p.activeRounds?.map(r => r.roundId).join('、') || p.currentRoundId)));
  if (historical) {
    section.append(node('p', 'history-note', purchaseSummaryText(room)));
    for (const state of p.members) {
      const name = room.members.find(m => m.uid === state.uid)?.name || state.uid;
      section.append(node('p', 'history-note', [name, purchaseRoleText(state), purchaseStateText(state), ...purchaseMemberNotes(state)].join(' · ')));
    }
  }
  section.append(node('p', 'history-note', '按助手房间号查看、下载已记录的团购日志，可在下载窗口选择时段。日志范围为房间自身日志，不表示已筛选单一批次。'));
  return section;
}
function batchDetails(code, day, worlds = [], scope = 'history') {
  const section = node('div');
  for (const warning of day?.warnings || []) section.append(node('div', 'history-warning', warning));
  const query = scope === 'history' ? $('search').value.trim().toLowerCase() : '';
  const fullMatch = !query || matches(code, query) || (day?.runs || []).some(r => r.members.some(m => matches(m.name, query) || matches(m.uid, query)));
  const batches = new Map((day?.runs || []).filter(r => fullMatch || matches(r.id, query)).map(run => [run.id, { run, worlds: [] }]));
  for (const world of worlds) {
    if (!fullMatch && ![world.code, world.batchId, world.hostUid, world.hostName].some(value => matches(value, query))) continue;
    const id = world.batchId || '';
    if (!batches.has(id)) batches.set(id, { run: (day?.runs || []).find(r => r.id === id) || null, worlds: [] });
    batches.get(id).worlds.push(world);
  }
  if (!batches.size) {
    section.append(node('p', 'history-note', day ? '此日期暂无已保存的锄地批次；启用记录前的行为无法补回。' : '锄地记录暂不可用。'));
    return section;
  }
  let ordinal = 0;
  for (const [id, batch] of [...batches].reverse()) {
    const key = scope + ':' + code + ':' + (day?.date || '') + ':' + id;
    const details = node('details', 'batch'), summary = node('summary'), title = node('div'), first = node('div', 'batch-title');
    details.dataset.key = key;
    details.open = openBatches.get(key) ?? (!fullMatch && !!query);
    first.append(node('strong', '', id ? `锄地批次 ${++ordinal}` : '批次归属未记录'));
    if (batch.run) first.append(pill(AdminHoeingHistory.runLabel(batch.run), batch.run.status)); title.append(first);
    title.append(node('div', 'history-note', batch.run ?
      `${batch.run.startedAtUtc ? '开锄' : '受理'} ${AdminHoeingHistory.time(batch.run.startedAtUtc || batch.run.requestedAtUtc, day.date)}${batch.run.endedAtUtc ? ' · 结束 ' + AdminHoeingHistory.time(batch.run.endedAtUtc, day.date) : ''}` :
      `${batch.worlds.length} 个世界房间`));
    if (id && scope === 'history') title.append(node('div', 'history-note', `${batch.worlds.length} 个已关联世界房间`)); summary.append(title);
    const body = node('div', 'batch-body');
    if (id) body.append(node('div', 'batch-code', '批次 ID：' + id));
    if (batch.run) {
      body.append(node('div', 'history-members', '参与成员：' + (batch.run.members.map(m => m.name || m.uid).join('、') || '未记录')));
      const reason = AdminHoeingHistory.reasonText(batch.run.reason); if (reason) body.append(node('div', 'history-note', reason));
    }
    if (id && batch.worlds.length) body.append(logButton('下载本批次世界日志', code, day.date, { batch: id }, '仅此完整批次的世界日志（所选日期范围）'));
    if (scope === 'live') body.append(action('查看关联世界与历史日志', () => showHistoryFor(code), 'text-button'));
    else if (!batch.worlds.length) body.append(node('div', 'history-warning', '未保存可确认属于此批次的世界房间关联；可在其他世界记录中按房间号下载。'));
    const list = node('div', 'world-list'); for (const world of batch.worlds) list.append(worldRow(world, day.date));
    if (list.childElementCount) body.append(list);
    details.append(summary, body); details.addEventListener('toggle', () => { if (details.isConnected) openBatches.set(key, details.open); }); section.append(details);
  }
  return section;
}
function liveEntries() {
  return [...(snapshot?.controlRooms || []).map(room => ({ key: 'control:' + room.code, type: 'control', code: room.code, room })),
    ...(snapshot?.rooms || []).map(room => ({ key: 'game:' + room.code, type: 'game', code: room.code, room }))];
}
function entryMatches(entry, query) {
  const r = entry.room;
  if (entry.type === 'unlinked') return !query || dailySnapshot.unlinkedRooms.some(code => matches(code, query));
  if (entry.type === 'history') return !query || matches(r.code, query) || r.worlds.some(w => [w.code, w.batchId, w.hostName, w.hostUid].some(v => matches(v, query))) ||
    r.hoeing.runs.some(run => matches(run.id, query) || run.members.some(m => matches(m.name, query) || matches(m.uid, query)));
  if (entry.type === 'purchase-history') return !query || matches(r.code, query) || r.batches.some(batch =>
    matches(batch.view.batchId, query) || matches(batch.view.currentRoundId, query) || batch.view.members.some(m => matches(m.uid, query)) ||
    batch.previousMains?.some(m => matches(m.uid, query)));
  return !query || matches(r.code, query) || matches(r.note, query) || matches(r.hostName, query) || matches(r.purchase?.batchId, query) ||
    r.members.some(m => matches(m.name, query) || matches(m.uid, query)) ||
    !!r.purchase?.members?.some(m => matches(m.uid, query));
}
function happenedToday(time) { return !!time && beijingMinute(Date.parse(time)).slice(0, 10) === beijingMinute().slice(0, 10); }
function liveFilter(entry) {
  const type = $('roomType').value, filter = $('filter').value, r = entry.room;
  const purchase = entry.type === 'control' && isPurchaseRoom(r);
  if (type === 'purchase') { if (!purchase) return false; }
  else if (type === 'pot') { if (r.purpose !== 'pot') return false; }
  else if (type === 'chuansan') { if (entry.type !== 'control' || r.purpose !== 'chuansan') return false; }
  else if (type === 'hoeing') { if (purchase || ['pot', 'chuansan', 'unknown'].includes(r.purpose)) return false; }
  else if (type !== 'all' && entry.type !== type) return false;
  return filter === 'all' || filter === 'connected' && r.onlineCount > 0 || filter === 'disconnected' && r.onlineCount === 0 ||
    filter === 'started' && !purchase && r.purpose !== 'chuansan' && (entry.type === 'control' ? r.autoHoeingRunning : r.status === 'started') ||
    filter === 'waiting' && entry.type === 'game' && r.status === 'waiting' || filter === 'finished' && entry.type === 'game' && r.status === 'finished' ||
    filter === 'purchaseActive' && purchase && purchaseActive(r) ||
    filter === 'purchaseEnded' && entry.type === 'control' && hasPurchaseBatch(r) && r.purchase.ended ||
    filter === 'today' && (entry.type === 'control' ? r.todayHoeing?.runs?.length > 0 || purchaseActive(r) ||
      happenedToday(r.purchase?.batchStartedAtUtc) || happenedToday(r.purchase?.batchEndedAtUtc) : happenedToday(r.startedAtUtc));
}
function entries() {
  const query = $('search').value.trim().toLowerCase();
  if (view === 'live') return liveEntries().filter(entry => liveFilter(entry) && entryMatches(entry, query));
  if (!dailySnapshot || dailySnapshot.date !== $('historyDate').value) return [];
  return [...dailySnapshot.rooms.map(room => ({ key: 'history:' + room.code, type: 'history', code: room.code, room })),
    ...(dailySnapshot.purchaseRooms || []).map(room => ({ key: 'purchase-history:' + room.code, type: 'purchase-history', code: room.code, room })),
    ...(dailySnapshot.unlinkedRooms.length ? [{ key: 'unlinked', type: 'unlinked', code: '其他已保存房间' }] : [])].filter(entry => entryMatches(entry, query));
}
function option(entry) {
  const button = node('button', 'room-option'); button.type = 'button'; button.dataset.key = entry.key;
  button.setAttribute('aria-pressed', String(selected[view] === entry.key));
  const top = node('div', 'room-option-top'); top.append(node('strong', entry.type === 'unlinked' ? '' : 'mono', entry.code)); const r = entry.room;
  if (entry.type === 'control') {
    if (r.purpose === 'pot') top.append(potState(r));
    else if (r.purpose === 'chuansan') top.append(pill(r.onlineCount ? '传三 · 状态待确认' : '无人在线'));
    else if (isPurchaseRoom(r)) top.append(pill(...purchaseRoomState(r)));
    else top.append(pill(r.autoHoeingRunning ? '锄地中' : r.onlineCount ? '已连接' : '无人在线', r.onlineCount ? 'connected' : 'disconnected'));
  }
  else if (entry.type === 'game') top.append(pill(labels[r.status] || '未知', r.status));
  else if (entry.type === 'purchase-history') top.append(pill('狗粮团购'));
  else top.append(pill(entry.type === 'unlinked' ? dailySnapshot.unlinkedRooms.length + ' 个' : r.worlds.length + ' 个世界'));
  button.append(top, node('span', 'sub', entry.type === 'unlinked' ? '归属未确认，按房间号查询' : entry.type === 'history' ?
    r.hoeing.runs.length + ' 次锄地批次记录' : entry.type === 'purchase-history' ? r.batches.length + ' 个团购批次' :
    `${entry.type === 'control' ? '助手房间 · ' + purposeLabel(r) : '世界房间'} · 在线 ${r.onlineCount} / ${r.memberCount}`));
  if (r) {
    if (entry.type === 'control' && r.note) button.append(roomNoteText(r.note));
    if (entry.type === 'control' && isPurchaseRoom(r) && hasPurchaseBatch(r))
      button.append(node('span', 'sub', purchaseSummaryText(r)), node('span', 'sub', purchaseHostText(r)));
    const names = entry.type === 'history' ? r.hoeing.runs.flatMap(run => run.members) :
      entry.type === 'purchase-history' ? r.batches.flatMap(batch => batch.view.members) : r.members;
    button.append(node('span', 'sub', [...new Set(names.map(m => m.name || m.uid))].join('、') || '未记录成员'));
  }
  button.addEventListener('click', () => { selected[view] = entry.key; unlinkedPage = 0; render(); if (matchMedia('(max-width:760px)').matches) $('detail').focus({ preventScroll: true }); });
  return button;
}
function directQuery() {
  const box = node('div', 'direct-query'); box.append(node('h3', '', '按房间号查日志'));
  const row = node('div', 'query-row'), input = node('input'), choose = node('select');
  input.id = 'archiveCode'; input.type = 'text'; input.maxLength = 6; input.placeholder = '输入六位房间号'; input.setAttribute('aria-label', '历史房间码');
  choose.id = 'archiveRoom'; choose.setAttribute('aria-label', '已保存日志的历史房间'); choose.add(new Option('选择已保存房间', ''));
  for (const room of archiveRooms) choose.add(new Option(room.code, room.code));
  const status = node('span', 'archive-note', '使用上方所选日期，下载窗口内可再调整时间。'); status.id = 'archiveStatus';
  row.append(input, choose, action('查询日志', () => {
    if (!$('historyDate').value) { status.textContent = '请先选择有效的历史日期。'; return; }
    const code = (input.value.trim() || choose.value).toUpperCase();
    if (!/^[A-Z0-9]{6}$/.test(code)) { status.textContent = '请输入或选择六位房间号。'; return; }
    openLogs(code, $('historyDate').value);
  }));
  choose.addEventListener('change', () => { input.value = ''; }); box.append(row, status); return box;
}
async function loadArchive() {
  try {
    const response = await fetch('/api/admin/logs/rooms', { credentials: 'same-origin', cache: 'no-store', signal: AbortSignal.timeout(15000) });
    if (response.status === 401) { location.replace('/admin/login'); return; }
    if (!response.ok) throw new Error(); const data = await response.json(); archiveRooms = data.rooms || []; archiveLoaded = true;
    const choose = $('archiveRoom');
    if (choose) {
      const current = choose.value; choose.replaceChildren(new Option('选择已保存房间', ''));
      for (const room of archiveRooms) choose.add(new Option(room.code, room.code)); choose.value = current;
    }
  } catch { const status = $('archiveStatus'); if (status) status.textContent = '历史目录读取失败，仍可输入房间号查询。'; }
}
// 卡片空间有限：只显示次数和最近一次时段，完整说明留在详情页。
function cardHoeing(day){
  const runs=day?.runs||[],started=runs.filter(run=>run.startedAtUtc);
  if(!day)return '今日记录不可用';if(!runs.length)return '今日暂无锄地记录';
  const done=started.filter(run=>run.status==='completed').length,last=runs.reduce((a,b)=>Date.parse(b.requestedAtUtc)>=Date.parse(a.requestedAtUtc)?b:a);
  const clock=value=>AdminHoeingHistory.time(value,day.date).replace(/:\d\d$/,'');
  const span=clock(last.startedAtUtc||last.requestedAtUtc)+(last.endedAtUtc?'–'+clock(last.endedAtUtc):' 起');
  return `今日 ${started.length} 次 · 完成 ${done} · 最近 ${span}`;
}
function renderOverview() {
  const box = $('overviewRooms'), items = entries();
  const active = document.activeElement;
  const focusKey = active?.closest('.overview-card')?.dataset.key;
  const focusAction = active?.dataset.roomAction;
  items.sort((a,b)=>Number(liveRoomActive(b))-Number(liveRoomActive(a)));
  box.replaceChildren(); $('overviewCount').textContent = `${items.length} 个`;
  if (!items.length) {
    box.append(node('div', 'empty', snapshot ? '没有符合条件的房间' : '正在读取房间…'));
    return;
  }
  for (const entry of items) {
    const r = entry.room, game = entry.type === 'game', purchase = !game && isPurchaseRoom(r), running = liveRoomActive(entry);
    const card = node('article', 'overview-card' + (running ? ' running' : ''));
    card.dataset.key = entry.key;
    const top = node('div', 'overview-card-top');
    top.append(roomCodeTitle('h3', r, !game), r.purpose === 'pot' ? potState(r) : r.purpose === 'chuansan' ? pill(r.onlineCount ? '传三 · 状态待确认' : '无人在线') : purchase ? pill(...purchaseRoomState(r)) : pill(game ? (labels[r.status] || '未知') : running ? '锄地中' :
      r.onlineCount ? (r.purpose === 'unknown' ? '在线 · 用途未确认' : '在线 · 未锄地') : '无人在线', game ? r.status : running ? 'running' : r.onlineCount ? '' : 'disconnected'));
    const meta = node('div', 'overview-card-meta');
    meta.append(node('span', 'history-note', `${game ? '世界房间' : '助手房间 · ' + purposeLabel(r)} · 在线 ${r.onlineCount} / ${r.memberCount}`));
    if (!game) meta.append(roomNoteButton(r, true));
    card.append(top, meta);
    card.append(memberSummary(r.members, purchase), node('div', 'history-note', game ?
      (r.worldRound ? `世界轮次 ${r.worldRound} · ` : '') + `线路 ${route(r)}` : r.purpose === 'pot' ? (r.pot?.summary || '等待罐子房间状态') : purchase ? purchaseSummaryText(r) : cardHoeing(r.todayHoeing)));
    if (purchase) {
      const host = purchaseHostText(r), wait = purchaseWaitText(r);
      if (host) card.append(node('div', 'history-note', host));
      if (wait) card.append(node('div', 'history-note', wait));
    } else if (!game && hasPurchaseBatch(r)) card.append(node('div', 'history-note', '最近团购批次（历史） · ' + purchaseSummaryText(r)));
    const open = action('查看详情', () => {
      selected.live = entry.key; liveDetailOpen = true; render();
      $('detail').focus({ preventScroll: true });
    }, 'overview-card-open');
    open.dataset.roomAction = 'open';
    open.setAttribute('aria-label', `查看${game ? '世界' : '助手'}房间 ${r.code} 的详情`);
    const foot = node('div', 'overview-card-foot');
    foot.append(node('span', '', `心跳 ${heartbeat(r.lastHeartbeatUtc)}`), open);
    card.append(foot); box.append(card);
  }
  if (focusKey && focusAction) {
    const button = box.querySelector(`[data-key="${CSS.escape(focusKey)}"] [data-room-action="${focusAction}"]`);
    (button || $('overviewSearch')).focus({ preventScroll: true });
  }
}
function render() {
  const summary = view === 'summary';
  $('hoeingSummary').hidden = !summary; $('liveMetrics').hidden = summary;
  if (summary) { $('workbench').hidden = true; $('liveOverview').hidden = true; $('viewHeading').hidden = true; return; }
  const overview=view==='live'&&!liveDetailOpen;$('liveOverview').hidden=!overview;$('workbench').hidden=overview;$('backToOverview').hidden=view!=='live'||overview;$('viewHeading').hidden=overview;
  if(view==='live'){$('viewTitle').textContent=overview?'实时房间':'房间详情';$('viewHint').textContent=overview?'查看全部房间及锄地/团购状态':'选择左侧房间，在右侧查看状态与成员';}
  if(overview){renderOverview();return;}
  const list = $('rooms'), detail = $('detail'), listScroll = list.scrollTop, detailScroll = detail.scrollTop, items = entries();
  // 刷新时房间消失不偷偷换成另一个房间；筛选或主动选择时才重置。
  if (selected[view] === null) selected[view] = items[0]?.key || null;
  const focusKey = document.activeElement?.closest('.room-option')?.dataset.key;
  list.replaceChildren(...items.map(option));
  if (!items.length) list.append(node('div', 'empty', view === 'history' && historyLoading ? '正在读取历史记录…' :
    $('search').value.trim() ? '没有匹配的房间' : '此范围暂无房间记录'));
  $('directoryCount').textContent = view === 'history' ? `${$('historyDate').value} · ${items.length} 个目录项` : `${items.length} 个匹配房间`;
  // 查询表单节点跨刷新保留，避免十秒更新打断正在输入的房间号。
  const queryBox = detail.querySelector('.direct-query'), focusedId = document.activeElement?.id;
  const focusedAction = detail.contains(document.activeElement) ? document.activeElement?.dataset.roomAction : null;
  detail.replaceChildren();
  if (view === 'history') {
    detail.append(queryBox || directQuery());
    for (const warning of dailySnapshot?.warnings || []) detail.append(node('div', 'history-warning', warning));
  }
  const entry = items.find(item => item.key === selected[view]);
  if (!entry) {
    const empty = node('div', 'empty');
    empty.append(node('strong', '', selected[view] ? '所选房间不在当前列表中' : view === 'history' ? '选择日期或输入房间号' : '选择一个房间'),
      node('p', '', selected[view] ? '房间可能已结束或不符合筛选条件，请从左侧重新选择；历史日志仍可查询。' :
        view === 'history' ? '历史批次和世界记录将在这里显示。' : '有连接或今日记录的房间会显示在左侧目录。'));
    detail.append(empty);
  } else if (entry.type === 'unlinked') renderUnlinked(detail);
  else if (entry.type === 'history') renderHistory(detail, entry.room);
  else if (entry.type === 'purchase-history') renderPurchaseHistory(detail, entry.room);
  else renderLive(detail, entry);
  list.scrollTop = listScroll; detail.scrollTop = detailScroll;
  revealSelection();
  if (focusKey) list.querySelector(`[data-key="${CSS.escape(focusKey)}"]`)?.focus({ preventScroll: true });
  else if (focusedId === 'archiveCode' || focusedId === 'archiveRoom') $(focusedId)?.focus({ preventScroll: true });
  else if (focusedAction && entry) detail.querySelector(`[data-room-action="${focusedAction}"]`)?.focus({ preventScroll: true });
}
function revealSelection() {
  const list = $('rooms'), active = list.querySelector('.room-option[aria-pressed="true"]');
  if (!active) return;
  const outer = list.getBoundingClientRect(), inner = active.getBoundingClientRect();
  if (inner.top < outer.top || inner.bottom > outer.bottom)
    list.scrollTop += inner.top - outer.top - Math.max(0, (list.clientHeight - inner.height) / 2);
}
function renderLive(panel, entry) {
  const room = entry.room, game = entry.type === 'game', purchase = !game && isPurchaseRoom(room), top = node('div', 'detail-top'), title = node('div'), buttons = node('div', 'detail-actions');
  const state = room.purpose === 'pot' ? potState(room) : room.purpose === 'chuansan' ? pill(room.onlineCount ? '传三 · 状态待确认' : '无人在线') : purchase ? pill(...purchaseRoomState(room)) : pill(game ? (labels[room.status] || '未知') : room.autoHoeingRunning ? '有成员锄地中' :
    room.onlineCount ? '已连接' : '无人在线', game ? room.status : room.onlineCount ? 'connected' : 'disconnected'), titleRow = node('div', 'detail-title');
  titleRow.append(roomCodeTitle('h2', room, !game), state);
  title.append(node('div', 'detail-eyebrow', game ? '当前游戏世界房间' : '当前助手房间 · ' + purposeLabel(room)), titleRow);
  if (!game && room.note) title.append(roomNoteText(room.note));
  buttons.append(logButton(game ? '下载世界房间日志' : purchase ? '查看/下载助手日志' : '下载助手自身日志', room.code, beijingMinute().slice(0, 10)));
  if (!game) {
    buttons.append(roomNoteButton(room));
    if (purchase) buttons.append(action('团购历史', () => showHistoryFor(room.code, true,
      room.purchase?.batchEndedAtUtc ? beijingMinute(Date.parse(room.purchase.batchEndedAtUtc)).slice(0, 10) : undefined), 'button compact'));
    else buttons.append(action('历史与日志', () => showHistoryFor(room.code), 'button compact'));
  }
  top.append(title, buttons); panel.append(top);
  if (!game && room.purpose === 'pot') {
    panel.append(node('p', 'history-note', room.pot?.summary || '等待罐子房间状态'), heading('罐子成员'));
    for (const member of room.pot?.members || []) {
      const player = room.members.find(m => m.uid === member.uid);
      const role = member.holder ? '小号 · 仅组队' : `主号 · 本次完成 ${member.completed} · 今日参与 ${member.usedToday}/6`;
      panel.append(node('p', 'history-note', `${player?.name || member.uid} · ${role} · ${member.worldState} · ${member.status}`));
    }
  }
  if (purchase) {
    panel.append(summaryLine([`在线 ${room.onlineCount} / ${room.memberCount}`, `最近状态 ${heartbeat(room.lastHeartbeatUtc)}`]),
      node('p', 'history-note', purchaseSummaryText(room)));
    const host = purchaseHostText(room), wait = purchaseWaitText(room);
    if (host) panel.append(node('p', 'history-note', host));
    if (wait) panel.append(node('p', 'history-note', wait));
    panel.append(memberSummary(room.members, true), heading('团购角色、个人状态与本机任务'));
    if (room.members.length) panel.append(purchaseMemberTable(room.members, room.purchase?.ended));
    else panel.append(node('p', 'history-note', '暂无已保存的成员信息。'));
    panel.append(heading('团购批次与日志'), purchaseBatchDetails(room));
    if (room.todayHoeing?.runs?.length) panel.append(heading('今日锄地记录（独立历史）', action('查看锄地历史', () => showHistoryFor(room.code), 'text-button')),
      node('p', 'history-note', AdminHoeingHistory.overview(room.todayHoeing)), batchDetails(room.code, room.todayHoeing, [], 'live'));
    return;
  }
  panel.append(summaryLine(game ? [`在线 ${room.onlineCount} / ${room.memberCount}`, room.worldRound ? `世界轮次 ${room.worldRound}` : '世界轮次未记录',
    `线路 ${route(room)}`, room.startedAtUtc ? '开锄 ' + duration(room.startedAtUtc) : '尚未开锄'] :
    [`在线 ${room.onlineCount} / ${room.memberCount}`, `最近状态 ${heartbeat(room.lastHeartbeatUtc)}`, AdminHoeingHistory.headline(room.todayHoeing)]),
    memberSummary(room.members), heading('房间成员'));
  if (room.members.length) panel.append(memberTable(room.members, game, room.totalRoutes));
  else panel.append(node('p', 'history-note', '暂无已保存的成员信息。'));
  if (game) {
    panel.append(heading('世界房间信息'), summaryLine([`房主 ${room.hostName || '未记录'}`,
      `建房 ${AdminHoeingHistory.time(room.createdAtUtc, beijingMinute().slice(0, 10))}`, `最近心跳 ${heartbeat(room.lastHeartbeatUtc)}`])); return;
  }
  panel.append(heading('今日锄地记录', action('查看全部历史', () => showHistoryFor(room.code), 'text-button')),
    node('p', 'history-note', AdminHoeingHistory.overview(room.todayHoeing)), batchDetails(room.code, room.todayHoeing, [], 'live'));
  if (hasPurchaseBatch(room)) panel.append(heading('最近团购批次（独立历史）'), purchaseBatchDetails(room, true));
}
function renderHistory(panel, room) {
  const top = node('div', 'detail-top'), title = node('div');
  title.append(node('div', 'detail-eyebrow', dailySnapshot.date + ' · 联机锄地助手房间历史'), node('h2', 'mono', room.code));
  top.append(title, logButton('下载助手自身日志', room.code, dailySnapshot.date));
  panel.append(top, summaryLine([`${room.hoeing.runs.length} 次批次记录`, `${room.worlds.length} 个已关联世界房间`]),
    node('p', 'history-note', '这里只表示所选日期的已保存记录，不代表房间当前在线。'));
  for (const warning of room.warnings || []) panel.append(node('div', 'history-warning', warning));
  const members = [...new Map(room.hoeing.runs.flatMap(r => r.members).map(m => [m.uid, m])).values()];
  if (members.length) {
    const line = node('div', 'member-summary'); for (const m of members) line.append(node('span', 'member-chip offline', m.name || m.uid)); panel.append(line);
  }
  panel.append(heading('锄地批次与世界房间'), batchDetails(room.code, room.hoeing, room.worlds));
}
function purchaseHistoryLogButton(code, date, batch) {
  return action('按此批次时段查看房间日志', () => {
    const started = batch.view.batchStartedAtUtc;
    openLogs(code, date, { direct: true }, started ? '房间自身日志（预设批次时段，非单一批次过滤）' : '房间自身日志（批次开始时间未记录，按日期查询）');
    if (started) setLogRange(beijingMinute(Date.parse(started)), batch.endedAtUtc ? beijingMinute(Date.parse(batch.endedAtUtc)) : beijingMinute());
  }, 'button compact');
}
function renderPurchaseHistory(panel, room) {
  const date = dailySnapshot.date, top = node('div', 'detail-top'), title = node('div');
  title.append(node('div', 'detail-eyebrow', date + ' · 狗粮团购房间历史'), node('h2', 'mono', room.code));
  top.append(title, logButton('查看/下载助手日志', room.code, date));
  panel.append(top, summaryLine([`${room.batches.length} 个团购批次`]),
    node('p', 'history-note', '按北京时间结清日归集已保存批次；今天另外显示当前未结清批次。历史成员结果不代表其当前连接或本机任务。'));
  for (const batch of room.batches) {
    const viewRoom = { purchase: batch.view, purchaseSummary: batch.summary, members: batch.view.members };
    const key = 'purchase-history:' + room.code + ':' + date + ':' + batch.view.batchId;
    const details = node('details', 'batch'), summary = node('summary'), first = node('div', 'batch-title'), body = node('div', 'batch-body');
    details.dataset.key = key;
    details.open = openBatches.get(key) ?? room.batches.length === 1;
    first.append(node('strong', '', '团购批次'), pill(...purchaseRoomState(viewRoom)));
    summary.append(first, node('div', 'history-note', `开始 ${AdminHoeingHistory.time(batch.view.batchStartedAtUtc, date)} · ${batch.endedAtUtc ? '结清 ' + AdminHoeingHistory.time(batch.endedAtUtc, date) : '当前未结清'}`));
    summary.append(node('div', 'history-note', purchaseSummaryText(viewRoom)));
    body.append(purchaseBatchDetails(viewRoom, true));
    if (batch.previousMains?.length) {
      body.append(heading('先前尝试（同一主号只计一人）'));
      const outcomes = [null, 'Succeeded', 'Partial', 'Failed', 'SkippedWholesaleB', 'NotExecuted', 'Cancelled'];
      for (const attempt of batch.previousMains) {
        const state = outcomes[attempt.outcome];
        const round = attempt.roundNumber > 0 ? `第 ${attempt.roundNumber} 轮` : '未开轮';
        body.append(node('p', 'history-note', [attempt.uid, round, purchaseStateText({ state }),
          purchaseReasonText(attempt.reason)].filter(Boolean).join(' · ')));
      }
    }
    body.append(purchaseHistoryLogButton(room.code, date, batch));
    details.append(summary, body);
    details.addEventListener('toggle', () => { if (details.isConnected) openBatches.set(key, details.open); });
    panel.append(details);
  }
}
function renderUnlinked(panel) {
  const query = $('search').value.trim().toLowerCase(), codes = dailySnapshot.unlinkedRooms.filter(code => !query || matches(code, query)), size = 20;
  unlinkedPage = Math.min(unlinkedPage, Math.max(0, Math.ceil(codes.length / size) - 1));
  panel.append(heading('其他已保存房间日志'), node('p', 'history-note', '这些房间没有可确认的助手或批次归属，仍可按房间号下载；不会猜测归并。'));
  for (const code of codes.slice(unlinkedPage * size, (unlinkedPage + 1) * size)) {
    const row = node('div', 'world-row'); row.append(cell(code, '归属未确认'), logButton('下载日志', code, dailySnapshot.date)); panel.append(row);
  }
  if (codes.length > size) {
    const pager = node('div', 'pager'), prev = action('上一页', () => { unlinkedPage--; render(); }), next = action('下一页', () => { unlinkedPage++; render(); });
    prev.disabled = unlinkedPage === 0; next.disabled = (unlinkedPage + 1) * size >= codes.length;
    pager.append(prev, node('span', '', `${unlinkedPage + 1} / ${Math.ceil(codes.length / size)}`), next); panel.append(pager);
  }
}
function setView(next) {
  if (next === 'live') liveDetailOpen = false;
  if (view !== next) { if (view !== 'summary') queries[view] = $('search').value; view = next; if (view !== 'summary') $('search').value = queries[view]; }
  $('liveTab').setAttribute('aria-pressed', String(view === 'live')); $('historyTab').setAttribute('aria-pressed', String(view === 'history'));
  $('summaryTab').setAttribute('aria-pressed', String(view === 'summary'));
  // 保留当前栏目地址，刷新或返回管理页时不会跳到错误的栏目。
  const url = new URL(location.href);
  if (view === 'live') url.searchParams.delete('view');
  else url.searchParams.set('view', view);
  if (url.href !== location.href) history.replaceState(history.state, '', url);
  if (view === 'summary') { render(); loadSummary(); return; }
  $('historyControls').hidden = view !== 'history'; $('liveFilters').hidden = view !== 'live';
  $('viewTitle').textContent = view === 'history' ? '历史与日志' : '实时房间';
  $('viewHint').textContent = view === 'history' ? '先选日期和助手房间，再查看锄地/团购批次与日志' : '选择左侧房间，在右侧查看状态与成员';
  $('directoryTitle').textContent = view === 'history' ? '已保存房间' : '当前房间';
  $('search').placeholder = view === 'history' ? '房间号、成员或批次 ID' : '搜索房间号、备注、昵称或 UID'; render();
  if (view === 'history') { if (!archiveLoaded) loadArchive(); if (!dailySnapshot || dailySnapshot.date !== $('historyDate').value) loadDaily(); }
}
function showHistoryFor(code, purchase = false, date = beijingMinute().slice(0, 10)) {
  $('historyDate').value = date; selected.history = (purchase ? 'purchase-history:' : 'history:') + code; queries.history = '';
  setView('history'); $('search').value = ''; render();
}
async function loadDaily() {
  const date = $('historyDate').value;
  if (!date) {
    historyRequest++; historyController?.abort(); historyLoading = false; historyDateLoading = null;
    dailySnapshot = null; selected.history = null;
    if (view === 'history') { $('viewHint').textContent = '请选择有效的历史日期'; render(); }
    return;
  }
  // 同一日期的慢响应不被下一次轮询作废；换日期则取消旧请求。
  if (historyLoading && historyDateLoading === date) return;
  const request = ++historyRequest; historyController?.abort();
  const controller = new AbortController(); historyController = controller; historyDateLoading = date;
  const timeout = setTimeout(() => controller.abort(), 15000);
  historyLoading = true; if (dailySnapshot?.date !== date) dailySnapshot = null;
  if (view === 'history') render();
  try {
    const response = await fetch('/api/admin/logs/cards?' + new URLSearchParams({ date }), { credentials: 'same-origin', cache: 'no-store', signal: controller.signal });
    if (response.status === 401) { location.replace('/admin/login'); return; }
    if (!response.ok) throw new Error(); const data = await response.json();
    if (request !== historyRequest || date !== $('historyDate').value) return;
    dailySnapshot = data; $('historyDates').replaceChildren(new Option('选择已有记录日期', ''));
    for (const day of data.dates) $('historyDates').add(new Option(day, day)); $('historyDates').value = date;
    if (view === 'history') { $('viewHint').textContent = '按日期选择助手房间，展开锄地/团购批次查看日志'; render(); }
  } catch { if (request === historyRequest && view === 'history') $('viewHint').textContent = '历史读取失败或超时，当前内容可能已过期；仍可输入房间号查询'; }
  finally { clearTimeout(timeout); if (request === historyRequest) { historyLoading = false; historyDateLoading = null; if (view === 'history') render(); } }
}
async function load() {
  if (liveLoading) return;
  liveLoading = true;
  const request = ++liveRequest, revision = noteRevision;
  try {
    const response = await fetch('/api/admin/rooms', { credentials: 'same-origin', cache: 'no-store', signal: AbortSignal.timeout(15000) });
    if (response.status === 401) { location.replace('/admin/login'); return; }
    if (!response.ok) throw new Error(); const data = await response.json();
    if (request !== liveRequest || revision !== noteRevision) return;
    snapshot = data; $('controlRooms').textContent = data.connectedControlRoomCount; $('controlMembers').textContent = data.connectedControlMemberCount;
    $('totalRooms').textContent = data.totalRoomCount; $('startedRooms').textContent = data.startedRoomCount;
    if (view === 'live') render();
    $('updated').textContent = '更新于 ' + new Date(data.capturedAtUtc).toLocaleTimeString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false });
    const notices = [];
    if (data.controlRoomNotesUnavailable) notices.push('助手房间备注暂不可读取，请刷新重试。');
    if (data.purchaseDataUnavailable) notices.push('房间用途和团购数据暂不可读取，请刷新重试。');
    $('notice').hidden = notices.length === 0;
    $('notice').textContent = notices.join(' ');
  } catch {
    if (request === liveRequest) { $('notice').hidden = false; $('notice').textContent = '无法取得最新状态，当前内容可能已过期。请刷新重试。'; $('updated').textContent = '连接失败'; }
  } finally {
    liveLoading = false;
    if (revision !== noteRevision) load();
  }
}
