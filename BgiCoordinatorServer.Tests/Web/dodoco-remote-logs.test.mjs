import assert from 'node:assert/strict';
import { webcrypto } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import test from 'node:test';
import vm from 'node:vm';
import { deflateRawSync, gzipSync } from 'node:zlib';

const root = new URL('../../BgiCoordinatorServer/wwwroot/', import.meta.url);
const source = (await Promise.all(['dodoco-operations.js', 'dodoco-remote-logs.js'].map(name => readFile(new URL(name, root), 'utf8')))).join('\n');
const target = 'member_online', offline = 'member_offline', version = 'a'.repeat(32);
const day = '2026-10-30', older = '2026-10-29';
const bgi = 'better-genshin-impact20261030.log', assistant = 'assistant_runtime.2026-10-30.log';
const marker = 'assistant_runtime.0000-00-00.full-day-scope.log';
const descriptor = name => ({ name, size:64, lastWrite:'2026-11-01T04:00:00' });

function setup(options = {}) {
    const saved = [], calls = [], status = new Map();
    const backupList = { day, members:[{uid:offline, name:'离线成员', version}], canNotify:options.authorized === true };
    const conn = { async invoke(method, {name, payload:p}) {
        assert.equal(method, 'Dispatch');
        assert.equal(p.roomCode, 'TEST-ROOM');
        calls.push({name, ...p});
        if (name === 'log.backup') {
            if (p.action === 'list') return {payload:backupList};
            if (p.action === 'get') {
                assert.equal(p.day, day); assert.equal(p.targetUid, offline); assert.equal(p.version, version); assert.equal(p.offset, 0);
                return {payload:{data:backupData, last:true}};
            }
            if (p.action === 'notify') return {payload:options.notifyReply || {notified:2, launchers:1}};
            throw new Error('房间未启用启动器');
        }
        if (name === 'log.requestFiles' && !options.hold) {
            queueMicrotask(() => send('log.fileList', p, {files:options.files || [descriptor(marker), descriptor(bgi), descriptor(assistant)]}));
        } else if (name === 'log.requestDownload') {
            if (p.fileName === options.disconnectOn) {
                queueMicrotask(() => {context.roomReady=false; api.rlConnection(false);});
                return {payload:{ack:true}};
            }
            const data = gzipSync(Buffer.from(`原始日志:${p.fileName}`)).toString('base64');
            queueMicrotask(() => send('log.fileChunk', p, {seq:0, totalChunks:1, chunkBase64:data, fileName:p.fileName, done:true}));
        }
        return {payload:{ack:true}};
    }};
    let id = 0, backupData = '';
    const context = vm.createContext({Blob, TextEncoder, TextDecoder, DecompressionStream, atob, crypto:webcrypto,
        setTimeout, clearTimeout, window:{}, d:key => { if (!status.has(key)) status.set(key, {}); return status.get(key); },
        roomCode:'TEST-ROOM', roomReady:true, players:[{playerUid:target, playerName:'在线成员', online:true}], connection:conn,
        newRequestId:() => `test-${++id}`, makeEnvelope:(_type, name, payload) => ({name, payload}),
        checkGatewayError:r => { if (r.payload.error) throw new Error(r.payload.error.message); },
        dodocoSave:(data, name, type) => saved.push({data, name, type})
    });
    vm.runInContext(`${source}\nthis.api={rl,roomLogs,rlCapture,rlEvent,rlConnection,rlRequestFiles,rlRequestDownload,rlRequestId,rlValidDay,roomLogRun,roomLogZip,roomLogBackupEntries,rlNotifyBackup};`, context);
    const api = context.api;
    const send = (name, request, reply, uid = request.targetUid, src = 'own') => api.rlEvent({name, payload:{...reply, requestId:request.requestId, uid}}, src);
    return {api, calls, saved, send, backupList, status, context, setBackup:data => { backupData = data; }};
}

async function savedEntries(item) {
    assert.equal(item.type, 'application/zip');
    const data = Buffer.from(await item.data.arrayBuffer()), rows = new Map();
    for (let offset = 0; data.readUInt32LE(offset) === 0x04034b50;) {
        const size = data.readUInt32LE(offset + 18), nameSize = data.readUInt16LE(offset + 26);
        const name = data.subarray(offset + 30, offset + 30 + nameSize).toString('utf8');
        const start = offset + 30 + nameSize + data.readUInt16LE(offset + 28);
        rows.set(name, data.subarray(start, start + size).toString('utf8'));
        offset = start + size;
    }
    return rows;
}

// 改写一个无注释、单文件存储 ZIP 的压缩字段，生成 PC 常见的 seekable Deflate ZIP 测试样例。
async function deflatedBackup(api, name, bytes) {
    const raw = Buffer.from(await api.roomLogZip([{name, data:bytes}]).arrayBuffer());
    const central = raw.readUInt32LE(raw.length - 6), start = 30 + Buffer.byteLength(name), compressed = deflateRawSync(bytes);
    const zip = Buffer.concat([raw.subarray(0, start), compressed, raw.subarray(central)]);
    const dir = start + compressed.length;
    zip.writeUInt16LE(8, 8); zip.writeUInt32LE(compressed.length, 18);
    zip.writeUInt16LE(8, dir + 10); zip.writeUInt32LE(compressed.length, dir + 20);
    zip.writeUInt32LE(dir, zip.length - 6);
    return zip;
}

test('date-scoped list and files use PC IDs; offline room backup stays incomplete', async () => {
    const f = setup();
    f.setBackup((await deflatedBackup(f.api, assistant, Buffer.from('离线分房日志'))).toString('base64'));
    await f.api.roomLogRun({mode:'full', date:day, selected:[target, offline]});
    assert.equal(f.saved.length, 1);
    assert.match(f.saved[0].name, /2026-10-30-成员完整日志（含未完整项）\.zip$/);
    const entries = await savedEntries(f.saved[0]);
    assert.equal(entries.size, 4);
    assert.ok([...entries].some(([k, v]) => k.endsWith('/' + bgi) && v === `原始日志:${bgi}`));
    assert.ok([...entries].some(([k, v]) => k.endsWith('/分房备份（不完整）/' + assistant) && v === '离线分房日志'));
    assert.ok([...entries.keys()].every(k => !k.includes(marker)));
    assert.match(entries.get('下载结果.txt'), /两类日志均收齐 1\/2 人，仅有不完整分房备份 1 人/);
    assert.match(entries.get('下载结果.txt'), /不含入房前、离房后、其他房间和未连接期间/);
    const downloads = f.calls.filter(c => c.name.startsWith('log.request'));
    assert.equal(downloads.length, 3);
    assert.equal(new Set(downloads.map(d => d.requestId)).size, 3);
    for (const request of downloads) {
        assert.equal(request.targetUid, target);
        assert.match(request.requestId, /^full\.20261030\.[a-f0-9]{32}$/);
    }
    assert.equal(f.calls.some(c => c.action === 'hostList'), false);
});

test('original room disconnect exports already collected files with an explicit partial result', async () => {
    const f=setup({disconnectOn:bgi});
    await f.api.roomLogRun({mode:'full', date:day, selected:[target]});
    assert.equal(f.saved.length,1);
    assert.match(f.saved[0].name,/中断，仅已取得/);
    const entries=await savedEntries(f.saved[0]);
    assert.ok([...entries.keys()].some(name=>name.endsWith('/'+assistant)));
    assert.ok(![...entries.keys()].some(name=>name.endsWith('/'+bgi)));
    assert.match(entries.get('下载结果.txt'),/原房间连接中断.*仅导出已取得/);
});

test('without the full-day marker room segments remain available only through the ordinary path', async () => {
    const f = setup({files:[descriptor(bgi), descriptor(assistant)]});
    await f.api.roomLogRun({mode:'full', date:day, selected:[target]});
    assert.equal(f.saved.length, 0);
    assert.match(f.status.get('roomLogStatus').textContent, /未确认完整日志范围/);
    assert.equal(f.calls.some(c => c.name === 'log.requestDownload'), false);
    const ctx = f.api.rlCapture(), list = await f.api.rlRequestFiles(ctx, target);
    assert.equal(list[0].name, bgi);
    assert.match(Buffer.from(await f.api.rlRequestDownload(ctx, target, bgi)).toString('utf8'), /原始日志/);
    assert.match(f.calls.at(-1).requestId, /^test-/);
});

test('an offline backup cannot satisfy a different requested date', async () => {
    const f = setup();
    await f.api.roomLogRun({mode:'full', date:older, selected:[offline]});
    assert.equal(f.saved.length, 0);
    assert.equal(f.calls.some(c => c.action === 'get'), false);
    assert.match(f.status.get('roomLogStatus').textContent, /无 2026-10-29 可用的本房间备份，不完整/);
    assert.equal(f.api.rlValidDay('2026-02-29'), false);
    assert.equal(f.api.rlValidDay('2028-02-29'), true);
});

test('individual offline download identifies both log kinds as a room backup, never as complete', async () => {
    const f = setup();
    const zip = f.api.roomLogZip([bgi, assistant].map(name => ({name, data:Buffer.from('room segment')})));
    f.setBackup(Buffer.from(await zip.arrayBuffer()).toString('base64'));
    await f.api.roomLogRun({mode:'backup', date:day, selected:[offline]});
    assert.equal(f.saved.length, 1);
    assert.match(f.saved[0].name, /当天分房备份\.zip$/);
    assert.match((await savedEntries(f.saved[0])).get('下载结果.txt'), /两类日志均收齐 0\/1 人，仅有不完整分房备份 1 人/);
    assert.equal(f.calls.some(c => c.name.startsWith('log.request')), false);
});

test('wrong member/source events and send ACK do not finish a download; disconnect prevents export', async () => {
    const f = setup({hold:true});
    const run = f.api.roomLogRun({mode:'full', date:day, selected:[target]});
    await new Promise(resolve => setImmediate(resolve));
    const request = f.calls.find(x => x.name === 'log.requestFiles');
    assert.ok(request);
    f.send('log.fileList', request, {files:[descriptor(marker)]}, 'wrong_uid');
    f.send('log.fileList', request, {files:[descriptor(marker)]}, target, {});
    assert.equal(f.api.rl.pending.size, 1);
    f.context.roomReady = false; f.api.rlConnection(false);
    f.send('log.fileList', request, {files:[descriptor(marker), descriptor(bgi)]});
    await run;
    assert.equal(f.saved.length, 0);
    assert.equal(f.api.roomLogs.running, false);
    assert.match(f.status.get('rlStatus').textContent, /已断开.*未确认/);
});

test('direct notify rechecks authorization and requires dispatch counts, not an upload claim', async () => {
    const f = setup({authorized:true});
    f.api.rl.backups = { ...f.backupList, canNotify:false };
    await f.api.rlNotifyBackup();
    assert.equal(f.calls.length, 0);
    f.api.rl.backups = { ...f.backupList };
    f.backupList.canNotify = false;
    await f.api.rlNotifyBackup();
    assert.equal(f.calls.some(c => c.action === 'notify'), false);
    f.backupList.canNotify = true;
    await f.api.rlNotifyBackup();
    assert.equal(f.calls.at(-1).action, 'notify');
    assert.equal(f.calls.at(-1).day, day);
    assert.match(f.status.get('rlStatus').textContent, /2 个在线执行端、1 个启动器.*上传结果待确认/);
    const noReceipt = setup({authorized:true, notifyReply:{ack:true}});
    noReceipt.api.rl.backups = noReceipt.backupList;
    await noReceipt.api.rlNotifyBackup();
    assert.match(noReceipt.status.get('rlStatus').textContent, /未确认.*未收到有效的通知回执/);
});

test('backup ZIP validates whitelist, checksum and decompressed byte budget', async () => {
    const {api} = setup();
    const valid = await deflatedBackup(api, bgi, Buffer.from('sample log'));
    assert.equal((await api.roomLogBackupEntries(new Blob([valid])))[0].name, bgi);
    await assert.rejects(api.roomLogBackupEntries(new Blob([valid]), 3), /无效或不完整/);
    const invalidName = await deflatedBackup(api, 'readme.txt', Buffer.from('not a log'));
    await assert.rejects(api.roomLogBackupEntries(new Blob([invalidName])), /无效或不完整/);
    const central = valid.readUInt32LE(valid.length - 6);
    valid.writeUInt32LE(0, central + 16);
    await assert.rejects(api.roomLogBackupEntries(new Blob([valid])), /无效或不完整/);
});
