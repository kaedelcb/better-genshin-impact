import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import test from 'node:test';

const source = await readFile(new URL('../../BgiCoordinatorServer/wwwroot/team/team.js', import.meta.url));
const { safeTeamTarget, lobbyFilters, isoBeijing, beijingInputValue, summarizeTimes, canApply, shareSummary, writeTeam } =
    await import(`data:text/javascript;base64,${source.toString('base64')}`);

test('sign-in return is limited to known team pages and allowed parameters', () => {
    assert.equal(safeTeamTarget('/team/post/demo_1/edit'), '/team/post/demo_1/edit');
    assert.equal(safeTeamTarget('/team/post/demo_1?action=apply&unknown=value#unused'), '/team/post/demo_1?action=apply');
    assert.equal(safeTeamTarget('/team/mine?view=applications&action=admin'), '/team/mine?view=applications');
    assert.equal(safeTeamTarget('/team?open=false&task=%E7%BD%90%E5%AD%90'), '/team?task=%E7%BD%90%E5%AD%90&open=false');
    for (const value of ['//outside.invalid/team', '/team/../admin', '/team\\outside.invalid', '/team/%2Foutside',
        '/team/login?return=/admin', '/team/invalid', '/team/post/one/applications']) {
        assert.equal(safeTeamTarget(value), '/team', value);
    }
});

test('filters preserve supported options and drop invalid time, type and page', () => {
    assert.equal(lobbyFilters(new URLSearchParams('task=abc&slot=22:15&character=x&open=false&match=true&page=3')).toString(),
        'task=abc&slot=22%3A15&character=x&match=true&open=false&page=3');
    assert.equal(lobbyFilters(new URLSearchParams('type=invalid&slot=24:55&page=2147483648&debug=true')).toString(), '');
});

test('date inputs are Beijing local and recurring schedules identify cross-midnight end', () => {
    assert.equal(isoBeijing('2027-02-08T22:00'), '2027-02-08T22:00:00+08:00');
    assert.equal(isoBeijing('2027-02-29T10:00'), null);
    assert.equal(isoBeijing('2027-02-08T22:00Z'), null);
    assert.equal(beijingInputValue('2027-02-07T16:00:00Z'), '2027-02-08T00:00');
    assert.equal(beijingInputValue('2027-02-08T12:30:00-04:00'), '2027-02-09T00:30');
    assert.deepEqual(summarizeTimes([{ day: 7, start: '23:00', end: '01:00', nextDay: true }], false), ['周日 23:00–次日 01:00']);
    assert.deepEqual(summarizeTimes([], true), ['时间可协商']);
});

test('resubmitting is offered only for an open post and the approved terminal outcomes', () => {
    assert.equal(canApply({ state: 'open' }), true);
    for (const status of ['withdrawn', 'left', 'notSelected']) assert.equal(canApply({ state: 'open' }, { status }), true);
    for (const status of ['joined', 'pending', 'declined', 'removed', 'closed']) assert.equal(canApply({ state: 'open' }, { status }), false);
    for (const state of ['full', 'paused', 'expired', 'ended', 'hidden']) assert.equal(canApply({ state }, { status: 'left' }), false);
});

test('public share deliberately excludes free-form text and private fields', () => {
    const share = shareSummary({ id: 'fake_abcd', region: '官服', tasks: ['联机锄地', '非系统标签'], type: 'long', state: 'open',
        title: '123456789', notes: '223456789', contactNumber: '323456789', nickname: '测试昵称', email: 'sample@example.invalid' },
    'https://site.invalid', { regions: ['官服'], tasks: ['联机锄地'] });
    assert.match(share, /官服 · 联机锄地/);
    assert.match(share, /https:\/\/site\.invalid\/team\/post\/fake_abcd$/);
    assert.doesNotMatch(share, /123456789|223456789|323456789|非系统标签|测试昵称|example\.invalid/);
});

test('every write obtains a fresh CSRF token, no-store JSON, and retains the supplied UUID and version', async t => {
    const calls = [];
    let tokenCount = 0;
    t.mock.method(globalThis, 'fetch', async (path, options) => {
        calls.push({ path, options });
        if (path.endsWith('/csrf')) return Response.json({ token: `token-${++tokenCount}` });
        return Response.json({ id: 'post_abcd' });
    });
    const payload = { action: 'pause', requestId: 'f34d90c1-8181-4225-8351-ef9a10c28cde', expectedVersion: 7 };
    await writeTeam('/posts/post_abcd/state', payload);
    await writeTeam('/posts/post_abcd', payload, 'PUT');
    assert.deepEqual(calls.map(call => [call.path, call.options.method, call.options.headers['X-CSRF-Token']]), [
        ['/api/team/csrf', 'GET', undefined], ['/api/team/posts/post_abcd/state', 'POST', 'token-1'],
        ['/api/team/csrf', 'GET', undefined], ['/api/team/posts/post_abcd', 'PUT', 'token-2'],
    ]);
    for (const { options } of calls) {
        assert.equal(options.cache, 'no-store');
        assert.equal(options.credentials, 'same-origin');
        if (options.method !== 'GET') {
            assert.equal(options.headers['Content-Type'], 'application/json');
            assert.deepEqual(JSON.parse(options.body), payload);
        }
    }
});

test('preflight failure never sends a mutation; response loss is marked uncertain without retries', async t => {
    const calls = [];
    let missing = true;
    t.mock.method(globalThis, 'fetch', async path => {
        calls.push(path);
        if (path.endsWith('/csrf')) return Response.json(missing ? {} : { token: 't' });
        throw new Error('network failure');
    });
    await assert.rejects(writeTeam('/reports', {}), { uncertain: false });
    assert.deepEqual(calls, ['/api/team/csrf']);
    missing = false;
    await assert.rejects(writeTeam('/reports', {}), { uncertain: true });
    assert.deepEqual(calls, ['/api/team/csrf', '/api/team/csrf', '/api/team/reports']);
});

test('JSON validation and conflict errors preserve the server fields for inline feedback', async t => {
    let code = 'FIELD_INVALID';
    t.mock.method(globalThis, 'fetch', async path => path.endsWith('/csrf') ? Response.json({ token: 't' }) :
        Response.json({ code, message: '服务器反馈', ...(code === 'FIELD_INVALID' ? { field: 'contactNumber' } : { currentVersion: 8 }) },
            { status: code === 'FIELD_INVALID' ? 400 : 409 }));
    await assert.rejects(writeTeam('/posts', {}), { message: '服务器反馈', status: 400, field: 'contactNumber', uncertain: false });
    code = 'STATE_CHANGED';
    await assert.rejects(writeTeam('/posts/post_abcd/state', {}), { status: 409, code: 'STATE_CHANGED', currentVersion: 8, uncertain: false });
});
