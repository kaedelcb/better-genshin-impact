'use strict';

const teamAdminApi = '/api/admin/team';
const byId = id => document.getElementById(id);
const views = ['users', 'posts', 'reports', 'settings'];
const lists = {
    users: { label: '用户', page: 1, query: null, render: renderUser },
    posts: { label: '召集', page: 1, query: '', render: renderPost },
    reports: { label: '举报', page: 1, render: renderReport }
};
const settingsKeys = ['registerOpen', 'limit', 'activePostsLimit', 'announcement'];
const beijingTime = new Intl.DateTimeFormat('zh-CN', {
    timeZone: 'Asia/Shanghai', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23'
});
const dialog = byId('teamActionDialog');
const selected = new Set(), userChecks = new Map();
let view = 'users', listRead = 0, overviewRead = 0, redirecting = false;
let dialogState = null, settingsSnapshot = null, settingsBusy = false, settingsStale = false;

class TeamAdminError extends Error {
    constructor(message, status = 0, code = '', field = '', uncertain = false) {
        super(message);
        Object.assign(this, { status, code, field, uncertain });
    }
}

async function request(path, options = {}, mutates = false) {
    const controller = new AbortController();
    const timeout = setTimeout(() => controller.abort(), 15000);
    try {
        const response = await fetch(teamAdminApi + path, {
            ...options, credentials: 'same-origin', mode: 'same-origin', cache: 'no-store', redirect: 'error', signal: controller.signal
        });
        if (response.status === 401) {
            if (!redirecting) { redirecting = true; location.replace('/admin/login'); }
            throw new TeamAdminError('管理员会话已失效，请重新登录。', 401);
        }
        if (response.ok && response.status === 204) return null;
        const data = await response.json().catch(() => null);
        if (!response.ok) {
            const message = typeof data?.message === 'string' && data.message
                ? data.message
                : response.status === 503 ? '组队管理暂不可用，请稍后重试。' : `请求失败（${response.status}），请稍后重试。`;
            throw new TeamAdminError(message, response.status, data?.code, data?.field, mutates && response.status >= 500);
        }
        if (data === null) throw new TeamAdminError('服务器返回了无法读取的结果。', 0, '', '', mutates);
        return data;
    } catch (error) {
        if (error instanceof TeamAdminError) throw error;
        throw new TeamAdminError('未收到服务器响应，请检查连接。', 0, '', '', mutates);
    } finally { clearTimeout(timeout); }
}

async function sendJson(path, body, method = 'POST', mutates = true) {
    const csrf = await request('/csrf');
    if (typeof csrf?.token !== 'string' || !csrf.token) throw new TeamAdminError('无法获取操作凭据，请刷新后重试。');
    return request(path, {
        method, headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrf.token }, body: JSON.stringify(body)
    }, mutates);
}

function requestId() {
    if (!globalThis.crypto?.randomUUID) throw new TeamAdminError('当前连接不支持安全提交。请通过 HTTPS 打开管理页。');
    return crypto.randomUUID();
}

function text(tag, value, className = '') {
    const element = document.createElement(tag);
    element.textContent = value ?? '';
    if (className) element.className = className;
    return element;
}

function button(label, handler, name = label) {
    const control = text('button', label);
    control.type = 'button';
    control.setAttribute('aria-label', name);
    control.addEventListener('click', () => handler(control));
    return control;
}

function count(value) {
    return Number.isSafeInteger(value) && value >= 0 ? value : '—';
}

function time(value, missing = '未记录') {
    if (typeof value !== 'string' || !/(Z|[+-]\d{2}:\d{2})$/i.test(value) || !Number.isFinite(Date.parse(value))) return text('span', missing);
    const result = text('time', beijingTime.format(new Date(value)));
    result.dateTime = value;
    return result;
}

function labelledData(entries) {
    const list = text('dl', '', 'team-admin-data');
    for (const [label, value] of entries) {
        const pair = text('div'), description = text('dd');
        description.append(value);
        pair.append(text('dt', label), description);
        list.append(pair);
    }
    return list;
}

function usersQuery() {
    const preset = byId('usersDaysPreset').value;
    return {
        q: byId('usersQuery').value.trim(), mode: byId('usersMode').value, sort: byId('usersSort').value,
        days: Number(preset === 'custom' ? byId('usersDays').value : preset)
    };
}

function updateSelection(clear = false) {
    if (clear) selected.clear();
    const applied = lists.users.query;
    const draft = usersQuery();
    const dirty = !applied || Object.keys(draft).some(key => applied[key] !== draft[key]);
    if (dirty) selected.clear();
    for (const [id, { check, row }] of userChecks) {
        check.checked = selected.has(id);
        check.disabled = dirty;
        row.classList.toggle('is-selected', check.checked);
    }
    byId('previewCleanup').disabled = !selected.size;
    byId('clearUsersSelection').disabled = !selected.size;
    byId('usersSelection').textContent = dirty ? '筛选条件已修改，请先查询。' : selected.size
        ? `本页已选 ${selected.size} 个账号 · 清理门槛：超过 ${applied.days} 天未活跃。`
        : `勾选本页账号后可预览 · 清理门槛：超过 ${applied.days} 天未活跃。`;
}

function renderUser(user) {
    const row = text('li', '', 'team-admin-record team-admin-user');
    const account = user.username || '账号未记录';
    const identity = text('div', '', 'team-admin-identity'), names = text('div');
    const select = text('label', '', 'team-admin-check team-admin-select'), check = text('input');
    check.type = 'checkbox';
    check.addEventListener('change', () => {
        if (check.checked) selected.add(user.id);
        else selected.delete(user.id);
        updateSelection();
    });
    userChecks.set(user.id, { check, row });
    select.append(check, text('span', `选择账号 ${account}`, 'team-admin-sr-only'));
    names.append(text('h3', account), text('p', user.nickname || '未设置昵称', 'muted'), text('p', user.emailMasked || '未记录邮箱', 'muted'),
        text('span', user.restricted ? '已限制' : '正常', user.restricted ? 'pill failed' : 'pill connected'));
    identity.append(select, names);
    const end = text('div', '', 'team-admin-record-end');
    const action = user.restricted ? 'restore' : 'restrict', label = user.restricted ? '解除限制' : '限制账号';
    const controls = text('div', '', 'actions');
    controls.append(button(label, opener => confirmRecord(opener, {
        record: user, path: 'users', action, title: `${label}：${account}`, label,
        description: user.restricted
            ? '解除后账号可以重新登录，但不会恢复旧会话、已结清的报名或已下架的召集。'
            : '限制后将撤销广场登录，隐藏其召集与联系方式，并结清其在他人召集中的待确认或已加入关系。受限账号仍占用注册名额，不影响 QQ 群。'
    }), `${label}：${account}`));
    end.append(text('p', `发帖 ${count(user.postCount)} · 报名 ${count(user.applicationCount)}`),
        text('p', `当前组队关系 ${count(user.activeRelations)}`), controls);
    row.append(identity, labelledData([
        ['注册', time(user.registeredAt)], ['最近登录', time(user.lastLoginAt)],
        ['最近主动活跃', time(user.lastActiveAt)], ['最近参与', time(user.lastParticipationAt, '尚未参与')]
    ]), end);
    return row;
}

const postLabels = { open: '招募中', paused: '已暂停', full: '已满员', expired: '已到期', ended: '已结束', hidden: '不可见' };
const reportLabels = { pending: '待处理', dismissed: '已驳回', resolved: '已处理' };
const postActions = {
    hide: ['下架', '下架后公众无法查看此召集，也不能报名或获取联系方式。不修改作者原文。'],
    restore: ['恢复', '恢复后根据截止时间、账号限制和现有名额判断是否可见或招募，不重置截止或恢复旧关系。'],
    pin: ['置顶', '有效的召集将在招募大厅优先显示；置顶不会让已失效的召集重新开放。'],
    unpin: ['取消置顶', '召集将恢复常规排序，不改变报名或可见状态。']
};

function renderPost(post) {
    const row = text('li', '', 'team-admin-record'), head = text('div', '', 'team-admin-identity');
    const identity = text('div'), title = post.title || '未命名召集';
    identity.append(text('h3', title), text('p', post.nickname || '发布人未记录', 'muted'),
        text('span', Object.hasOwn(postLabels, post.state) ? postLabels[post.state] : '状态未确认', post.state === 'open' ? 'pill connected' : 'pill'));
    if (post.pinned) identity.append(' ', text('span', '已置顶', 'pill waiting'));
    head.append(identity);
    const controls = text('div', '', 'actions team-admin-record-actions');
    if (post.ownerRestricted) identity.append(' ', text('span', '发布账号已限制', 'pill failed'));
    const hidden = post.moderationHidden ?? (post.state === 'hidden' && !post.ownerRestricted);
    if (hidden) identity.append(' ', text('span', '管理员已下架', 'pill failed'));
    for (const action of [hidden ? 'restore' : 'hide', post.pinned ? 'unpin' : 'pin']) {
        const [label, hint] = postActions[action];
        const description = post.ownerRestricted && action === 'hide'
            ? '此召集因发布账号受限而不可见。下架后，即使解除账号限制，仍须手动恢复此召集。'
            : hint;
        controls.append(button(label, opener => confirmRecord(opener, {
            record: post, path: 'posts', action, title: `${label}召集：${title}`, label, description
        }), `${label}召集：${title}`));
    }
    row.append(head, labelledData([['报名截止', time(post.closesAt)]]), controls);
    return row;
}

function renderReport(report) {
    const row = text('li', '', 'team-admin-record'), identity = text('div');
    const label = report.label || '举报对象未记录';
    const status = Object.hasOwn(reportLabels, report.status) ? reportLabels[report.status] : '状态未确认';
    identity.append(text('h3', label), text('span', status, report.status === 'pending' ? 'pill waiting' : 'pill'));
    const data = labelledData([
        ['举报对象', report.type === 'post' ? '召集' : report.type === 'application' ? '报名资料' : '类型未确认'],
        ['举报原因', report.reason || '未记录'], ['举报时间', time(report.createdAt)]
    ]);
    if (report.notes) {
        const notes = text('div', '', 'team-admin-notes');
        notes.append(text('dt', '补充说明'), text('dd', report.notes));
        data.append(notes);
    }
    row.append(identity, data);
    if (report.status === 'pending') {
        const menu = text('details', '', 'team-admin-report-actions team-admin-record-actions');
        menu.append(text('summary', '处理举报'));
        const controls = text('div', '', 'actions');
        const actions = [
            ['resolve', '仅标记已处理', '记录已经完成的处理结果。不改变召集或账号状态。'],
            ['dismiss', '驳回', '驳回只结束该条举报，不改变召集或账号状态。']
        ];
        if (report.type === 'post' && report.objectId) actions.push(['hide', '下架并结案',
            '下架被举报的召集，关闭其报名与联系权限，同时将举报标记为已处理。']);
        if (['post', 'application'].includes(report.type) && report.objectId) actions.push(['restrict', '限制账号并结案',
            `限制被举报的${report.type === 'post' ? '召集发布人' : '报名人'}，撤销其广场登录、隐藏其召集及联系方式，并结清其在他人召集中的待确认或已加入关系。此操作同时结案，不影响 QQ 群。`]);
        const summary = [['举报对象', label], ['举报原因', report.reason || '未记录']];
        if (report.notes) summary.push(['补充说明', report.notes]);
        for (const [action, verb, description] of actions) {
            controls.append(button(verb, opener => confirmRecord(opener, {
                record: report, path: 'reports', action, title: `${verb}：${label}`, label: verb, description, summary
            }), `${verb}：${label}`));
        }
        menu.append(controls);
        row.append(menu);
    }
    return row;
}

async function loadList(key, page = lists[key].page, focusId, outcome = '') {
    const run = ++listRead, list = lists[key];
    const message = byId(`${key}Message`), records = byId(`${key}Records`), pager = byId(`${key}Pager`), retry = byId(`${key}Retry`);
    list.page = page;
    records.replaceChildren();
    records.hidden = pager.hidden = retry.hidden = true;
    if (key === 'users') { userChecks.clear(); updateSelection(true); }
    const say = status => { message.textContent = outcome ? `${outcome} ${status}` : status; };
    say(`正在读取${list.label}…`);
    if (focusId !== undefined) message.focus();
    const moveFocus = element => { if (focusId !== undefined && document.activeElement === message) element.focus(); };
    try {
        const result = key === 'users'
            ? await sendJson('/users/query', { ...list.query, page }, 'POST', false)
            : await request(`/${key}?${new URLSearchParams(key === 'posts' ? { q: list.query, page } : { page })}`);
        if (view !== key || run !== listRead) return;
        if (!Array.isArray(result?.items) || !Number.isSafeInteger(result.total) || result.total < 0
            || !Number.isSafeInteger(result.pageSize) || result.pageSize < 1 || !Number.isSafeInteger(result.page) || result.page < 1
            || result.items.some(item => typeof item?.id !== 'string' || !item.id || !Number.isSafeInteger(item.version))) {
            throw new TeamAdminError('服务器返回的列表不完整，请刷新后重试。');
        }
        const pages = Math.max(1, Math.ceil(result.total / result.pageSize));
        if (!result.items.length && page > pages) return loadList(key, pages, focusId, outcome);
        list.page = result.page;
        if (!result.items.length) {
            say(key === 'users' ? '没有符合当前条件的用户。可调整筛选或查看全部。'
                : key === 'posts' && list.query ? '没有匹配的召集。可调整关键词或查看全部。' : `暂无${list.label}。`);
            return;
        }
        const rows = result.items.map(list.render);
        records.replaceChildren(...rows);
        records.hidden = false;
        const focusIndex = result.items.findIndex(item => item.id === focusId);
        if (focusIndex >= 0) {
            const row = rows[focusIndex];
            if (outcome) row.append(text('p', outcome, 'team-admin-record-outcome'));
            row.tabIndex = -1;
            moveFocus(row);
        }
        if (key === 'users') updateSelection();
        say(`共 ${result.total} 条${list.label}。`);
        byId(`${key}Page`).textContent = `第 ${result.page} / ${pages} 页`;
        byId(`${key}Previous`).disabled = result.page <= 1;
        byId(`${key}Next`).disabled = result.page >= pages;
        pager.hidden = pages <= 1;
    } catch (error) {
        if (view !== key || run !== listRead) return;
        say(`无法读取${list.label}：${error.message}`);
        retry.hidden = false;
        moveFocus(retry);
    }
}

async function loadOverview() {
    const run = ++overviewRead;
    const message = byId('overviewMessage'), retry = byId('retryOverview');
    const metrics = { metricRemaining: 'remaining', metricActive: 'active7', metricInactive: 'inactive30', metricNever: 'neverParticipated', metricReports: 'pendingReports' };
    byId('metricCapacity').textContent = '—';
    for (const id of Object.keys(metrics)) byId(id).textContent = '—';
    retry.hidden = true;
    message.textContent = '正在读取账号概况…';
    try {
        const data = await request('/overview');
        if (run !== overviewRead) return;
        if (['used', 'limit', ...Object.values(metrics)].some(key => count(data?.[key]) === '—'))
            throw new TeamAdminError('概况数据不完整，请重试。');
        byId('metricCapacity').textContent = `${data.used} / ${data.limit}`;
        for (const [id, key] of Object.entries(metrics)) byId(id).textContent = data[key];
        message.textContent = '各项活跃统计可重叠；已限制账号仍占注册名额。';
    } catch (error) {
        if (run !== overviewRead) return;
        message.textContent = `无法读取账号概况：${error.message}`;
        retry.hidden = false;
    }
}

function showDialog(state) {
    dialogState = state;
    byId('teamActionTitle').textContent = state.title;
    byId('teamActionDescription').textContent = state.description;
    byId('teamActionDetails').replaceChildren(...(state.details ? [state.details] : []));
    byId('teamActionDetails').hidden = !state.details;
    byId('teamReasonField').hidden = byId('teamReason').disabled = !state.reason;
    byId('teamReason').value = '';
    byId('teamReason').removeAttribute('aria-invalid');
    byId('teamActionError').textContent = '';
    byId('teamActionProgress').textContent = '';
    byId('teamCancelAction').textContent = '取消';
    byId('teamCancelAction').disabled = false;
    const confirm = byId('teamConfirmAction');
    confirm.textContent = state.label;
    confirm.hidden = !state.run;
    confirm.disabled = !state.run;
    confirm.className = state.danger ? 'button team-admin-danger' : 'button primary';
    dialog.showModal();
}

function closeDialog(restoreFocus = true) {
    const state = dialogState;
    dialogState = null;
    dialog.close();
    if (state?.refreshOnClose) {
        void refreshView(state.recordId ?? null);
    } else if (restoreFocus) {
        (state?.opener?.isConnected && !state.opener.disabled ? state.opener : byId(`${view}Message`)).focus();
    }
}

function confirmRecord(opener, { record, path, action, title, label, description, summary }) {
    const operation = path === 'reports' ? 'resolve' : 'state';
    showDialog({ opener, recordId: record.id, title, description, label, reason: true, danger: action === 'hide' || action === 'restrict',
        details: summary ? labelledData(summary) : null,
        run: reason => sendJson(`/${path}/${encodeURIComponent(record.id)}/${operation}`, {
            action, reason, expectedVersion: record.version, requestId: requestId()
        }), success: result => {
            const message = path === 'reports' ? '举报状态已更新。' : `${label}操作已完成。`;
            return count(result?.affected) === '—' ? message : `${message} 本次影响 ${result.affected} 项记录。`;
        } });
}

function accountRows(accounts, skipped) {
    return accounts.map(account => text('li', skipped
        ? `${account.username || '账号未记录'}：${account.reason || '原因未返回'}`
        : account.username || '账号未记录'));
}

async function previewCleanup(opener) {
    updateSelection();
    if (!selected.size || opener.disabled) return;
    const ids = [...selected], days = lists.users.query.days;
    const state = { opener, title: '清理账号预览', description: `正在核对本页所选的 ${ids.length} 个账号，尚未清理任何数据。`, label: '确认清理', danger: true };
    showDialog(state);
    byId('teamActionProgress').textContent = '正在生成预览…';
    try {
        const result = await sendJson('/cleanup/preview', { ids, days }, 'POST', false);
        if (dialogState !== state) return;
        if (typeof result?.id !== 'string' || !Array.isArray(result.eligible) || !Array.isArray(result.skipped) || count(result.used) === '—' || count(result.limit) === '—')
            throw new TeamAdminError('预览数据不完整，请重新预览。');
        const { eligible, skipped, used, limit } = result;
        const details = byId('teamActionDetails');
        byId('teamActionDescription').textContent = `清理仅处理所选且超过 ${days} 天未活跃的合格账号，确认时会再次检查。`;
        const projected = count(result.projectedUsed) === '—' ? used - eligible.length : result.projectedUsed;
        details.append(text('p', `当前占用 ${used} / ${limit}；如全部通过复核，预计占用 ${projected} / ${limit}。`));
        if (result.asOf) {
            const baseline = text('p', '核对时间：', 'muted');
            baseline.append(time(result.asOf), '（北京时间）');
            details.append(baseline);
        }
        const expires = text('p', '本次预览有效至：', 'muted');
        expires.append(time(result.expiresAt, '未能读取有效时间'), '（北京时间）');
        details.append(expires);
        for (const [heading, accounts, skippedGroup] of [['可清理', eligible, false], ['预览时跳过', skipped, true]]) {
            const group = text('section'), list = text('ul', '', 'team-admin-account-list');
            group.append(text('h3', `${heading} ${accounts.length} 个账号`));
            if (accounts.length) { list.append(...accountRows(accounts, skippedGroup)); group.append(list); }
            details.append(group);
        }
        if (eligible.length) {
            details.append(text('p', '清理将撤销广场登录并移除账号、名片、私密联系方式和已终结的个人内容，无法恢复。清理只释放注册名额，原邮箱不能再次注册。控制房间和 QQ 群不受影响。', 'notice'));
            let cleanupRequestId;
            state.run = () => sendJson('/cleanup/confirm', { id: result.id, requestId: cleanupRequestId ??= requestId() });
            state.receipt = () => request('/cleanup/receipt?' + new URLSearchParams({ id: result.id, requestId: cleanupRequestId }));
            state.success = renderCleanupResult;
            state.cleanup = true;
            byId('teamConfirmAction').hidden = byId('teamConfirmAction').disabled = false;
        } else {
            details.append(text('p', '没有可清理的账号。请查看跳过原因后返回。', 'muted'));
            byId('teamCancelAction').textContent = '关闭';
        }
        details.hidden = false;
        byId('teamActionProgress').textContent = `预览完成：可清理 ${eligible.length} 个，跳过 ${skipped.length} 个。`;
        // Read the criteria and list from the top instead of leaving focus at the end of a long preview.
        if (document.activeElement === byId('teamCancelAction')) byId('teamActionTitle').focus();
    } catch (error) {
        if (dialogState !== state) return;
        byId('teamActionProgress').textContent = '';
        byId('teamActionError').textContent = `预览失败：${error.message} 关闭后可重新预览。`;
    }
}

function renderCleanupResult(result) {
    const removed = Array.isArray(result?.removed) ? result.removed.length : count(result?.removed);
    if (removed === '—' || !Array.isArray(result.skipped) || count(result.used) === '—' || count(result.limit) === '—')
        throw new TeamAdminError('服务器未返回完整的清理结果。', 0, '', '', true);
    const summary = `实际清理 ${removed} 个账号，跳过 ${result.skipped.length} 个；当前占用 ${result.used} / ${result.limit}，剩余注册名额 ${Math.max(0, result.limit - result.used)}。`;
    byId('cleanupResultSummary').textContent = summary;
    byId('cleanupResultSkipped').replaceChildren(...accountRows(result.skipped, true));
    byId('cleanupResult').hidden = false;
    return '';
}

async function submitAction(event) {
    event.preventDefault();
    const state = dialogState;
    const confirm = byId('teamConfirmAction'), cancel = byId('teamCancelAction'), reasonInput = byId('teamReason');
    if (!state?.run || state.busy || confirm.disabled) return;
    const reason = state.reason ? reasonInput.value.trim() : '';
    const errorRegion = byId('teamActionError'), progress = byId('teamActionProgress');
    if (state.reason && !reason) {
        errorRegion.textContent = '请填写处理原因。';
        reasonInput.setAttribute('aria-invalid', 'true');
        reasonInput.focus();
        return;
    }
    errorRegion.textContent = '';
    state.busy = confirm.disabled = cancel.disabled = reasonInput.disabled = true;
    progress.textContent = state.cleanup ? '正在复核并清理账号…请勿重复提交。' : '正在提交…';
    progress.focus();
    try {
        const message = state.success(await state.run(reason));
        closeDialog(false);
        if (state.cleanup) byId('cleanupResultTitle').focus();
        void refreshView(state.recordId, message);
    } catch (error) {
        if (error.uncertain && state.receipt) {
            try {
                state.success(await state.receipt());  // A read only: never repeat an uncertain cleanup.
                closeDialog(false);
                byId('cleanupResultTitle').focus();
                void refreshView();
                return;
            } catch { /* No confirmed receipt: keep the existing refresh/re-preview path. */ }
        }
        const outdated = error.status === 409 || error.status === 404 || error.status === 410 || error.code === 'PREVIEW_EXPIRED';
        state.refreshOnClose = outdated || error.uncertain;
        errorRegion.textContent = error.uncertain
            ? `${error.message} 结果尚未确认，请先刷新核对，不会自动重试。`
            : `${error.message}${outdated ? (state.cleanup ? ' 请刷新列表并重新预览。' : ' 请刷新列表并重新核对。') : ''}`;
        if (state.refreshOnClose) cancel.textContent = '关闭并刷新';
        reasonInput.disabled = !state.reason || state.refreshOnClose;
        confirm.disabled = state.refreshOnClose || error.status === 401;
        cancel.disabled = false;
        if (error.field === 'reason' && !reasonInput.disabled) {
            reasonInput.setAttribute('aria-invalid', 'true');
            reasonInput.focus();
        } else cancel.focus();
    } finally {
        state.busy = false;
        progress.textContent = '';
    }
}

function settingsValues() {
    return { registerOpen: byId('registerOpen').checked, limit: byId('limit').valueAsNumber,
        activePostsLimit: byId('activePostsLimit').valueAsNumber, announcement: byId('announcement').value.trim() };
}

function validSettings(data) {
    return typeof data?.registerOpen === 'boolean' && Number.isSafeInteger(data.limit) && data.limit > 0
        && Number.isSafeInteger(data.activePostsLimit) && data.activePostsLimit > 0
        && typeof data.announcement === 'string' && Number.isSafeInteger(data.version);
}

function settingsDirty() {
    const values = settingsValues();
    return settingsSnapshot && settingsKeys.some(key => settingsSnapshot[key] !== values[key]);
}

function updateSettingsControls() {
    byId('settingsFields').disabled = settingsBusy;
    byId('saveTeamSettings').disabled = settingsBusy || settingsStale || !settingsDirty();
    const discard = byId('discardTeamSettings');
    discard.hidden = !settingsStale && !settingsDirty();
    discard.textContent = settingsDirty() ? '放弃修改并重新读取' : '重新读取设置';
    discard.disabled = settingsBusy;
    byId('refreshTeamAdmin').disabled = view === 'settings' && settingsBusy;
}

function fillSettings(data) {
    settingsSnapshot = data;
    settingsStale = false;
    byId('registerOpen').checked = data.registerOpen;
    for (const key of settingsKeys.slice(1)) byId(key).value = data[key];
    byId('teamSettingsForm').hidden = false;
}

function settingsMessage(message, field) {
    const fieldsWithErrors = settingsKeys.slice(1);
    const hasField = fieldsWithErrors.includes(field);
    byId('settingsMessage').textContent = hasField ? '未保存设置，请修正所标记的字段。' : message;
    for (const key of fieldsWithErrors) {
        const input = byId(key), errorId = key + 'Error', error = byId(errorId);
        const hint = key === 'announcement' ? 'announcementHint' : '';
        const invalid = key === field;
        error.textContent = invalid ? message : '';
        const description = [hint, invalid ? errorId : ''].filter(Boolean).join(' ');
        if (description) input.setAttribute('aria-describedby', description);
        else input.removeAttribute('aria-describedby');
        if (invalid) {
            input.setAttribute('aria-invalid', 'true');
            if (view === 'settings') input.focus();
        } else input.removeAttribute('aria-invalid');
    }
}

async function loadSettings(discard = false, afterSave = false) {
    if (settingsBusy) return;
    if (settingsDirty() && !discard) {
        settingsMessage('有未保存的修改。可继续编辑，或选择放弃修改并重新读取。');
        return;
    }
    settingsBusy = true;
    updateSettingsControls();
    byId('settingsRetry').hidden = true;
    settingsMessage(afterSave ? '已保存，正在读取生效设置…' : '正在读取设置…');
    try {
        const data = await request('/settings');
        if (!validSettings(data)) throw new TeamAdminError('设置数据不完整，请重试。');
        fillSettings(data);
        settingsMessage(afterSave ? '广场设置已保存。' : '修改后需保存才会生效。');
    } catch (error) {
        settingsMessage(`${afterSave ? '保存已完成，但' : ''}无法读取设置：${error.message}`);
        if (settingsSnapshot) settingsStale = true;
        else byId('settingsRetry').hidden = false;
    } finally {
        settingsBusy = false;
        updateSettingsControls();
    }
}

async function saveSettings(event) {
    event.preventDefault();
    if (!settingsSnapshot || settingsBusy || settingsStale || !settingsDirty()) return;
    const values = settingsValues();
    settingsMessage('正在保存设置…');
    settingsBusy = true;
    updateSettingsControls();
    byId('settingsMessage').focus();
    try {
        const result = await sendJson('/settings', { ...values, expectedVersion: settingsSnapshot.version }, 'PUT');
        if (validSettings(result)) {
            fillSettings(result);
            settingsMessage('广场设置已保存。');
        } else {
            // Read back when a successful response does not carry a versioned settings record.
            settingsSnapshot = null;
            settingsBusy = false;
            await loadSettings(true, true);
        }
    } catch (error) {
        settingsStale = error.status === 409 || error.uncertain;
        settingsBusy = false;
        updateSettingsControls();
        settingsMessage(error.uncertain ? `${error.message} 保存结果尚未确认；请先重新读取服务器设置。`
            : `${error.message}${settingsStale ? ' 输入保留。请核对后重新读取设置。' : ''}`, error.field);
    } finally {
        settingsBusy = false;
        updateSettingsControls();
    }
}

function refreshView(focusId, outcome) {
    if (view === 'settings') return loadSettings();
    if (view === 'users') void loadOverview();
    return loadList(view, lists[view].page, focusId, outcome);
}

function changeView(next) {
    if (view === next) return;
    view = next;
    for (const key of views) {
        byId(`${key}Tab`).setAttribute('aria-pressed', String(key === view));
        byId(`${key}Panel`).hidden = key !== view;
    }
    updateSettingsControls();
    if (view === 'settings' && settingsSnapshot && (settingsDirty() || settingsStale)) return;
    void refreshView();
}

for (const key of views) byId(`${key}Tab`).addEventListener('click', () => changeView(key));
for (const key of Object.keys(lists)) {
    for (const [suffix, delta] of [['Previous', -1], ['Next', 1]]) {
        byId(key + suffix).addEventListener('click', () => void loadList(key, lists[key].page + delta, null));
    }
    byId(`${key}Retry`).addEventListener('click', () => void loadList(key, lists[key].page, null));
}
byId('refreshTeamAdmin').addEventListener('click', () => void refreshView());
byId('retryOverview').addEventListener('click', () => {
    byId('overviewMessage').focus();
    void loadOverview();
});
byId('usersFilters').addEventListener('input', () => updateSelection());
byId('usersDaysPreset').addEventListener('change', () => {
    const custom = byId('usersDaysPreset').value === 'custom';
    byId('customDaysField').hidden = byId('usersDays').disabled = !custom;
    if (custom) byId('usersDays').focus();
});
byId('usersFilters').addEventListener('submit', event => {
    event.preventDefault();
    lists.users.query = usersQuery();
    void loadList('users', 1);
});
byId('resetUsers').addEventListener('click', () => {
    byId('usersFilters').reset();
    byId('usersMode').value = 'all';
    byId('customDaysField').hidden = byId('usersDays').disabled = true;
    lists.users.query = usersQuery();
    void loadList('users', 1);
});
byId('clearUsersSelection').addEventListener('click', () => {
    const current = userChecks.values().next().value?.check;
    updateSelection(true);
    current?.focus();
});
byId('previewCleanup').addEventListener('click', event => void previewCleanup(event.currentTarget));
byId('postsFilters').addEventListener('submit', event => {
    event.preventDefault();
    lists.posts.query = byId('postsQuery').value.trim();
    void loadList('posts', 1);
});
byId('resetPosts').addEventListener('click', () => {
    byId('postsQuery').value = lists.posts.query = '';
    void loadList('posts', 1);
});
for (const [id, discard] of [['settingsRetry', false], ['discardTeamSettings', true]]) {
    byId(id).addEventListener('click', () => {
        byId('settingsMessage').focus();
        void loadSettings(discard);
    });
}
byId('teamSettingsForm').addEventListener('input', event => {
    if (event.target.hasAttribute('aria-invalid')) settingsMessage('修改后需保存才会生效。');
    updateSettingsControls();
});
byId('teamSettingsForm').addEventListener('submit', saveSettings);
byId('teamReason').addEventListener('input', event => {
    if (!event.target.hasAttribute('aria-invalid')) return;
    event.target.removeAttribute('aria-invalid');
    byId('teamActionError').textContent = '';
});
byId('teamActionForm').addEventListener('submit', submitAction);
byId('teamCancelAction').addEventListener('click', () => { if (!dialogState?.busy) closeDialog(); });
dialog.addEventListener('cancel', event => {
    event.preventDefault();
    if (!dialogState?.busy) closeDialog();
});
window.addEventListener('pageshow', event => { if (event.persisted) location.reload(); });

lists.users.query = usersQuery();
void refreshView();
