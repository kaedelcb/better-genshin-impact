// Isolated browser fixture for admin-monitor: no real room, login, credentials, filesystem logs or game.
import http from 'node:http';
import {readFile} from 'node:fs/promises';

const root = new URL('../../BgiCoordinatorServer/wwwroot/', import.meta.url);
const now = new Date().toISOString();
const members = [
    ['主号甲', 'Succeeded'], ['主号乙', 'Waiting'], ['主号丙', 'idle'], ['主号丁', 'Partial'],
    ['占位甲', 'waiting'], ['占位乙', 'waiting'], ['占位丙', 'waiting']
].map(([name, state], index) => {
    const uid = String(10001 + index);
    return {name, uid, online: true, lastHeartbeatUtc: now, taskRunning: index === 1,
        currentTaskName: index === 1 ? '普通配置组' : null,
        purchase: {uid, state, role: index < 4 ? 'main' : 'holder', participating: index !== 2,
            registered: index !== 2, completionActionRequested: index === 0,
            reason: index === 1 ? 'manual_work_priority' : index === 3 ? '该区域占位已失效' : null}};
});
const room = {code: 'TST017', purpose: 'purchase', onlineCount: members.length, memberCount: members.length,
    lastHeartbeatUtc: now, members,
    purchase: {batchId: 'example', batchStartedAtUtc: now, ended: false,
        waitReason: '等待主号乙的人工任务结束', members: members.map(m => m.purchase)},
    purchaseSummary: {mainCount: 3, roomMainCount: 4, settledCount: 2, completedCount: 1, skippedCount: 0,
        abnormalCount: 1, partialCount: 1, failedCount: 0, cancelledCount: 0, notExecutedCount: 0, pendingCount: 1}};
const data = {capturedAtUtc: now, connectedControlRoomCount: 1, connectedControlMemberCount: members.length,
    totalRoomCount: 0, startedRoomCount: 0, rooms: [], controlRooms: [room]};
http.createServer(async (req, res) => {
    const path = new URL(req.url, 'http://localhost').pathname;
    if (path === '/api/admin/rooms') {
        res.writeHead(200, {'Content-Type': 'application/json'});
        return res.end(JSON.stringify(data));
    }
    if (path === '/favicon.ico') return res.writeHead(204).end();
    const name = path === '/' ? 'admin-monitor.html' : path.slice(1);
    if (!/^(admin-[a-z-]+|project-star)\.(js|css|html)$/.test(name)) return res.writeHead(404).end();
    try {
        const body = await readFile(new URL(name, root));
        const type = name.endsWith('.js') ? 'text/javascript' : name.endsWith('.css') ? 'text/css' : 'text/html';
        res.writeHead(200, {'Content-Type': type + '; charset=utf-8', 'Cache-Control': 'no-store'}).end(body);
    } catch { res.writeHead(404).end(); }
}).listen(8967, '127.0.0.1', () => console.log('Synthetic purchase fixture on port 8967'));
