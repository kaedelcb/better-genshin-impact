'use strict';
$('liveTab').addEventListener('click', () => setView('live'));
$('backToOverview').addEventListener('click',()=>{liveDetailOpen=false;render();});
$('openWorkbench').addEventListener('click',()=>{liveDetailOpen=true;render();});
$('overviewSearch').addEventListener('input',()=>{$('search').value=$('overviewSearch').value;queries.live=$('search').value;selected.live=null;render();});
$('overviewType').addEventListener('change',()=>{$('roomType').value=$('overviewType').value;selected.live=null;render();});
$('overviewFilter').addEventListener('change',()=>{$('filter').value=$('overviewFilter').value;selected.live=null;render();});
$('historyTab').addEventListener('click', () => setView('history'));
$('summaryTab').addEventListener('click', () => setView('summary'));
initSummary();
$('findLogs').addEventListener('click', () => { setView('history'); $('archiveCode')?.focus(); });
$('search').addEventListener('input', () => { if(view==='live')$('overviewSearch').value=$('search').value; queries[view] = $('search').value; selected[view] = null; unlinkedPage = 0; render(); });
$('filter').addEventListener('change', () => { selected.live = null; $('overviewFilter').value=$('filter').value; render(); });
$('roomType').addEventListener('change', () => { selected.live = null; $('overviewType').value=$('roomType').value; render(); });
$('refresh').addEventListener('click', () => { load(); if (view === 'history') { loadDaily(); loadArchive(); } if (view === 'summary') loadSummary(); });
$('logout').addEventListener('click', async () => {
  try {
    const response = await fetch('/api/admin/logout', { method: 'POST', credentials: 'same-origin' });
    if (!response.ok) throw new Error(); location.replace('/admin/login');
  } catch { $('notice').hidden = false; $('notice').textContent = '退出失败，请重试。'; }
});
$('historyDate').value = beijingMinute().slice(0, 10);
$('historyDate').addEventListener('change', () => { selected.history = null; unlinkedPage = 0; loadDaily(); });
$('historyDates').addEventListener('change', () => {
  if ($('historyDates').value) { $('historyDate').value = $('historyDates').value; selected.history = null; unlinkedPage = 0; loadDaily(); }
});
$('historyToday').addEventListener('click', () => { $('historyDate').value = beijingMinute().slice(0, 10); selected.history = null; unlinkedPage = 0; loadDaily(); });
$('logMerge').addEventListener('change', () => {
  if (logDownloading) return;
  activeLogSelection = $('logMerge').checked ? {} : { direct: true };
  $('logScope').textContent = $('logMerge').checked ? '合并此房间及已确认关联的历史世界日志' : '仅此房间号自身保存的日志';
});
$('roomNoteForm').addEventListener('submit', saveRoomNote);
$('roomNoteCancel').addEventListener('click', () => $('roomNoteDialog').close());
$('roomNoteDialog').addEventListener('cancel', event => { if (savingNote) event.preventDefault(); });
$('roomNoteDialog').addEventListener('close', () => {
  const key = 'control:' + activeNoteCode;
  activeNoteCode = null;
  if (view !== 'live') return;
  if (liveDetailOpen) {
    if (selected.live === key) $('detail').querySelector('[data-room-action="note"]')?.focus({ preventScroll: true });
  } else {
    const button = $('overviewRooms').querySelector(`[data-key="${CSS.escape(key)}"] [data-room-action="note"]`);
    (button || $('overviewSearch')).focus({ preventScroll: true });
  }
});
$('logDownload').addEventListener('click', downloadLogs);
$('logRefresh').addEventListener('click', () => { loadLogs(); if (activeLogCode) loadLogDates(activeLogCode); });
$('logClose').addEventListener('click', () => $('logDialog').close());
for (const id of ['logStartHour', 'logEndHour', 'logStartMinute', 'logEndMinute']) {
  const max = id.endsWith('Hour') ? 24 : 60;
  for (let index = 0; index < max; index++) { const value = String(index).padStart(2, '0'); $(id).add(new Option(value, value)); }
}
for (const id of rangeControls) $(id).addEventListener('change', () => { $('logDownloadStatus').textContent = ''; updateLogRange(); });
$('logSavedDate').addEventListener('change', () => {
  const date = $('logSavedDate').value;
  if (date) { $('logDownloadStatus').textContent = ''; setLogRange(date + 'T00:00', date + 'T23:59'); }
});
$('logToday').addEventListener('click', () => { $('logDownloadStatus').textContent = ''; todayLogRange(); });
$('logLastHour').addEventListener('click', () => { $('logDownloadStatus').textContent = ''; setLogRange(beijingMinute(Date.now() - 3600000), beijingMinute()); });
$('logDialog').addEventListener('close', () => { activeLogCode = null; logView++; downloadController?.abort(); logRequest++; logDateRequest++; });
// 从线路/房间管理进入时直接打开对应栏目，未知参数仍使用实时房间。
const initialView = new URLSearchParams(location.search).get('view');
if (initialView === 'history' || initialView === 'summary') setView(initialView);
load();
let resizeTimer;
window.addEventListener('resize', () => { clearTimeout(resizeTimer); resizeTimer = setTimeout(revealSelection, 100); });
setInterval(() => { load(); if (view === 'history') loadDaily(); }, 10000);
