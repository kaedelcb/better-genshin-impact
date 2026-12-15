'use strict';

const api = '/api/admin/room-management';
const byId = id => document.getElementById(id);
const dialog = byId('actionDialog');
let filters = {}, page = 1, pages = 1, requestSequence = 0;
const expandedRooms = new Set();

function readFilters() {
  return Object.fromEntries(Object.entries({ q: byId('roomSearch').value.trim(), status: byId('roomStatus').value,
    purpose: byId('roomPurpose').value, owner: byId('roomOwner').value, sort: byId('roomSort').value, pageSize: byId('pageSize').value }).filter(([, value]) => value));
}
let pendingAction = null, submitting = false;

async function request(path, options = {}) {
  const response = await fetch(api + path, { cache: 'no-store', ...options });
  if (response.status === 401) {
    location.assign('/admin/login');
    throw new Error('管理员登录已失效。');
  }
  if (!response.ok) {
    const error = await response.json().catch(() => null);
    throw new Error(error?.detail || `服务器返回 ${response.status}，请刷新核对。`);
  }
  return response.status === 204 ? null : response.json();
}

async function mutate(path, method, value) {
  const { token } = await request('/csrf');
  const headers = { 'X-CSRF-Token': token };
  if (value) headers['Content-Type'] = 'application/json';
  await request(path, { method, headers, body: value ? JSON.stringify(value) : undefined });
}

function notice(message) {
  const element = byId('managementNotice');
  element.textContent = message;
  element.hidden = !message;
}

function cell(row, text) {
  const td = document.createElement('td');
  td.textContent = text;
  row.append(td);
  return td;
}

function actionButton(container, text, onClick, { danger = false, disabled = false } = {}) {
  const button = document.createElement('button');
  button.type = 'button';
  button.textContent = text;
  button.disabled = disabled;
  if (danger) button.className = 'management-danger';
  button.addEventListener('click', onClick);
  container.append(button);
}

function textNode(tag, value, className) {
  const element = document.createElement(tag);
  if (className) element.className = className;
  element.textContent = value;
  return element;
}

function renderRoom(room) {
  const row = document.createElement('tr');
  const code = room.roomCode, purchase = room.purpose === 'purchase';
  const roomCell = cell(row, '');
  roomCell.append(textNode('strong', code, 'room-code'), textNode('span', room.purpose === 'pot' ? '罐子' : purchase ? '狗粮团购' : '联机锄地', 'pill'));
  const modeNames = { auto: '自动', hoeing: '锄地', purchase: '团购', pot: '罐子' };
  roomCell.append(textNode('small', `类型设置：${modeNames[room.roomType] || '自动'}`, 'muted'));
  if (room.note) roomCell.append(textNode('small', room.note, 'muted room-note'));
  const creatorCell = cell(row, '');
  if (room.creatorUid) {
    creatorCell.append(textNode('div', room.creatorName || '昵称未记录'), textNode('small', `UID ${room.creatorUid}`, 'muted'),
      textNode('small', room.ownerBound ? '已绑定' : '待绑定', 'muted owner-state'));
  } else {
    creatorCell.append(textNode('span', '创建者未记录', 'muted'));
  }
  const membersCell = cell(row, '');
  if (room.members?.length) {
    const details = document.createElement('details');
    details.className = 'room-members';
    details.open = expandedRooms.has(code);
    const firstNamed = room.members.find(member => member.name);
    details.append(textNode('summary', firstNamed ? `${firstNamed.name} · ${room.members.length} 人` : `${room.members.length} 位登记成员`));
    const list = document.createElement('ul');
    const settings = room.purchaseSettings, holderUids = settings?.holderUids || [];
    const activeBatch = room.purchase?.batchId && !room.purchase.ended;
    for (const member of room.members) {
      const item = document.createElement('li');
      item.append(textNode('span', member.name || '昵称未记录'), textNode('small', `UID ${member.uid}`, 'muted'));
      if (purchase) {
        const configuredRole = holderUids.includes(member.uid) ? '占位小号' : holderUids.length >= 3 ? '主号' : '待设置';
        const role = activeBatch ? room.purchase.members.find(m => m.uid === member.uid)?.role : null;
        if (settings) item.append(textNode('small', `登记角色：${configuredRole}`, 'muted'));
        if (role) item.append(textNode('small', `本批角色：${role === 'holder' ? '占位小号' : role === 'main' ? '主号' : '待确认'}`, 'muted'));
      }
      list.append(item);
    }
    details.append(list);
    if (purchase && settings) details.append(textNode('p', `登记等待（秒）：主号 ${settings.mainOnlineWaitSeconds} · 最终 ${settings.finalOnlineWaitSeconds} · 占位准备 ${settings.holderPreparationWaitSeconds} · 集合恢复 ${settings.gatheringRecoveryWaitSeconds}`, 'history-note'));
    details.addEventListener('toggle', () => details.open ? expandedRooms.add(code) : expandedRooms.delete(code));
    membersCell.append(details);
  } else {
    membersCell.append(textNode('span', '名单未记录', 'muted'));
  }
  const statusCell = cell(row, '');
  statusCell.append(textNode('span', room.busy ? '使用中' : '空闲', `room-status ${room.busy ? 'busy' : 'idle'}`));
  if (room.purchase?.batchId) {
    statusCell.append(textNode('small', room.purchase.ended ? '最近团购批次已结清' : '团购批次未结清', 'muted owner-state'));
    if (room.purchase.currentHostUid) statusCell.append(textNode('small', `当班主号 ${room.purchase.activeRounds?.map(r => r.mainUid).join('、') || room.purchase.currentHostUid}`, 'muted owner-state'));
  } else if (purchase) statusCell.append(textNode('small', '暂无团购批次上报', 'muted owner-state'));
  const menu = document.createElement('details');
  menu.className = 'room-action-menu';
  const label = textNode('summary', '管理');
  label.setAttribute('aria-label', `管理房间 ${code}`);
  const actions = document.createElement('div');
  actions.className = 'management-row-actions';
  menu.append(label, actions);
  cell(row, '').append(menu);
  if (room.creatorUid) {
    actionButton(actions, room.ownerBound ? '更换房主凭证' : '绑定房主', () => confirmAction({
      title: `绑定房间 ${code}`,
      description: `请核实创建者 ${room.creatorUid} 的身份，再粘贴其助手提供的房主管理编号。`,
      button: '绑定', key: true,
      run: publicKey => mutate(`/rooms/${encodeURIComponent(code)}/owner`, 'PUT', { creatorUid: room.creatorUid, publicKey }),
      success: `房间 ${code} 的房主管理编号已绑定。`, refresh: loadRooms
    }));
  }
  const typeSelect = document.createElement('select');
  typeSelect.setAttribute('aria-label', `房间 ${code} 类型`);
  for (const [value, label] of Object.entries(modeNames)) typeSelect.add(new Option(label, value));
  typeSelect.value = modeNames[room.roomType] ? room.roomType : 'auto';
  actions.append(typeSelect);
  actionButton(actions, '保存类型', () => {
    const roomType = typeSelect.value;
    confirmAction({ title: `设置房间 ${code} 类型`, description: `设置为${modeNames[roomType]}。只在房间无上线意图、无未结束任务时生效。`,
      button: '保存类型', run: () => mutate(`/rooms/${encodeURIComponent(code)}/type`, 'PUT', { roomType }),
      success: `房间 ${code} 的类型已保存。`, refresh: loadRooms });
  });
  const backupLabel = room.logBackupEnabled ? '移出日志备份白名单' : '加入日志备份白名单';
  if (room.logBackupEnabled) statusCell.append(textNode('small', '允许日志备份', 'muted owner-state'));
  actionButton(actions, backupLabel, () => confirmAction({
    title: `房间 ${code} · ${backupLabel}`,
    description: room.logBackupEnabled ? '停用本房间备份、通知和离线下载。在线取件不受影响。'
      : '允许本房间成员手动备份当天日志、通知同房在线成员备份。已授权的协助连接也能下载备份。',
    button: backupLabel, run: () => mutate(`/rooms/${encodeURIComponent(code)}/log-backup`, 'PUT', { enabled: !room.logBackupEnabled }),
    success: `房间 ${code} 已${backupLabel}。`, refresh: loadRooms
  }));
  actionButton(actions, '删除登记', () => confirmAction({
    title: `删除房间 ${code}`,
    description: '删除后成员将无法加入，服务器将保留历史日志。',
    button: '删除登记', run: () => mutate(`/rooms/${encodeURIComponent(code)}`, 'DELETE'),
    success: `房间 ${code} 的登记已删除。`, refresh: loadRooms
  }), { danger: true, disabled: room.busy });
  return row;
}

async function loadRooms() {
  const sequence = ++requestSequence;
  byId('roomRows').replaceChildren();
  byId('roomsEmpty').hidden = true;
  byId('previousPage').disabled = byId('nextPage').disabled = true;
  byId('roomCount').textContent = '正在读取房间…';
  byId('pageStatus').textContent = '';
  try {
    const data = await request('/rooms?' + new URLSearchParams({ ...filters, page }));
    if (sequence !== requestSequence) return;
    page = data.page;
    pages = data.pages;
    byId('roomRows').replaceChildren(...data.rooms.map(renderRoom));
    byId('roomsEmpty').hidden = data.rooms.length !== 0;
    byId('previousPage').disabled = page <= 1;
    byId('nextPage').disabled = page >= pages;
    byId('roomCount').textContent = `匹配 ${data.total} / ${data.allCount} 间`;
    byId('pageStatus').textContent = data.total ? `第 ${page} / ${pages} 页` : '';
  } catch (error) {
    if (sequence !== requestSequence) return;
    byId('roomCount').textContent = '';
    notice(error.message);
  }
}

async function loadBlocked() {
  const sequence = ++requestSequence;
  byId('blockedRows').replaceChildren();
  byId('blockedEmpty').hidden = true;
  try {
    const { uids } = await request('/blocked-uids');
    if (sequence !== requestSequence) return;
    byId('blockedRows').replaceChildren(...uids.map(uid => {
      const row = document.createElement('tr');
      cell(row, uid);
      actionButton(cell(row, ''), '解除禁用', () => confirmAction({
        title: `解除 UID ${uid} 的禁用`,
        description: '解除后，该 UID 可按正常房间权限建房和入房。',
        button: '解除禁用', run: () => mutate(`/blocked-uids/${encodeURIComponent(uid)}`, 'DELETE'),
        success: `已解除 UID ${uid} 的禁用。`, refresh: loadBlocked
      }));
      return row;
    }));
    byId('blockedEmpty').hidden = uids.length !== 0;
  } catch (error) {
    if (sequence === requestSequence) notice(error.message);
  }
}

function confirmAction(action) {
  pendingAction = action;
  byId('actionTitle').textContent = action.title;
  byId('actionDescription').textContent = action.description;
  byId('ownerKeyLabel').hidden = byId('ownerKey').hidden = !action.key;
  byId('ownerKey').required = Boolean(action.key);
  byId('ownerKey').value = '';
  byId('submitAction').textContent = action.button;
  byId('actionError').hidden = true;
  dialog.showModal();
}

byId('actionForm').addEventListener('submit', async event => {
  event.preventDefault();
  if (submitting || !pendingAction) return;
  const action = pendingAction;
  submitting = byId('submitAction').disabled = byId('cancelAction').disabled = true;
  byId('actionError').hidden = true;
  try {
    await action.run(byId('ownerKey').value.trim());
    dialog.close();
    notice(action.success);
    await action.refresh();
  } catch (error) {
    byId('actionError').textContent = error.message;
    byId('actionError').hidden = false;
  } finally {
    submitting = byId('submitAction').disabled = byId('cancelAction').disabled = false;
  }
});

byId('cancelAction').addEventListener('click', () => dialog.close());
dialog.addEventListener('cancel', event => { if (submitting) event.preventDefault(); });
function applyFilters() {
  filters = readFilters();
  page = 1;
  notice('');
  loadRooms();
}
byId('searchForm').addEventListener('submit', event => { event.preventDefault(); applyFilters(); });
for (const id of ['roomPurpose', 'roomStatus', 'roomOwner', 'roomSort', 'pageSize']) byId(id).addEventListener('change', applyFilters);
byId('resetFilters').addEventListener('click', () => { byId('searchForm').reset(); applyFilters(); });
byId('refreshRooms').addEventListener('click', () => { notice(''); loadRooms(); });
byId('previousPage').addEventListener('click', () => { if (page > 1) { page--; loadRooms(); } });
byId('nextPage').addEventListener('click', () => { if (page < pages) { page++; loadRooms(); } });

function showPanel(blocked) {
  byId('roomsTab').setAttribute('aria-pressed', String(!blocked));
  byId('blockedTab').setAttribute('aria-pressed', String(blocked));
  byId('roomsPanel').hidden = blocked;
  byId('blockedPanel').hidden = !blocked;
  notice('');
  if (blocked) loadBlocked();
  else loadRooms();
}

byId('roomsTab').addEventListener('click', () => showPanel(false));
byId('blockedTab').addEventListener('click', () => showPanel(true));
byId('blockForm').addEventListener('submit', event => {
  event.preventDefault();
  const field = byId('blockedUid');
  const uid = field.value.trim();
  confirmAction({
    title: `禁用 UID ${uid}`,
    description: '此 UID 将无法创建或加入助手房间及世界房间，包括直接使用 BGI。服务器会断开已连接的房间会话。',
    button: '加入黑名单',
    run: async () => { await mutate(`/blocked-uids/${encodeURIComponent(uid)}`, 'PUT'); field.value = ''; },
    success: `已禁用 UID ${uid}。`, refresh: loadBlocked
  });
});
byId('logout').addEventListener('click', async () => {
  try {
    const response = await fetch('/api/admin/logout', { method: 'POST' });
    if (!response.ok && response.status !== 401) throw new Error('退出失败，请重试。');
    location.assign('/admin/login');
  } catch (error) { notice(error.message); }
});

filters = readFilters();
loadRooms();
