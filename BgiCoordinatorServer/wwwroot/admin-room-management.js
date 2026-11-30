'use strict';

const api = '/api/admin/room-management';
const byId = id => document.getElementById(id);
const dialog = byId('actionDialog');
let query = '', page = 1, pages = 1, requestSequence = 0;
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

function renderRoom(room) {
  const row = document.createElement('tr');
  const code = room.roomCode;
  cell(row, code);
  cell(row, room.creatorUid || '未记录');
  cell(row, room.memberCount);
  cell(row, room.busy ? '使用中' : '空闲');
  const actions = document.createElement('div');
  actions.className = 'management-row-actions';
  cell(row, '').append(actions);
  if (room.creatorUid) {
    actionButton(actions, room.ownerBound ? '更换房主凭证' : '绑定房主', () => confirmAction({
      title: `绑定房间 ${code}`,
      description: `请核实创建者 ${room.creatorUid} 的身份，再粘贴其助手提供的房主管理编号。`,
      button: '绑定', key: true,
      run: publicKey => mutate(`/rooms/${encodeURIComponent(code)}/owner`, 'PUT', { creatorUid: room.creatorUid, publicKey }),
      success: `房间 ${code} 的房主管理编号已绑定。`, refresh: loadRooms
    }));
  }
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
  try {
    const data = await request('/rooms?' + new URLSearchParams({ q: query, page }));
    if (sequence !== requestSequence) return;
    page = data.page;
    pages = data.pages;
    byId('roomRows').replaceChildren(...data.rooms.map(renderRoom));
    byId('roomsEmpty').hidden = data.rooms.length !== 0;
    byId('previousPage').disabled = page <= 1;
    byId('nextPage').disabled = page >= pages;
    byId('roomCount').textContent = `共 ${data.total} 个登记 · 第 ${page} / ${pages} 页`;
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
byId('searchForm').addEventListener('submit', event => {
  event.preventDefault();
  query = byId('roomSearch').value.trim();
  page = 1;
  notice('');
  loadRooms();
});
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
    description: '此 UID 将无法创建或加入助手房间。服务器会断开该 UID 已连接的助手会话。',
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

loadRooms();
