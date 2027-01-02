const API = '/api/team';
const HALL = '/team';
const DAYS = ['周一', '周二', '周三', '周四', '周五', '周六', '周日'];
const POST_STATES = {
    open: ['招募中', 'online', '可以报名。'],
    full: ['已满员', 'unknown', '本队已满员，暂不接受新报名。'],
    paused: ['已暂停', 'unknown', '队长已暂停招募，当前不接受新报名。'],
    expired: ['已截止', 'not-ready', '报名时间已截止。'],
    ended: ['已结束', 'not-ready', '队长已结束这次召集。'],
    hidden: ['暂不可见', 'not-ready', '该召集目前不可查看。'],
};
const APPLICATION_STATES = {
    pending: ['待确认', 'unknown', '等待队长确认；待确认不占用名额。'],
    joined: ['已加入', 'online', '请查看本队联系方式，自行联系队长；广场不会自动加群。'],
    withdrawn: ['已撤回', 'not-ready', '你已撤回这次报名。'],
    declined: ['已婉拒', 'not-ready', '这次报名未获队长同意。'],
    left: ['已退出', 'not-ready', '你已退出队伍，双方不再能查看这次联系信息。'],
    removed: ['已移除', 'not-ready', '队长已移除你，联系权限已收回。'],
    notSelected: ['已满未入选', 'not-ready', '名额已满。如果队伍重新招募，你可以主动再次报名。'],
    closed: ['已关闭', 'not-ready', '这次报名已经关闭。'],
};
const TYPES = [['short', '临时组队'], ['long', '长期组队']];
const REASONS = ['广告', '虚假召集', '骚扰', '交易诈骗', '隐私', '其他'];
const FILTERS = ['q', 'task', 'region', 'type', 'slot', 'character'];
const ID = /^[a-zA-Z0-9_-]{1,128}$/;
const WEEK_PRESETS = [
    ['每天', [1, 2, 3, 4, 5, 6, 7]], ['工作日', [1, 2, 3, 4, 5]], ['周末', [6, 7]],
];
const shanghaiDisplay = new Intl.DateTimeFormat('zh-CN', {
    timeZone: 'Asia/Shanghai', year: 'numeric', month: '2-digit', day: '2-digit',
    hour: '2-digit', minute: '2-digit', hourCycle: 'h23',
});
const shanghaiInput = new Intl.DateTimeFormat('en-CA', {
    timeZone: 'Asia/Shanghai', year: 'numeric', month: '2-digit', day: '2-digit',
    hour: '2-digit', minute: '2-digit', hourCycle: 'h23',
});

function routeFor(path) {
    const clean = path.replace(/\/$/, '');
    if (clean === HALL) return { kind: 'hall' };
    const post = /^\/team\/post\/([a-zA-Z0-9_-]{1,128})(\/edit)?$/.exec(clean);
    if (post) return { kind: post[2] ? 'edit' : 'post', id: post[1] };
    const simple = /^\/team\/(new|mine|me|guide|login|register)$/.exec(clean);
    return simple ? { kind: simple[1] } : { kind: 'missing' };
}

export function safeTeamTarget(target) {
    if (typeof target !== 'string' || !target.startsWith('/team') || target.includes('\\') || target.length > 1600) return HALL;
    let url;
    try { url = new URL(target, 'https://team.invalid'); } catch { return HALL; }
    if (url.origin !== 'https://team.invalid') return HALL;
    const route = routeFor(url.pathname);
    const query = new URLSearchParams();
    if (route.kind === 'hall') {
        for (const key of [...FILTERS, 'open', 'match', 'page']) {
            if (url.searchParams.has(key)) query.set(key, url.searchParams.get(key).slice(0, 120));
        }
    } else if (route.kind === 'post' && ['apply', 'report'].includes(url.searchParams.get('action'))) {
        query.set('action', url.searchParams.get('action'));
    } else if (route.kind === 'mine' && url.searchParams.get('view') === 'applications') {
        query.set('view', 'applications');
    } else if (route.kind === 'new' && ID.test(url.searchParams.get('copy') ?? '')) {
        query.set('copy', url.searchParams.get('copy'));
    } else if (['missing', 'login', 'register'].includes(route.kind)) {
        return HALL;
    }
    return url.pathname.replace(/\/$/, '') + (query.size ? `?${query}` : '');
}

export function lobbyFilters(query) {
    const filters = new URLSearchParams();
    for (const key of FILTERS) {
        const value = query.get(key)?.trim();
        if (value && (key !== 'type' || TYPES.some(([type]) => value === type))) filters.set(key, value.slice(0, 100));
    }
    if (query.get('match') === 'true') filters.set('match', 'true');
    if (query.get('open') === 'false') filters.set('open', 'false');
    if (filters.has('slot') && !/^(?:[01]\d|2[0-3]):[0-5]\d$/.test(filters.get('slot'))) filters.delete('slot');
    const page = Number(query.get('page'));
    if (Number.isInteger(page) && page > 1 && page <= 2147483647) filters.set('page', String(page));
    return filters;
}

export function isoBeijing(local) {
    if (!/^\d{4}-\d{2}-\d{2}T(?:[01]\d|2[0-3]):[0-5]\d$/.test(local)) return null;
    const instant = `${local}:00+08:00`;
    return beijingInputValue(instant) === local ? instant : null;
}

export function beijingInputValue(value) {
    if (value == null || value === '') return '';
    const timestamp = new Date(value);
    if (!Number.isFinite(timestamp.getTime())) return '';
    const parts = Object.fromEntries(shanghaiInput.formatToParts(timestamp).map(part => [part.type, part.value]));
    return `${parts.year}-${parts.month}-${parts.day}T${parts.hour}:${parts.minute}`;
}

function beijingDate(value) {
    const time = value ? Date.parse(value) : NaN;
    return Number.isFinite(time) ? shanghaiDisplay.format(time) : '未指定';
}

function timeGroups(times) {
    const groups = new Map();
    for (const { day, start, end, nextDay } of times ?? []) {
        if (!DAYS[day - 1]) continue;
        const key = `${start}/${end}/${!!nextDay}`;
        if (!groups.has(key)) groups.set(key, { start, end, nextDay: !!nextDay, days: new Set() });
        groups.get(key).days.add(day);
    }
    return [...groups.values()];
}

export function summarizeTimes(times, flexible) {
    const summaries = timeGroups(times).map(({ days, start, end, nextDay }) => {
        const preset = WEEK_PRESETS.find(([, pattern]) => pattern.length === days.size && pattern.every(day => days.has(day)));
        const label = preset?.[0] ?? DAYS.filter((_, i) => days.has(i + 1)).join('、');
        return `${label} ${start}–${nextDay ? '次日 ' : ''}${end}`;
    });
    if (flexible || !summaries.length) summaries.push('时间可协商');
    return summaries;
}

function schedule(post) {
    if (post.type === 'short') return [`${beijingDate(post.startsAt)} 开组`, `${beijingDate(post.endsAt)} 结束`];
    return summarizeTimes(post.times, post.flexible);
}

export function canApply(post, application) {
    return post.state === 'open' && (!application || ['withdrawn', 'left', 'notSelected'].includes(application.status));
}

export function shareSummary(post, origin, options) {
    if (!ID.test(String(post.id))) return '';
    const tags = [options.regions.includes(post.region) ? post.region : '', ...(post.tasks ?? []).filter(task => options.tasks.includes(task))].filter(Boolean);
    return [`NexusBGI 组队广场 · ${post.type === 'short' ? '临时组队' : '长期组队'}`,
        tags.length ? tags.join(' · ') : '',
        `状态：${POST_STATES[post.state]?.[0] ?? '请查看详情'}`, `${origin}${postPath(post.id)}`].filter(Boolean).join('\n');
}

class RequestError extends Error {
    constructor(message, { status = 0, code, field, currentVersion, uncertain = false } = {}) {
        super(message);
        Object.assign(this, { status, code, field, currentVersion, uncertain });
    }
}

async function request(path, { method = 'GET', body, token, signal } = {}) {
    const write = method !== 'GET';
    const timer = new AbortController();
    const abort = () => timer.abort();
    if (signal?.aborted) abort();
    signal?.addEventListener('abort', abort, { once: true });
    const deadline = setTimeout(abort, 15000);
    let response;
    let text;
    try {
        response = await fetch(`${API}${path}`, {
            method, credentials: 'same-origin', cache: 'no-store', redirect: 'error', signal: timer.signal,
            headers: write ? { 'Content-Type': 'application/json', 'X-CSRF-Token': token } : { Accept: 'application/json' },
            body: write ? JSON.stringify(body) : undefined,
        });
        text = await response.text();
    } catch {
        throw new RequestError('无法连接组队广场，请检查网络后重试。', { uncertain: write });
    } finally {
        clearTimeout(deadline);
        signal?.removeEventListener('abort', abort);
    }
    let data = null;
    if (text) {
        try { data = JSON.parse(text); } catch { /* A gateway may return a non-JSON error. */ }
    }
    if (!response.ok) {
        const message = typeof data?.message === 'string' && data.message ? data.message :
            response.status === 401 ? '请登录组队广场后再继续。' :
            response.status === 429 ? '操作过于频繁，请稍后再试。' : '未能完成操作，请稍后再试。';
        throw new RequestError(message, {
            status: response.status, code: data?.code, field: data?.field, currentVersion: data?.currentVersion,
            uncertain: write && (response.status === 408 || response.status >= 500),
        });
    }
    if (text && !data) throw new RequestError('服务器未返回有效的组队广场数据。', { uncertain: write });
    return data;
}

export async function writeTeam(path, body, method = 'POST', signal, verifyIdentity) {
    const csrf = await request('/csrf', { signal });
    if (!csrf?.token) throw new RequestError('无法获取操作凭证，请重试。');
    if (verifyIdentity) await verifyIdentity();
    return request(path, { method, body, token: csrf.token, signal });
}

const sameId = (a, b) => a != null && b != null && String(a) === String(b);
const postPath = id => `${HALL}/post/${encodeURIComponent(id)}`;
const postApi = id => `/posts/${encodeURIComponent(id)}`;
const appApi = id => `/applications/${encodeURIComponent(id)}`;
const typeLabel = type => TYPES.find(([value]) => value === type)?.[1] ?? '组队';
const safeList = value => Array.isArray(value) ? value : [];
let elId = 0;

function node(tag, attrs = {}, ...children) {
    const element = document.createElement(tag);
    for (const child of children.flat(Infinity)) {
        if (child != null && child !== false) element.append(child instanceof Node ? child : String(child));
    }
    for (const [name, value] of Object.entries(attrs)) {
        if (value == null || value === false) continue;
        if (['value', 'checked'].includes(name)) element[name] = value;
        else element.setAttribute(name, value === true ? '' : String(value));
    }
    return element;
}

function button(label, onClick, className = 'btn btn-secondary', props = {}) {
    const element = node('button', { type: 'button', class: className, ...props }, label);
    if (onClick) element.addEventListener('click', onClick);
    return element;
}
const link = (label, href, className = 'team-text-link', props = {}) => node('a', { href, class: className, ...props }, label);
const actions = (...items) => node('div', { class: 'team-actions' }, items);
const hint = text => node('p', { class: 'team-hint' }, text);
const prose = text => node('p', { class: 'team-prose' }, text);
const panel = (...items) => node('section', { class: 'panel' }, items);
const heading = (title, description = '', tools = null) => node('div', { class: 'team-title-row' },
    node('div', { class: 'team-heading' }, node('h1', { tabindex: '-1' }, title), description && node('p', { class: 'muted' }, description)), tools);

function stateBadge(state, labels = POST_STATES) {
    const [label, tone] = labels[state] ?? ['状态待核对', 'not-ready'];
    return node('span', { class: 'team-state' }, node('span', { class: `presence presence-${tone}` },
        node('span', { class: 'presence-dot', 'aria-hidden': 'true' }), label));
}

function tags(labels) {
    return node('div', { class: 'team-tags' }, labels.map(label => node('span', { class: 'team-tag' }, label)));
}

function facts(rows) {
    return node('dl', { class: 'team-facts' }, rows.filter(row => row[1] != null).map(([label, value]) =>
        node('div', { class: 'team-fact' }, node('dt', {}, label), node('dd', {}, value))));
}

function statusPanel(title, message, controls, error = false) {
    return node('section', { class: `panel team-section-empty${error ? ' team-error-panel' : ''}`, role: error ? 'alert' : null },
        node('h2', {}, title), message && node('p', {}, message), controls);
}

function loading(text) {
    return node('p', { class: 'panel team-section-empty', role: 'status' }, text);
}

function authPath(target, action = 'login') {
    const back = safeTeamTarget(target);
    return `/team/${action}?${new URLSearchParams({ return: back })}`;
}

function currentHref() { return `${location.pathname}${location.search}`; }
function errorText(error) { return error instanceof RequestError ? error.message : '暂时无法完成此操作，请重试。'; }

function announce(text, error = false) {
    app.status.textContent = text;
    app.notice.textContent = text;
    app.notice.hidden = !text;
    app.notice.classList.toggle('team-error', error);
}

function active(ctx) { return app.ctx === ctx && !ctx.signal.aborted; }

function setUnread(value) {
    const count = Number(value);
    app.unread.hidden = !app.ctx?.user || !(count > 0);
    app.unread.textContent = count > 0 ? `${count} 未读` : '';
}

function accountBar(ctx) {
    app.account.replaceChildren();
    if (!ctx.options?.enabled) return;
    if (ctx.sessionError) {
        app.account.append(button('重试登录状态', () => refresh(), 'btn btn-secondary'));
        return;
    }
    if (ctx.user) {
        app.account.append(node('span', { class: 'team-account-name' }, ctx.user.nickname || '已登录'),
            button('退出', () => {
                confirmAction(ctx, '退出组队广场？', '只退出本浏览器的广场账号，不影响控制房间和管理后台。', '确认退出', async () => {
                    await writeAsMember(ctx, '/logout', {});
                    if (active(ctx)) go([ 'hall', 'guide', 'post' ].includes(ctx.route.kind) ? safeTeamTarget(ctx.href) : HALL,
                        { replace: true, force: true, notice: '已退出组队广场。' });
                });
            }));
    } else if (!['login', 'register'].includes(ctx.route.kind)) {
        app.account.append(link('登录', authPath(ctx.href), 'btn btn-secondary'));
        if (ctx.options.registerOpen && !ctx.options.registrationFull) app.account.append(link('注册', authPath(ctx.href, 'register'), 'btn btn-secondary'));
    }
}

function recordActivity(ctx) {
    if (!ctx.user || document.hidden || !['hall', 'post', 'mine', 'me', 'guide'].includes(ctx.route.kind)) return;
    const now = Date.now();
    if (sameId(app.activityUser, ctx.user.id) && now - app.activityTime < 60000) return;
    const kind = ({ post: 'detail', me: 'profile' })[ctx.route.kind] ?? (ctx.route.kind === 'hall' && ctx.url.search ? 'search' : 'open');
    void writeTeam('/activity', { kind }, 'POST', ctx.signal).then(() => {
        if (sameId(app.ctx?.user?.id, ctx.user.id)) {
            app.activityUser = ctx.user.id;
            app.activityTime = Math.max(now, app.activityTime || 0);
        }
    }).catch(() => {});
}

async function openRoute({ focus = false, scroll = null, notice = '', activity = false } = {}) {
    app.ctx?.controller.abort();
    app.dialog?.close(true);
    app.drafts.clear();
    app.account.replaceChildren();
    setUnread(0);
    announce(notice);
    const controller = new AbortController();
    const url = new URL(location.href);
    const ctx = { controller, signal: controller.signal, url, route: routeFor(url.pathname), href: currentHref() };
    app.ctx = ctx;
    app.main.hidden = false;
    app.account.hidden = false;
    app.main.setAttribute('aria-busy', 'true');
    app.main.replaceChildren(loading('正在读取组队广场…'));
    const navPath = ({ mine: '/team/mine', me: '/team/me', guide: '/team/guide' })[ctx.route.kind] || HALL;
    for (const a of app.nav.querySelectorAll('a')) {
        if (a.getAttribute('href') === navPath) a.setAttribute('aria-current', ctx.route.kind === 'post' || ctx.route.kind === 'edit' ? 'location' : 'page');
        else a.removeAttribute('aria-current');
    }
    try {
        const [config, session] = await Promise.allSettled([request('/public', ctx), request('/session', ctx)]);
        if (!active(ctx)) return;
        if (config.status === 'rejected') throw config.reason;
        if (!config.value || typeof config.value.enabled !== 'boolean') throw new RequestError('未能读取广场设置。');
        ctx.options = { ...config.value, tasks: safeList(config.value.tasks), regions: safeList(config.value.regions) };
        ctx.sessionError = session.status !== 'fulfilled' || !session.value || !Object.hasOwn(session.value, 'user');
        ctx.user = ctx.sessionError ? null : session.value.user;
        accountBar(ctx);
        if (!ctx.options.enabled) {
            app.main.replaceChildren(heading('组队广场暂不可用'), statusPanel('广场未开放', '请稍后重新打开。', button('重试', () => refresh())));
        } else if (['new', 'edit', 'me', 'mine'].includes(ctx.route.kind) && ctx.sessionError) {
            throw new RequestError('未能核对广场登录状态，请重试。');
        } else if (['new', 'edit', 'me', 'mine'].includes(ctx.route.kind) && !ctx.user) {
            go(authPath(ctx.href), { replace: true, force: true });
        } else {
            const render = { hall: renderHall, post: renderPost, new: renderPostForm, edit: renderPostForm,
                me: renderProfile, mine: renderMine, login: renderAuth, register: renderAuth, guide: renderGuide }[ctx.route.kind];
            if (render) await render(ctx);
            else app.main.replaceChildren(heading('找不到这个页面'), statusPanel('页面不存在', '', link('返回招募大厅', HALL, 'btn btn-secondary')));
            if (active(ctx) && activity) recordActivity(ctx);
            if (active(ctx) && ctx.user && !['mine', 'post', 'login', 'register'].includes(ctx.route.kind)) {
                void request('/mine', ctx).then(data => { if (active(ctx)) setUnread(data?.unread); }).catch(() => {});
            }
        }
    } catch (error) {
        if (!active(ctx)) return;
        if (handleSession(ctx, error)) return;
        const unavailablePost = error.status === 404 && ['post', 'edit'].includes(ctx.route.kind);
        app.main.replaceChildren(heading(unavailablePost ? '召集暂不可见' : '暂时无法加载'), statusPanel(
            unavailablePost ? '该召集可能已下架或不存在' : '没有读取到页面数据',
            unavailablePost ? '如需查看或退出自己的队伍，请前往我的组队。' : errorText(error),
            actions(unavailablePost ? link('我的组队', '/team/mine', 'btn btn-secondary') : button('重试', () => refresh()),
                link('返回招募大厅', app.hall, 'btn btn-secondary')), !unavailablePost));
    } finally {
        if (active(ctx)) {
            app.main.removeAttribute('aria-busy');
            const target = (typeof focus === 'string' ? document.getElementById(focus) : null) ?? app.main.querySelector('h1') ?? app.main;
            if (focus) target.focus({ preventScroll: true });
            if (scroll != null) window.scrollTo(0, scroll);
            else if (typeof focus === 'string') target.scrollIntoView({ block: 'nearest' });
        }
    }
}

function handleSession(ctx, error) {
    if (!active(ctx) || !ctx.user) return false;
    if (error.code === 'SESSION_CHANGED') {
        go(ctx.href, { force: true, replace: true, notice: '广场登录状态已变化，请核对当前账号后继续。' });
        return true;
    }
    if (error.status !== 401 || error.code === 'LOGIN_FAILED') return false;
    go(authPath(ctx.href), { force: true, replace: true, notice: '广场登录已失效，请重新登录后核对操作结果。' });
    return true;
}

async function checkIdentity(ctx) {
    const session = await request('/session', ctx);
    if (!session?.user) throw new RequestError('广场登录已失效。', { status: 401 });
    if (!sameId(session.user.id, ctx.user?.id)) throw new RequestError('广场登录账号已变化。', { code: 'SESSION_CHANGED' });
}

async function writeAsMember(ctx, path, body, method = 'POST') {
    await checkIdentity(ctx);
    return writeTeam(path, body, method, ctx.signal, () => checkIdentity(ctx));
}

function restoreState() {
    const state = history.state;
    app.hall = routeFor(location.pathname).kind === 'hall' ? safeTeamTarget(currentHref()) : safeTeamTarget(state?.teamHall);
    app.index = Number.isInteger(state?.teamIndex) ? state.teamIndex : 0;
}

function refresh(notice = '', focus = false) {
    if (!leaveAllowed()) return;
    void openRoute({ notice, focus, scroll: scrollY });
}

function go(href, { replace = false, force = false, focus = true, notice = '', scroll = null } = {}) {
    if (!force && !leaveAllowed()) return;
    const target = new URL(href, location.origin);
    if (target.origin !== location.origin || routeFor(target.pathname).kind === 'missing') return;
    const from = { teamIndex: app.index, teamHall: app.hall, teamScroll: scrollY };
    history.replaceState(from, '');
    const to = routeFor(target.pathname).kind === 'hall' ? safeTeamTarget(target.pathname + target.search) : app.hall;
    const returning = target.pathname + target.search === app.hall && app.ctx?.route.kind !== 'hall';
    const next = { teamIndex: app.index + (replace ? 0 : 1), teamHall: to,
        teamScroll: scroll ?? (returning ? app.hallScroll : 0) };
    if (app.ctx?.route.kind === 'hall') app.hallScroll = scrollY;
    if (replace) history.replaceState(next, '', href);
    else history.pushState(next, '', href);
    restoreState();
    void openRoute({ focus, notice, scroll: typeof focus === 'string' && scroll == null ? null : next.teamScroll, activity: true });
}

function inputSnapshot(form) {
    return Array.from(form.querySelectorAll('input,textarea,select')).map(control => {
        if (control.hasAttribute('data-team-secret')) return Boolean(control.value);
        if (control.type === 'checkbox' || control.type === 'radio') return control.checked;
        return control.value;
    });
}

function hasDraft(form = null) {
    return [...app.drafts].some(([draft, { snapshot, initial }]) => draft.isConnected && (!form || draft === form) && JSON.stringify(snapshot()) !== initial);
}

function leaveAllowed(form = null) {
    if (app.busy) return false;
    return !hasDraft(form) || window.confirm('尚有修改未保存，离开后会丢失本次修改。确定离开吗？');
}

function setup() {
    app.main = document.getElementById('team-main');
    app.account = document.getElementById('team-account');
    app.status = document.getElementById('team-live');
    app.notice = document.getElementById('team-notice');
    app.nav = document.getElementById('team-nav');
    app.unread = document.getElementById('team-unread');
    restoreState();
    history.replaceState({ ...history.state, teamIndex: app.index, teamHall: app.hall }, '');
    document.addEventListener('click', event => {
        const a = event.target.closest?.('a[href]');
        if (!a || event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey || a.target || a.hasAttribute('download')) return;
        if (a.getAttribute('href').startsWith('#') || a.origin !== location.origin || routeFor(a.pathname).kind === 'missing') return;
        event.preventDefault();
        go(a.pathname + a.search);
    });
    window.addEventListener('popstate', event => {
        if (app.reverting) { app.reverting = false; return; }
        const index = event.state?.teamIndex;
        if (Number.isInteger(index) && index !== app.index && !leaveAllowed()) {
            app.reverting = true;
            history.go(app.index - index);
            return;
        }
        restoreState();
        void openRoute({ focus: true, scroll: event.state?.teamScroll ?? 0 });
    });
    window.addEventListener('beforeunload', event => {
        if (!hasDraft() && !app.busy) return;
        event.preventDefault();
        event.returnValue = '';
    });
    window.addEventListener('pagehide', () => {
        app.hiddenScroll = scrollY;
        clearContacts();
        if (!app.ctx?.user) return;
        app.dialog?.close(true);
        app.main.hidden = true;
        app.account.hidden = true;
    });
    window.addEventListener('pageshow', event => {
        if (event.persisted) void openRoute({ scroll: app.hiddenScroll ?? 0 });
    });
    document.addEventListener('visibilitychange', () => {
        if (document.hidden) clearContacts();
        else void recheckIdentity();
    });
    void openRoute({ activity: true });
}

function clearContacts() {
    app.contactLease++;
    for (const area of document.querySelectorAll('[data-team-contact]')) area.replaceChildren();
    if (app.dialog?.element.dataset.teamPrivate === 'true') app.dialog.close(true);
}

async function recheckIdentity() {
    const ctx = app.ctx;
    if (!ctx || (!ctx.user && !ctx.sessionError) || app.busy || app.main.hasAttribute('aria-busy')) return;
    const scroll = scrollY;
    const modal = app.dialog;
    const focused = document.activeElement;
    app.main.hidden = true;
    app.account.hidden = true;
    if (modal) modal.element.hidden = true;
    try {
        const session = await request('/session', ctx);
        if (!active(ctx)) return;
        if (!sameId(session?.user?.id, ctx.user?.id)) void openRoute({ scroll });
    } catch {
        if (active(ctx)) void openRoute({ scroll, notice: '未能核对登录状态，已隐藏旧的私人资料。' });
    } finally {
        if (active(ctx)) {
            app.main.hidden = false;
            app.account.hidden = false;
            if (modal?.element.isConnected) modal.element.hidden = false;
            if (focused?.isConnected) focused.focus({ preventScroll: true });
            window.scrollTo(0, scroll);
        }
    }
}

const app = { drafts: new Map(), busy: 0, hall: HALL, hallScroll: 0, contactLease: 0 };

function input(type, value = '', attrs = {}) { return node('input', { type, value, ...attrs }); }

function select(options, value = '', attrs = {}) {
    return node('select', { ...attrs, value }, options.map(([key, text]) => node('option', { value: key }, text)));
}

function checkbox(label, checked = false) {
    const control = input('checkbox', 'true', { checked });
    return { control, element: node('label', { class: 'check-row team-check' }, control, label) };
}

function field(name, label, control, description = '', className = '') {
    const id = `team-field-${++elId}`;
    control.id = id;
    control.setAttribute('aria-describedby', `${id}-error${description ? ` ${id}-hint` : ''}`);
    return node('div', { class: `team-field ${className}`.trim(), 'data-team-field': name },
        node('label', { for: id }, label), control,
        description && node('small', { id: `${id}-hint`, class: 'team-hint' }, description),
        node('small', { id: `${id}-error`, class: 'team-field-error' }));
}

function fieldset(name, legend, content, description = '') {
    const id = `team-field-${++elId}`;
    return node('fieldset', { class: 'team-fieldset', tabindex: '-1', 'data-team-field': name,
        'aria-describedby': `${id}-error${description ? ` ${id}-hint` : ''}` },
    node('legend', {}, legend), content, description && node('small', { id: `${id}-hint`, class: 'team-hint' }, description),
    node('small', { id: `${id}-error`, class: 'team-field-error' }));
}

function fieldsRow(...elements) { return node('div', { class: 'team-fields-row' }, elements); }
function formCard(title, ...elements) { return node('section', { class: 'panel team-form-card' }, node('h2', {}, title), elements); }
function asOptions(values) { return values.map(value => [value, value]); }
function formSubmit(label) { return node('button', { type: 'submit', class: 'btn btn-primary' }, label); }

function makeForm(id, className = 'team-form') {
    const fields = node('fieldset', { class: 'team-form-fields' });
    const result = node('p', { class: 'team-form-result', role: 'status' });
    const recovery = node('div', { class: 'team-stack', hidden: true });
    return { fields, result, recovery, form: node('form', { id, class: className }, fields, result, recovery) };
}

function showFieldError(form, name, message) {
    if (!name) return;
    const path = String(name).replace(/^\$\./, '').split(/[.\[\]]+/).filter(Boolean).map(part => part.toLowerCase());
    const entries = Array.from(form.querySelectorAll('[data-team-field]'));
    const fieldName = path.findLast(part => entries.some(element => element.dataset.teamField.toLowerCase() === part));
    const wrapper = entries.find(element => element.dataset.teamField.toLowerCase() === fieldName);
    if (!wrapper) return;
    const output = wrapper.querySelector(':scope > .team-field-error');
    if (output) output.textContent = message;
    const input = wrapper.matches('fieldset') ? wrapper : wrapper.querySelector('input,textarea,select');
    if (!input) return;
    for (const ancestor of fieldAncestors(input, 'details')) ancestor.open = true;
    input.setAttribute('aria-invalid', 'true');
    input.focus();
}

function fieldAncestors(element, selector) {
    const matches = [];
    for (let parent = element.parentElement; parent; parent = parent.parentElement) if (parent.matches(selector)) matches.push(parent);
    return matches;
}

function validate(condition, field, message) {
    if (!condition) throw new RequestError(message, { field });
}

function editorFeedback(form, message, error = false) {
    form.result.textContent = message;
    form.result.classList.toggle('team-error', error);
}

function bindForm(ctx, ui, submit, perform, { dirty = true, recover, secretFields = [], snapshot = () => inputSnapshot(ui.form) } = {}) {
    let pending = false;
    let blocked = false;
    let requestKey;
    let requestId;
    const form = ui.form;
    if (dirty) app.drafts.set(form, { snapshot, initial: JSON.stringify(snapshot()) });
    const updateErrors = () => {
        if (blocked) return;
        for (const input of form.querySelectorAll('[aria-invalid=true]')) input.removeAttribute('aria-invalid');
        for (const output of form.querySelectorAll('.team-field-error')) output.textContent = '';
        if (ui.result.classList.contains('team-error')) editorFeedback(ui, '');
    };
    form.addEventListener('input', updateErrors);
    form.addEventListener('submit', async event => {
        event.preventDefault();
        if (pending || blocked || app.busy || !active(ctx)) return;
        updateErrors();
        pending = true;
        app.busy++;
        ui.fields.disabled = true;
        submit.disabled = true;
        editorFeedback(ui, '正在提交…');
        try {
            await perform(body => {
                const key = JSON.stringify(body);
                if (key !== requestKey) {
                    if (typeof globalThis.crypto?.randomUUID !== 'function') throw new RequestError('当前浏览器不能安全提交，请使用支持安全连接的浏览器打开广场。');
                    requestId = globalThis.crypto.randomUUID();
                    requestKey = key;
                }
                return { ...body, requestId };
            });
            app.drafts.delete(form);
        } catch (error) {
            if (!active(ctx)) return;
            for (const field of secretFields) field.value = '';
            ui.fields.disabled = false;
            if (handleSession(ctx, error)) return;
            const conflict = !error.field && (error.currentVersion != null || ['STATE_CHANGED', 'VERSION_CONFLICT', 'TEAM_FULL'].includes(error.code));
            if (recover && (error.uncertain || conflict)) {
                blocked = true;
                const rescan = async () => {
                    blocked = true;
                    submit.disabled = true;
                    ui.recovery.hidden = true;
                    ui.recovery.replaceChildren();
                    editorFeedback(ui, error.uncertain ? '提交结果未知，正在核对服务器记录…' : '正在读取最新状态…');
                    try {
                        const information = await recover(error);
                        if (!active(ctx) || !form.isConnected) return;
                        editorFeedback(ui, information.message, true);
                        const resume = information.allowRetry ? button(information.retryLabel ?? '确认后继续编辑', () => {
                            information.onResume?.();
                            blocked = false;
                            submit.disabled = false;
                            ui.recovery.hidden = true;
                            editorFeedback(ui, information.resumeMessage ?? '已使用刚核对的状态，请检查表单后再提交。');
                            submit.focus();
                        }) : null;
                        ui.recovery.replaceChildren(...[information.content, resume].filter(Boolean));
                        ui.recovery.hidden = !ui.recovery.hasChildNodes();
                        ui.recovery.querySelector('button,a')?.focus();
                    } catch (lookupError) {
                        if (!active(ctx) || handleSession(ctx, lookupError)) return;
                        editorFeedback(ui, '暂未核对到提交结果。请先核对服务器记录，不要重复提交。', true);
                        const retry = button('重新核对结果', rescan);
                        ui.recovery.replaceChildren(retry);
                        ui.recovery.hidden = false;
                        retry.focus();
                    }
                };
                await rescan();
            } else {
                editorFeedback(ui, error.uncertain ? '提交结果未知，请重新打开本页核对后再操作。' : errorText(error), true);
                showFieldError(form, error.field, errorText(error));
            }
        } finally {
            ui.fields.disabled = false;
            submit.disabled = blocked;
            app.busy--;
            pending = false;
        }
    });
}

function dialogFor(ctx, title, description = '', privateContent = false) {
    if (!active(ctx) || app.dialog || app.busy) return null;
    const id = `team-dialog-${++elId}`;
    const trigger = document.activeElement;
    const dialog = node('dialog', { class: 'modal team-dialog', 'aria-labelledby': id,
        'data-team-private': privateContent ? 'true' : 'false' }, node('h2', { id }, title), description && prose(description));
    if (typeof dialog.showModal !== 'function') {
        announce('当前浏览器不支持安全的弹窗操作，请在较新的浏览器打开广场。', true);
        return null;
    }
    const finalize = () => {
        if (app.dialog?.element === dialog) app.dialog = null;
        for (const draft of app.drafts.keys()) if (dialog.contains(draft)) app.drafts.delete(draft);
        dialog.remove();
        if (trigger?.isConnected) trigger.focus({ preventScroll: true });
    };
    const handle = { element: dialog, close: force => {
        const form = dialog.querySelector('form');
        if (!force && !leaveAllowed(form)) return;
        dialog.close();
        finalize();
    }, open: () => {
        document.body.append(dialog);
        app.dialog = handle;
        dialog.showModal();
    } };
    dialog.addEventListener('cancel', event => { event.preventDefault(); handle.close(false); });
    return handle;
}

function confirmAction(ctx, title, message, submitLabel, run, recover) {
    const modal = dialogFor(ctx, title, message);
    if (!modal) return;
    const ui = makeForm();
    const confirm = formSubmit(submitLabel);
    ui.fields.append(node('div', { class: 'team-actions team-dialog-actions' },
        button('取消', () => modal.close(false), 'btn btn-secondary', { autofocus: true }), confirm));
    modal.element.append(ui.form);
    bindForm(ctx, ui, confirm, async keyed => {
        await run(keyed);
        modal.close(true);
    }, { dirty: false, recover });
    modal.open();
}

async function copyText(ctx, text, success, title, privateContent = false) {
    const lease = app.contactLease;
    const visible = () => active(ctx) && !document.hidden && (!privateContent || lease === app.contactLease);
    if (!text || !visible()) return;
    try {
        if (!navigator.clipboard?.writeText) throw new Error();
        await navigator.clipboard.writeText(text);
        if (visible()) announce(success);
    } catch {
        if (!visible()) return;
        const modal = dialogFor(ctx, title, '未能自动复制，请选中下方内容手动复制。', privateContent);
        if (!modal) return;
        const textarea = node('textarea', { readonly: true, class: 'team-paste-text', 'aria-label': title, value: text });
        modal.element.append(textarea, actions(button('关闭', () => modal.close(false))));
        modal.open();
        textarea.focus();
        textarea.select();
    }
}

function community(ctx) {
    const { groupNumber, groupRules, announcement } = ctx.options;
    if (!groupNumber || !groupRules) return null;
    const section = node('section', { class: 'panel team-community', 'aria-label': '公共交流群与群规' },
        node('div', { class: 'team-group-head' },
            node('div', { class: 'team-group-copy' },
                node('h2', {}, '茶包联机交流群 · QQ 群 ', node('span', { class: 'team-number' }, groupNumber)),
                node('p', { class: 'team-rules team-prose' }, groupRules)),
            button('复制交流群号', () => copyText(ctx, String(groupNumber), '已复制交流群号', '手动复制交流群号'))));
    if (typeof announcement === 'string' && announcement.trim()) section.append(node('p', { class: 'team-ordinary-announcement team-prose muted' }, announcement));
    return section;
}

function roleName(ctx, id) {
    return ctx.characters?.find(role => sameId(role.id, id))?.name || `未收录角色（${id}）`;
}

function rolesLabels(ctx, roles, requirements = false) {
    return safeList(roles).map(role => `${roleName(ctx, role.id)}${role.constellation == null ? '' : ` · ${requirements ? '至少 ' : ''}${role.constellation} 命`}${requirements ? (role.required ? ' · 必要' : ' · 优先') : ''}`);
}

function shortRoles(ctx, roles) {
    return safeList(roles).slice(0, 3).map(role => roleName(ctx, role.id)).join('、') + (safeList(roles).length > 3 ? '等' : '');
}

function roster(ctx) {
    return request('/characters', ctx).then(data => {
        if (!Array.isArray(data)) throw new RequestError('未能读取角色目录。');
        ctx.characters = data;
        return data;
    });
}

function auxiliaryError(ctx, label, error, action) {
    if (handleSession(ctx, error)) return null;
    return statusPanel(label, errorText(error), button('重试', action), true);
}

function postCard(ctx, post) {
    return node('article', { class: `panel team-post-card${post.pinned ? ' team-pinned' : ''}` },
        node('div', { class: 'team-card-head' },
            node('div', { class: 'team-tags' }, node('span', { class: 'team-badge' }, typeLabel(post.type)),
                post.pinned && node('span', { class: 'team-badge team-warm' }, '置顶')), stateBadge(post.state)),
        node('h3', {}, post.title), tags([post.region, ...safeList(post.tasks)].filter(Boolean)),
        node('div', {}, node('p', {}, schedule(post).join('；')), node('small', { class: 'muted' }, '北京时间')),
        node('p', {}, `已有 ${Number(post.existing) + Number(post.joined)} 人 · `, node('strong', { class: 'team-warm' }, `还招 ${post.remaining} 人`)),
        safeList(post.roles).length > 0 && hint(`已有 BOX：${shortRoles(ctx, post.roles)}`),
        safeList(post.requirements).length > 0 && hint(`希望角色：${shortRoles(ctx, post.requirements)}`),
        node('div', { class: 'team-card-foot' }, node('small', { class: 'muted' }, `队长 ${post.nickname || '未设置昵称'} · ${beijingDate(post.updatedAt || post.createdAt)} 更新`),
            link('查看召集', postPath(post.id), 'team-text-link', { 'aria-label': `查看召集：${post.title}` })));
}

function hallFilters(ctx, filters) {
    const query = input('search', filters.get('q') ?? '', { maxlength: 60, placeholder: '搜索标题或说明' });
    const task = select([['', '全部任务'], ...asOptions(ctx.options.tasks)], filters.get('task') ?? '');
    const region = select([['', '全部区服'], ...asOptions(ctx.options.regions)], filters.get('region') ?? '');
    const type = select([['', '临时及长期'], ...TYPES], filters.get('type') ?? '');
    const character = select([['', '不限角色'], ...safeList(ctx.characters).map(role => [role.id, role.name])], filters.get('character') ?? '');
    const slot = input('time', filters.get('slot') ?? '');
    const open = checkbox('仅招募中', filters.get('open') !== 'false');
    const match = checkbox('与我的名片匹配', filters.get('match') === 'true');
    const form = node('form', { class: 'panel team-filters', 'aria-label': '筛选招募', role: 'search' },
        node('div', { class: 'team-filter-row' }, field('q', '关键词', query, '', 'team-filter-query'), field('task', '任务', task), field('region', '区服', region)),
        node('details', { class: 'team-filter-extra', open: ['type', 'slot', 'character', 'match'].some(key => filters.has(key)) },
            node('summary', {}, '更多筛选'), node('div', { class: 'team-filter-row' }, field('type', '招募类型', type), field('slot', '时段（北京时间）', slot),
                field('character', '角色', character)),
            ctx.user ? node('div', {}, match.element, hint('按名片的区服、任务和可用时间筛选，不会自动报名。')) :
                hint('登录并填写常用名片后，可以按自己的条件筛选。'),
            !ctx.characters && node('div', { class: 'team-actions' }, hint('暂未读取到角色目录。'), button('重新读取', () => refresh(), 'text-button'))),
        node('div', { class: 'team-filter-actions' }, open.element,
            actions(link('清除筛选', HALL, 'btn btn-secondary'), formSubmit('筛选招募'))));
    character.disabled = !ctx.characters;
    form.addEventListener('submit', event => {
        event.preventDefault();
        const params = new URLSearchParams();
        for (const [name, control] of [['q', query], ['task', task], ['region', region], ['type', type], ['slot', slot], ['character', character]]) {
            if (control.value.trim()) params.set(name, control.value.trim());
        }
        if (!open.control.checked) params.set('open', 'false');
        if (ctx.user && match.control.checked) params.set('match', 'true');
        go(params.size ? `${HALL}?${params}` : HALL, { replace: true, focus: 'team-results' });
    });
    return form;
}

async function renderHall(ctx) {
    const filters = lobbyFilters(ctx.url.searchParams);
    const query = new URLSearchParams(filters);
    if (!query.has('open')) query.set('open', 'true');
    if (!ctx.user) query.delete('match');
    const results = node('section', { 'aria-labelledby': 'team-results' }, loading('正在读取招募…'));
    app.main.replaceChildren(...[
        heading('招募大厅', '找队友、发召集。联系和组队由玩家自行安排。',
            link('发起召集', ctx.user ? '/team/new' : authPath('/team/new'), 'btn btn-primary')),
        community(ctx), results,
    ].filter(Boolean));
    const [posts, roles] = await Promise.allSettled([request(`/posts?${query}`, ctx), roster(ctx)]);
    if (!active(ctx)) return;
    if (roles.status === 'rejected') ctx.characters = null;
    results.before(hallFilters(ctx, filters));
    const title = node('h2', { id: 'team-results', tabindex: '-1' }, '招募列表');
    results.replaceChildren(node('div', { class: 'section-heading' }, title));
    if (posts.status === 'rejected' || !Array.isArray(posts.value?.items)) {
        const error = posts.reason ?? new RequestError('服务未返回招募列表。');
        if (handleSession(ctx, error)) return;
        results.append(statusPanel('招募加载失败', errorText(error), actions(button('重试', () => refresh('', 'team-results')),
            query.has('match') ? link('编辑我的名片', '/team/me') : null), true));
        return;
    }
    const { items, total, page, pageSize } = posts.value;
    title.append(node('small', { class: 'muted' }, `共 ${total} 条`));
    const pages = Math.max(1, Math.ceil(total / (pageSize > 0 ? pageSize : 20)));
    const pageLink = (number, label) => {
        const next = new URLSearchParams(filters);
        if (number > 1) next.set('page', String(number));
        else next.delete('page');
        return button(label, () => go(next.size ? `${HALL}?${next}` : HALL, { focus: 'team-results' }));
    };
    if (!items.length) {
        const filtered = [...filters.keys()].some(key => key !== 'page');
        results.append(statusPanel(total > 0 ? '这一页没有招募' : filtered ? '没有符合条件的招募' : '暂时没有招募中的队伍',
            filtered ? '试试放宽条件，或清除筛选重新查看。' : '可以查看其他状态，或发起自己的召集。',
            total > 0 ? pageLink(Math.min(Number(page) - 1, pages), '返回有招募的页面') :
                filtered ? link('清除筛选', HALL, 'btn btn-secondary') : link('查看所有状态', `${HALL}?open=false`, 'btn btn-secondary')));
    } else {
        results.append(node('div', { class: 'team-card-grid' }, items.map(post => postCard(ctx, post))));
    }
    if (pages > 1) results.append(node('nav', { class: 'team-pager', 'aria-label': '招募分页' },
        node('span', { class: 'muted' }, `第 ${page} / ${pages} 页`),
        actions(page > 1 && pageLink(page - 1, '上一页'), page < pages && pageLink(page + 1, '下一页'))));
}

function renderGuide(ctx) {
    app.main.replaceChildren(heading('联机教程'), statusPanel('联机教程正在整理中，敬请期待。', '', link('返回招募大厅', app.hall, 'btn btn-secondary')));
}

function passwordField(name, label, autocomplete) {
    const control = input('password', '', { name, autocomplete, required: true, maxlength: 128, 'data-team-secret': true });
    const show = button('显示密码', () => {
        control.type = control.type === 'password' ? 'text' : 'password';
        show.textContent = control.type === 'password' ? '显示密码' : '隐藏密码';
    }, 'text-button', { 'aria-label': `显示或隐藏${label}` });
    const element = field(name, label, control);
    element.append(show);
    return { control, element };
}

function renderAuth(ctx) {
    const isRegister = ctx.route.kind === 'register';
    const back = safeTeamTarget(ctx.url.searchParams.get('return'));
    const title = isRegister ? '注册广场账号' : '登录组队广场';
    const box = node('section', { class: 'panel team-auth' }, heading(title, '广场账号独立于 NexusBGI 控制房间。'));
    app.main.replaceChildren(box);
    if (ctx.user) {
        box.append(hint('当前已经登录，不需要重新输入账号。'), link('返回原页面', back, 'btn btn-primary'));
        return;
    }
    if (isRegister && (!ctx.options.registerOpen || ctx.options.registrationFull)) {
        box.append(node('p', { class: 'team-warning' }, ctx.options.registerOpen ? '注册名额已满，已有账号可以直接登录。' : '广场暂未开放注册，已有账号可以直接登录。'),
            actions(link('去登录', authPath(back), 'btn btn-primary'), link('返回招募大厅', HALL)));
        return;
    }
    const user = input('text', '', { name: 'username', autocomplete: 'username', required: true, maxlength: 32, autocapitalize: 'none', spellcheck: 'false' });
    const email = input('email', '', { name: 'email', autocomplete: 'email', required: true, maxlength: 254 });
    const pass = passwordField('password', '密码', isRegister ? 'new-password' : 'current-password');
    const again = passwordField('confirmPassword', '确认密码', 'new-password');
    const remember = checkbox('保持在此浏览器登录');
    const ui = makeForm('team-auth-form');
    const submit = formSubmit(isRegister ? '注册并登录' : '登录');
    ui.fields.append(field('username', '用户名', user, isRegister ? '3–32 个字符，可使用中文、英文字母、数字、下划线或短横线。' : ''),
        pass.element);
    if (isRegister) ui.fields.append(again.element, field('email', '邮箱', email, '只用于登记，不发送验证码。账号清理后会释放名额，但原邮箱不能再次注册。'));
    ui.fields.append(remember.element);
    ui.form.append(node('div', { class: 'team-form-footer' }, submit,
        actions(link(isRegister ? '已有账号，去登录' : '没有账号，查看注册', authPath(back, isRegister ? 'login' : 'register')),
            link('先浏览招募', back === HALL || routeFor(back.split('?')[0]).kind === 'post' ? back : HALL))));
    if (isRegister) box.append(hint('请保管好用户名和密码，不要使用游戏密码。忘记密码时没有找回入口；注册开放且有空位时，需要使用新用户名和从未登记过的邮箱。'));
    box.append(ui.form);
    bindForm(ctx, ui, submit, async () => {
        if (isRegister) {
            validate(user.value.trim().length >= 3, 'username', '请填写至少 3 个字符的用户名。');
            validate(pass.control.value.length >= 8, 'password', '请使用至少 8 个字符的密码。');
            validate(pass.control.value === again.control.value, 'confirmPassword', '两次输入的密码不一致。');
        }
        await writeTeam(isRegister ? '/register' : '/login', {
            username: user.value.trim(), password: pass.control.value,
            ...(isRegister ? { email: email.value.trim() } : {}), remember: remember.control.checked,
        }, 'POST', ctx.signal);
        if (active(ctx)) go(back, { force: true, replace: true, notice: isRegister ? '注册成功。' : '已登录组队广场。' });
    }, { dirty: false, secretFields: [pass.control, again.control], recover: async () => {
        const session = await request('/session', ctx);
        if (session?.user) return { message: '登录已生效，可以返回原页面。', content: link('返回原页面', back, 'btn btn-secondary') };
        return isRegister ? { message: '没有核对到当前登录状态。如果账号已登记，请用原用户名登录，避免重复注册。',
            content: actions(link('用原用户名登录', authPath(back), 'btn btn-secondary'), button('核对后返回注册页', () => refresh())) } :
            { message: '当前没有登录，请重新输入密码后再试。', allowRetry: true, retryLabel: '重新输入密码' };
    } });
}

function tasksPicker(ctx, values = []) {
    const options = ctx.options.tasks.map(task => [task, checkbox(task, values.includes(task))]);
    return {
        element: fieldset('tasks', '任务意向', node('div', { class: 'team-choices' }, options.map(([, item]) => item.element)), '可选多项。选择“其他”时请简要说明。'),
        value: () => {
            const picked = options.filter(([, item]) => item.control.checked).map(([task]) => task);
            return picked.length === values.length && picked.every(task => values.includes(task)) ? values : picked;
        },
    };
}

function weeklyEditor(initial = [], flexible = false) {
    const rows = [];
    const groups = node('div', { class: 'team-list' });
    const flex = checkbox('时间可协商', flexible);
    const appendTime = (group = {}) => {
        const weekday = DAYS.map((label, i) => checkbox(label, group.days?.has(i + 1) ?? false));
        const start = input('time', group.start ?? '');
        const end = input('time', group.end ?? '');
        const next = checkbox('次日结束', !!group.nextDay);
        const row = node('fieldset', { class: 'team-time-row' }, node('legend', {}, '每周时段'),
            actions(WEEK_PRESETS.map(([label, days]) => button(label, () => {
                weekday.forEach((day, index) => { day.control.checked = days.includes(index + 1); });
                row.dispatchEvent(new Event('input', { bubbles: true }));
            }, 'btn btn-secondary'))),
            node('div', { class: 'team-weekdays' }, weekday.map(day => day.element)),
            fieldsRow(field('start', '开始', start), field('end', '结束', end)),
            actions(next.element, button('移除此时段', () => {
                rows.splice(rows.indexOf(item), 1);
                row.remove();
                groups.dispatchEvent(new Event('input', { bubbles: true }));
                add.focus();
            }, 'text-button')));
        const item = { weekday, start, end, next };
        rows.push(item);
        groups.append(row);
        return weekday[0].control;
    };
    const add = button('添加一组时段', () => {
        appendTime().focus();
        groups.dispatchEvent(new Event('input', { bubbles: true }));
    });
    for (const group of timeGroups(initial)) appendTime(group);
    const canonical = slots => slots.map(({ day, start, end, nextDay }) => `${day}/${start}/${end}/${!!nextDay}`).sort().join(',');
    const original = canonical(initial);
    const value = (check = true) => {
        const list = [];
        for (const row of rows) {
            const days = row.weekday.flatMap((day, index) => day.control.checked ? [index + 1] : []);
            const start = row.start.value;
            const end = row.end.value;
            const nextDay = row.next.control.checked;
            if (check) {
                validate(days.length > 0 && start && end, 'times', '请为每组时段选择星期及起止时间，或移除这组时段。');
                validate(start !== end && nextDay === (end < start), 'times', '起止不能相同。结束早于开始时请选择“次日结束”；同一天内不勾选。');
            }
            for (const day of days) if (start && end) list.push({ day, start, end, nextDay });
        }
        if (check) validate(list.length <= 14, 'times', '每周最多填写 14 个固定时段。');
        return { times: canonical(list) === original ? initial : list, flexible: flex.control.checked };
    };
    return { value, element: fieldset('times', '每周时间（北京时间）', node('div', { class: 'team-list' },
        flex.element, groups, actions(add)), '可用快捷按钮选择工作日或周末；起止相同不代表全天。') };
}

function rolePicker(ctx, initial, requirements = false, suggestions = []) {
    const selected = new Map(safeList(initial).map(role => [String(role.id), { ...role }]));
    const suggested = new Map(suggestions.map(role => [String(role.id), role]));
    const name = requirements ? '希望队友提供的角色' : '选择展示的 BOX';
    const search = input('search', '', { placeholder: '搜索角色中文名或英文名', maxlength: 60 });
    const current = node('div', { class: 'team-role-selection' });
    const available = node('div', { class: 'team-role-list', role: 'group', 'aria-label': '角色目录' });
    const count = node('p', { class: 'team-hint', role: 'status' });
    const list = safeList(ctx.characters);
    const byId = new Map(list.map(role => [String(role.id), role]));
    const repaint = () => {
        count.textContent = selected.size ? `已选择 ${selected.size} 个角色` : '未选择角色';
        current.replaceChildren(...[...selected].map(([key, role]) => {
            const roleLabel = byId.get(key)?.name ?? roleName(ctx, key);
            const constellation = select([['', requirements ? '不限命座' : '未填写命座'], ...Array.from({ length: 7 }, (_, i) => [i, `${i} 命`])], role.constellation ?? '');
            constellation.addEventListener('change', () => { role.constellation = constellation.value === '' ? null : Number(constellation.value); });
            const required = checkbox(`必要条件`, role.required === true);
            required.control.setAttribute('aria-label', `${roleLabel}是必要条件`);
            required.control.addEventListener('change', () => { role.required = required.control.checked; });
            return node('div', { class: 'team-role-row' }, node('strong', {}, roleLabel), field(requirements ? 'requirements' : 'roles',
                `${roleLabel}${requirements ? '最低命座' : '命座'}`, constellation),
                actions(requirements ? required.element : null, button('移除', () => {
                    selected.delete(key);
                    repaint();
                    repaintDirectory();
                    current.dispatchEvent(new Event('change', { bubbles: true }));
                    search.focus();
                }, 'text-button', { 'aria-label': `移除${roleLabel}` })));
        }));
    };
    const repaintDirectory = () => {
        const term = search.value.trim().toLowerCase();
        const choices = list.filter(role => `${role.name} ${role.englishName || ''}`.toLowerCase().includes(term))
            .sort((a, b) => Number(suggested.has(String(b.id))) - Number(suggested.has(String(a.id))));
        available.replaceChildren(...(choices.length ? choices.map(role => {
            const key = String(role.id);
            const suggestedRole = suggested.get(key);
            const check = checkbox(suggestedRole ? `${role.name} · 名片` : role.name, selected.has(key));
            check.control.addEventListener('change', () => {
                if (check.control.checked) selected.set(key, { id: role.id, constellation: suggestedRole?.constellation ?? null, ...(requirements ? { required: false } : {}) });
                else selected.delete(key);
                repaint();
            });
            return check.element;
        }) : [hint(term ? '没有符合搜索条件的角色。' : '角色目录暂无内容，可不选角色。')]));
    };
    search.addEventListener('input', repaintDirectory);
    search.addEventListener('keydown', event => { if (event.key === 'Enter' && !event.isComposing) event.preventDefault(); });
    repaint();
    repaintDirectory();
    return {
        element: node('details', { class: 'team-extra', open: selected.size > 0 }, node('summary', {}, name),
            hint(requirements ? '必要条件会显示在帖子上，不做自动淘汰。需要人工筛选时建议选择“队长确认”。' : '可少选或不选。目录未收录的角色可写在说明中。'),
            count, current, field(requirements ? 'requirements' : 'roles', '搜索角色', search), available),
        value: () => [...selected.values()].map(role => ({ id: role.id, constellation: role.constellation ?? null, ...(requirements ? { required: !!role.required } : {}) })),
    };
}

function resourceFields(record) {
    const resource = (value) => input('number', value ?? 0, { min: 0, max: 99, step: 1, inputmode: 'numeric' });
    const alt = resource(record.altAccounts);
    const worlds = resource(record.worlds);
    return { element: fieldsRow(field('altAccounts', '可提供小号数', alt), field('worlds', '可提供世界数', worlds)),
        value: () => ({ altAccounts: Number(alt.value), worlds: Number(worlds.value) }) };
}

function textArea(value, maxlength, rows = 3) {
    return node('textarea', { value: value ?? '', maxlength, rows });
}

function contactInput(value) {
    return input('tel', value ?? '', { maxlength: 12, inputmode: 'numeric', spellcheck: 'false', autocomplete: 'off' });
}

function numericContact(control, required) {
    const value = control.value.trim();
    validate((!value && !required) || /^[1-9][0-9]{4,11}$/.test(value), 'contactNumber', '请填写 5–12 位数字的 QQ 或群号，首位不能为 0。');
    return value;
}

function profileFields(ctx, record, { contact = true } = {}) {
    const nickname = input('text', record.nickname || ctx.user.nickname || '', { maxlength: 20, required: true });
    const region = select([['', '请选择区服'], ...asOptions(ctx.options.regions)], record.region ?? '', { required: true });
    const tasks = tasksPicker(ctx, safeList(record.tasks));
    const times = weeklyEditor(safeList(record.times), record.flexible || !safeList(record.times).length);
    const roles = rolePicker(ctx, safeList(record.roles));
    const resources = resourceFields(record);
    const notes = textArea(record.notes, 200);
    const number = contactInput(record.contactNumber);
    const element = [
        fieldsRow(field('nickname', '昵称', nickname), field('region', '游戏区服', region)), tasks.element, times.element, roles.element,
        node('details', { class: 'team-extra', open: !!(record.altAccounts || record.worlds || record.notes) },
            node('summary', {}, '可提供的资源与说明'), resources.element,
            hint('小号和世界不占玩家名额；请勿填写游戏 UID、密码或设备信息。'), field('notes', '补充说明', notes, '不要在这里填写邮箱或 QQ。')),
        contact ? field('contactNumber', '我的 QQ（选填）', number, '只有你可查看常用名片。每次报名由你选择是否把个人 QQ 授权给队长。') : null,
    ];
    const value = (check = true) => {
        const picked = tasks.value();
        const time = times.value(check);
        if (check) {
            validate(nickname.value.trim(), 'nickname', '请填写昵称，不能只填空格。');
            validate(picked.length, 'tasks', '请选择至少一项联机内容。');
            validate(!picked.includes('其他') || notes.value.trim(), 'notes', '选择“其他”时请简要说明。');
            validate(time.flexible || time.times.length, 'times', '请填写可用时段，或勾选时间可协商。');
        }
        return {
            nickname: nickname.value.trim(), region: region.value, tasks: picked, ...time, roles: roles.value(), ...resources.value(),
            notes: notes.value.trim(), ...(contact ? { contactNumber: check ? numericContact(number, false) : number.value.trim() } : {}),
        };
    };
    return { element, value };
}

function snapshotDisplay(ctx, record) {
    return facts([
        ['昵称', record.nickname || '未填写'], ['区服', record.region || '未选择'], ['任务', safeList(record.tasks).join('、') || '未选择'],
        ['可用时间', summarizeTimes(record.times, record.flexible).join('；')],
        ['BOX', safeList(record.roles).length ? tags(rolesLabels(ctx, record.roles)) : '未选择角色'],
        ['资源', `小号 ${record.altAccounts ?? 0} 个 · 世界 ${record.worlds ?? 0} 个`],
        ['说明', record.notes ? prose(record.notes) : null],
    ]);
}

function passwordDialog(ctx) {
    const modal = dialogFor(ctx, '修改广场密码', '改密成功后所有旧登录会失效，需要用新密码重新登录。', true);
    if (!modal) return;
    const old = passwordField('oldPassword', '原密码', 'current-password');
    const next = passwordField('newPassword', '新密码', 'new-password');
    const confirm = passwordField('confirmPassword', '确认新密码', 'new-password');
    const ui = makeForm('team-password');
    const submit = formSubmit('修改密码');
    ui.fields.append(old.element, next.element, confirm.element);
    ui.form.append(actions(button('取消', () => modal.close(false)), submit));
    modal.element.append(ui.form);
    bindForm(ctx, ui, submit, async () => {
        validate(next.control.value.length >= 8, 'newPassword', '请使用至少 8 个字符的密码。');
        validate(next.control.value === confirm.control.value, 'confirmPassword', '两次输入的新密码不一致。');
        try { await writeAsMember(ctx, '/password', { oldPassword: old.control.value, newPassword: next.control.value }); }
        catch (error) {
            if (error.code === 'LOGIN_FAILED') throw new RequestError('原密码不正确，请重新输入。', { field: 'oldPassword' });
            throw error;
        }
        if (active(ctx)) go(authPath('/team/me'), { force: true, replace: true, notice: '密码已修改，请用新密码重新登录。' });
    }, { dirty: true, secretFields: [old.control, next.control, confirm.control], recover: async () => {
        const session = await request('/session', ctx);
        return session?.user ? { message: '尚未检测到会话失效。请核对密码后再试。', allowRetry: true } :
            { message: '当前会话已失效。请重新登录核对改密结果。', content: button('去登录', () => {
                go(authPath('/team/me'), { force: true, replace: true });
            }) };
    } });
    modal.open();
}

async function renderProfile(ctx) {
    const [record] = await Promise.all([request('/me', ctx), roster(ctx)]);
    if (!active(ctx)) return;
    if (!record || !Number.isInteger(record.version)) throw new RequestError('未能读取名片，请重试。');
    let version = record.version;
    const editor = profileFields(ctx, record);
    const ui = makeForm('team-profile');
    const submit = formSubmit('保存名片');
    ui.fields.append(formCard('我的常用名片', editor.element));
    ui.form.append(node('div', { class: 'team-form-footer' }, actions(link('返回招募大厅', app.hall, 'btn btn-secondary'), submit)));
    app.main.replaceChildren(node('div', { class: 'team-narrow' },
        heading('我的名片', '名片不公开；发帖或报名时可单独调整本次展示的信息。', button('修改密码', () => passwordDialog(ctx))), ui.form));
    bindForm(ctx, ui, submit, async () => {
        await writeAsMember(ctx, '/me', { ...editor.value(), expectedVersion: version }, 'PUT');
        if (active(ctx)) go('/team/me', { replace: true, force: true, notice: '名片已保存。', scroll: scrollY });
    }, { snapshot: () => editor.value(false), recover: async () => {
        const latest = await request('/me', ctx);
        validate(Number.isInteger(latest?.version), 'version', '未能核对名片版本。');
        return { message: '已读取服务器上的名片。本页编辑内容仍在；请比较后决定是否用本页内容覆盖。',
            content: panel(node('h2', {}, '服务器上的名片'), snapshotDisplay(ctx, latest), hint(latest.contactNumber ? '已有私人 QQ。' : '未填写私人 QQ。')),
            allowRetry: true, onResume: () => { version = latest.version; }, retryLabel: '保留本页编辑，使用最新版本' };
    } });
}

const EDITABLE = ['open', 'full', 'paused'];

function ownerResponse(data) {
    const record = data?.post ?? data;
    if (!record?.id || !Number.isInteger(record.version)) throw new RequestError('未能读取召集资料。');
    return { ...record, contactNumber: data.contactNumber ?? record.contactNumber ?? '' };
}

function postDetails(ctx, post) {
    return facts([
        ['区服和任务', tags([post.region, ...safeList(post.tasks)].filter(Boolean))],
        ['活动时间', schedule(post).join('；')],
        ['报名截止', post.closesAt ? beijingDate(post.closesAt) : '发布后使用默认期限'],
        ['人数', `已有 ${Number(post.existing) + Number(post.joined ?? 0)} 人，目标 ${Number(post.existing) + Number(post.slots)} 人，还招 ${post.remaining ?? post.slots} 人`],
        ['已有 BOX', safeList(post.roles).length ? tags(rolesLabels(ctx, post.roles)) : '未指定'],
        ['希望角色', safeList(post.requirements).length ? tags(rolesLabels(ctx, post.requirements, true)) : '不限角色'],
        ['可用资源', `小号 ${post.altAccounts ?? 0} 个 · 世界 ${post.worlds ?? 0} 个（不计入玩家人数）`],
        ['新人', post.acceptsNew ? '欢迎新人' : '暂不招募新人'],
        ['报名方式', post.recruitMode === 'direct' ? '有空位可直接加入' : '由队长确认，待确认不占名额'],
        ['联系方式', post.contactKind === 'qq' ? '队长 QQ · 加入后可见' : '本队 QQ 群 · 加入后可见'],
        ['补充说明', post.notes ? prose(post.notes) : null],
    ]);
}

function dateValue(control, original) {
    return original && beijingInputValue(original) === control.value ? original : isoBeijing(control.value);
}

function postEditor(ctx, record, { editing, joined = 0, suggestedRoles = [] }) {
    const manual = { title: Boolean(record.title), end: Boolean(record.endsAt), cutoff: Boolean(record.closesAt) };
    const title = input('text', record.title || '', { maxlength: 60, name: 'title', required: true });
    const type = select(TYPES, record.type || 'short');
    const region = select([['', '请选择区服'], ...asOptions(ctx.options.regions)], record.region || '', { required: true });
    const tasks = tasksPicker(ctx, safeList(record.tasks));
    const weekly = weeklyEditor(safeList(record.times), record.flexible ?? true);
    const start = input('datetime-local', beijingInputValue(record.startsAt));
    const end = input('datetime-local', beijingInputValue(record.endsAt));
    const cutoff = input('datetime-local', beijingInputValue(record.closesAt));
    const shortFields = fieldsRow(field('startsAt', '开组时间（北京时间）', start), field('endsAt', '活动结束（北京时间）', end, '默认开组后 2 小时，可调整。'));
    const longFields = node('div', { class: 'team-list' }, weekly.element);
    const cutoffField = field('closesAt', '报名截止（北京时间）', cutoff, '临时队默认在开组时截止；长期队默认发布后 14 天截止。');
    const existing = input('number', record.existing ?? 1, { min: 1, max: 98, step: 1, required: true, inputmode: 'numeric' });
    const slots = input('number', record.slots ?? 1, { min: Math.max(1, joined), max: 98, step: 1, required: true, inputmode: 'numeric' });
    const roles = rolePicker(ctx, safeList(record.roles), false, suggestedRoles);
    const requirements = rolePicker(ctx, safeList(record.requirements), true);
    const resources = resourceFields(record);
    const notes = textArea(record.notes, 500);
    const accepts = checkbox('接受新人', record.acceptsNew ?? true);
    const mode = select([['approval', '队长确认'], ['direct', '直接加入']], record.recruitMode || 'approval');
    const contactKind = select([['group', '本队 QQ 群（推荐）'], ['qq', '队长个人 QQ']], record.contactKind || 'group');
    const contactNumber = contactInput(record.contactNumber);
    contactNumber.required = true;
    const preview = node('div', { class: 'team-list' });
    const previewSection = node('details', { class: 'team-preview', open: true }, node('summary', {}, '本次公开内容预览'), preview);
    let version = record.version;
    const value = (check = true) => {
        const short = type.value === 'short';
        const startsAt = short ? dateValue(start, record.startsAt) : null;
        const endsAt = short ? dateValue(end, record.endsAt) ?? (startsAt && new Date(Date.parse(startsAt) + 7200000).toISOString()) : null;
        const closesAt = dateValue(cutoff, record.closesAt) ?? (short ? startsAt : null);
        const schedule = short ? { times: [], flexible: false } : weekly.value(check);
        if (check) {
            validate(title.value.trim(), 'title', '请填写招募标题。');
            validate(tasks.value().length, 'tasks', '请选择至少一项联机内容。');
            validate(!tasks.value().includes('其他') || notes.value.trim(), 'notes', '选择“其他”时请在说明中补充内容。');
            validate(Number(existing.value) + Number(slots.value) <= 99, 'slots', '已有和新增玩家总数不能超过 99。');
            validate(short || schedule.flexible || schedule.times.length, 'times', '请选择每周时段，或勾选时间可协商。');
            if (short) {
                validate(startsAt, 'startsAt', '请选择开组时间。');
                const span = Date.parse(endsAt) - Date.parse(startsAt);
                validate(span > 0 && span < 86400000, 'endsAt', '活动结束必须在开组后 24 小时以内。');
                validate(Date.parse(closesAt) <= Date.parse(startsAt), 'closesAt', '报名截止不能晚于开组时间。');
            }
        }
        return { title: title.value.trim(), type: type.value, region: region.value, tasks: tasks.value(), ...schedule,
            roles: roles.value(), requirements: requirements.value(), existing: Number(existing.value), slots: Number(slots.value),
            startsAt, endsAt, closesAt, notes: notes.value.trim(), ...resources.value(), acceptsNew: accepts.control.checked,
            recruitMode: mode.value, contactKind: contactKind.value, contactNumber: check ? numericContact(contactNumber, true) : '',
            ...(editing ? { expectedVersion: version } : {}) };
    };
    const update = () => {
        const short = type.value === 'short';
        shortFields.hidden = !short;
        longFields.hidden = short;
        start.required = short;
        contactNumber.setAttribute('aria-label', contactKind.value === 'group' ? '本队 QQ 群号' : '队长个人 QQ 号');
        if (!manual.title) {
            const when = short ? (start.value ? start.value.slice(11) : '临时组队') : '长期组队';
            title.value = [region.value, when, tasks.value().slice(0, 1)[0], `招 ${slots.value || 1} 人`].filter(Boolean).join('｜');
        }
        const post = value(false);
        preview.replaceChildren(node('h3', {}, post.title || '待填写标题'), postDetails(ctx, { ...post, joined, remaining: post.slots - joined }),
            hint('公开卡片不显示联系号码。加入后，该成员才能查看你提供的本队群号或个人 QQ；已复制的信息不能从对方设备收回。'));
    };
    title.addEventListener('input', () => { manual.title = true; });
    end.addEventListener('input', () => { manual.end = !!end.value; });
    cutoff.addEventListener('input', () => { manual.cutoff = !!cutoff.value; });
    start.addEventListener('input', () => {
        const chosen = isoBeijing(start.value);
        if (!manual.end) end.value = chosen ? beijingInputValue(Date.parse(chosen) + 7200000) : '';
        if (!manual.cutoff) cutoff.value = start.value;
    });
    type.addEventListener('change', () => {
        if (editing) return;
        if (!manual.cutoff) cutoff.value = type.value === 'short' ? start.value : '';
    });
    const groups = [
        formCard('组什么队', fieldsRow(field('type', '组队类型', type), field('region', '游戏区服', region)),
            field('title', '招募标题', title, '推荐标题可以改；实际余位以系统计数为准。'), tasks.element, shortFields, longFields, cutoffField),
        formCard('已有条件', fieldsRow(field('existing', '已有玩家数（含队长）', existing), field('slots', '新增玩家名额', slots)),
            hint('已在站内加入的玩家会自动计数，不要再次填入已有玩家数。'), roles.element,
            node('details', { class: 'team-extra', open: !!(record.altAccounts || record.worlds) }, node('summary', {}, '可提供的资源'),
                hint('小号、世界不占玩家名额。'), resources.element)),
        formCard('希望队友', requirements.element, accepts.element, field('notes', '招募说明', notes, '请勿在公开说明中填联系方式、链接或游戏账号。')),
        formCard('联系和报名', fieldsRow(field('recruitMode', '报名方式', mode), field('contactKind', '联系方式类型', contactKind)),
            field('contactNumber', '群号或 QQ 号', contactNumber, '仅本队已加入的成员可以看到；这里不是平台公共交流群。'), previewSection),
    ];
    for (const item of groups) {
        item.addEventListener('input', update);
        item.addEventListener('change', update);
    }
    update();
    return { groups, value, snapshot: () => ({ ...value(false), expectedVersion: undefined, contactNumber: contactNumber.value.trim() }),
        adoptVersion: next => { version = next; } };
}

async function renderPostForm(ctx) {
    const edit = ctx.route.kind === 'edit';
    const requestedCopy = ctx.url.searchParams.get('copy');
    const copy = !edit && ID.test(requestedCopy ?? '') ? requestedCopy : null;
    const id = edit ? ctx.route.id : copy;
    const [catalog, source, profile] = await Promise.all([
        roster(ctx), id ? request(`${postApi(id)}/owner`, ctx) : null, !id ? request('/me', ctx) : null,
    ]);
    if (!active(ctx)) return;
    ctx.characters = catalog;
    const existing = id ? ownerResponse(source) : null;
    if (edit && !EDITABLE.includes(existing.state)) {
        app.main.replaceChildren(heading('召集无法编辑'), statusPanel('当前状态不能编辑这条召集', POST_STATES[existing.state]?.[2],
            actions(link('查看我的组队', '/team/mine', 'btn btn-secondary'), ['expired', 'ended'].includes(existing.state) &&
                link('复制为新召集', `/team/new?copy=${encodeURIComponent(id)}`, 'btn btn-primary'))));
        return;
    }
    const initial = edit ? existing : copy ? { ...existing, contactNumber: '', startsAt: null, endsAt: null, closesAt: null } : {
        region: profile?.region, tasks: safeList(profile?.tasks), times: safeList(profile?.times), flexible: profile?.flexible || !safeList(profile?.times).length,
    };
    const editor = postEditor(ctx, initial, { editing: edit, joined: edit ? existing.joined : 0, suggestedRoles: safeList(profile?.roles) });
    const ui = makeForm('team-post-form');
    const submit = formSubmit(edit ? '保存召集' : '发布召集');
    ui.fields.append(...editor.groups);
    ui.form.append(node('div', { class: 'team-form-footer' }, actions(link('取消', id && existing.state !== 'hidden' ? postPath(id) : app.hall, 'btn btn-secondary'), submit)));
    app.main.replaceChildren(node('div', { class: 'team-narrow' },
        heading(edit ? '编辑召集' : copy ? '复制为新召集' : '发起召集',
            copy ? '这是新召集。请重新确认时间和联系方式；原报名记录、人员和联系号码不会复制。' :
                edit ? '已有人报名时，不能改变已约定的区服、任务、核心时间或联系方式。' : '可以直接发帖，本次调整不会改写你的常用名片。'), ui.form));
    bindForm(ctx, ui, submit, async keyed => {
        const result = await writeAsMember(ctx, edit ? postApi(id) : '/posts', keyed(editor.value()), edit ? 'PUT' : 'POST');
        const created = result?.post?.id ?? result?.id ?? (edit ? id : '');
        if (!created || !ID.test(String(created))) throw new RequestError('没有收到召集编号，需核对是否已经发布。', { uncertain: true });
        if (active(ctx)) go(postPath(created), { force: true, replace: true, notice: edit ? '召集已更新。' : '召集已发布。' });
    }, { snapshot: editor.snapshot, recover: async () => {
        if (!edit) {
            const mine = await request('/mine', ctx);
            if (!Array.isArray(mine?.posts)) throw new RequestError('未能核对本人发布的召集。');
            const candidate = mine.posts.filter(post => post.title === editor.value(false).title).slice(0, 3);
            return { message: '已读取我发起的召集，但这次发布结果未确认。请先核对是否已经发布，再决定是否继续提交。',
                content: actions(...candidate.map(post => link(`查看「${post.title}」`, postPath(post.id), 'btn btn-secondary')),
                    link('查看我的组队', '/team/mine', 'btn btn-secondary')),
                allowRetry: true, retryLabel: '核对后继续编辑' };
        }
        const latest = ownerResponse(await request(`${postApi(id)}/owner`, ctx));
        return { message: '本页内容仍在。请核对服务器上的召集，再决定要不要保留本页修改。',
            content: panel(node('h2', {}, latest.title), stateBadge(latest.state), postDetails(ctx, latest)),
            allowRetry: EDITABLE.includes(latest.state), onResume: () => editor.adoptVersion(latest.version), retryLabel: '保留本页编辑，使用最新版本' };
    } });
}

function readMine(ctx) {
    return request('/mine', ctx).then(data => {
        if (!Array.isArray(data?.applications) || !Array.isArray(data.posts)) throw new RequestError('未能读取我的组队。');
        return data;
    });
}

function showLatest(ctx, label = '已读取最新状态') {
    if (active(ctx)) go(ctx.href, { force: true, replace: true, focus: false, notice: label, scroll: scrollY });
}

function newUnreadMarker(ctx, item) {
    const badge = node('span', { class: 'team-unread', hidden: !item.unread }, '未读');
    let marking = false;
    let read = !item.unread;
    const feedback = node('span', { class: 'team-hint', role: 'status' });
    const mark = button('标为已读', () => run(), 'text-button', { hidden: read });
    const run = async () => {
        if (read || marking || !active(ctx) || document.hidden) return;
        marking = true;
        mark.disabled = true;
        try {
            await writeAsMember(ctx, '/mine/read', { id: item.id, expectedVersion: item.version });
            if (!active(ctx)) return;
            read = true;
            badge.hidden = true;
            mark.hidden = true;
            feedback.textContent = '已读';
            ctx.unread = Math.max(0, Number(ctx.unread) - 1);
            setUnread(ctx.unread);
        } catch (error) {
            if (!active(ctx) || handleSession(ctx, error)) return;
            feedback.textContent = '未能标为已读，可重试或刷新记录。';
        } finally {
            marking = false;
            mark.disabled = false;
        }
    };
    return { badge, element: actions(mark, feedback), mark: run };
}

function contactArea(ctx, item, owner, post) {
    if (item.status !== 'joined' || ['hidden', 'ended'].includes(post?.state)) return null;
    const result = node('div', { 'data-team-contact': true, class: 'team-list', role: 'status' });
    let loading = false;
    const control = button(owner ? '查看报名者 QQ' : '查看本队联系方式', async () => {
        if (loading || !active(ctx)) return;
        const lease = app.contactLease;
        const valid = () => active(ctx) && !document.hidden && lease === app.contactLease;
        loading = true;
        control.disabled = true;
        result.replaceChildren(hint('正在核对双方关系…'));
        try {
            const contact = await request(`${appApi(item.id)}/contact`, ctx);
            if (!valid()) return;
            const number = String(contact?.number ?? '');
            if (!number) {
                result.replaceChildren(hint(owner ? '该成员未授权个人 QQ，请通过本队提供的联系方式沟通。' : '当前没有可提供的号码，请稍后核对队伍状态。'));
                return;
            }
            const label = owner ? '该成员 QQ' : contact.kind === 'group' ? '本队群号' : '队长 QQ';
            const reread = button(`复制${label}`, async () => {
                if (!valid()) return;
                reread.disabled = true;
                try {
                    const latest = await request(`${appApi(item.id)}/contact`, ctx);
                    if (!valid()) return;
                    if (String(latest?.number ?? '') !== number || latest.kind !== contact.kind) {
                        result.replaceChildren(hint('联系方式已变化，请重新查看。'));
                        return;
                    }
                    await copyText(ctx, number, `已复制${label}`, `手动复制${label}`, true);
                } catch (error) {
                    if (!valid() || handleSession(ctx, error)) return;
                    result.replaceChildren(hint(error.status === 403 || error.status === 404 ? '当前无法查看这条联系方式。' : errorText(error)));
                } finally { reread.disabled = false; }
            });
            result.replaceChildren(node('p', {}, `${label}：`, node('strong', { class: 'team-contact-value' }, number)),
                actions(reread, button('隐藏号码', () => { result.replaceChildren(); control.focus(); }, 'text-button')),
                hint('请自行联系。号码仅供本次组队使用，请勿公开转发。'));
        } catch (error) {
            if (!valid() || handleSession(ctx, error)) return;
            result.replaceChildren(hint(error.status === 403 || error.status === 404 ? '当前关系不能查看联系方式，请刷新核对队伍状态。' : errorText(error)));
        } finally {
            control.disabled = false;
            loading = false;
        }
    });
    return node('div', { class: 'team-contact' }, control, result);
}

const POST_ACTIONS = {
    pause: ['暂停招募', '暂停后不接受新报名及同意申请，已加入成员仍可联系和退出。', '已暂停招募。'],
    resume: ['恢复招募', '恢复后按当前余位和截止时间重新计算状态，不会自动录取旧申请。', '已恢复招募。'],
    renew: ['延长 14 天', '在当前截止时间之后延长 14 天，不会自动恢复暂停的招募。', '已续期 14 天。'],
    end: ['结束召集', '待确认报名会关闭，已加入成员的联系权限会收回。结束后不能恢复，只能复制为新帖。', '召集已结束。'],
};

function postActionButton(ctx, post, action) {
    const [label, explanation, done] = POST_ACTIONS[action];
    return button(label, () => confirmAction(ctx, `${label}？`, `「${post.title}」目前有 ${post.joined} 位站内成员。\n${explanation}`, label, async keyed => {
        const result = await writeAsMember(ctx, `${postApi(post.id)}/state`, keyed({ action, expectedVersion: post.version }));
        if (!result?.id) throw new RequestError('需核对召集状态。', { uncertain: true });
        clearContacts();
        showLatest(ctx, done);
    }, async () => {
        const mine = await readMine(ctx);
        const latest = mine.posts.find(row => sameId(row.id, post.id));
        return { message: '不会自动重试。请查看最新记录，再决定是否仍要操作。',
            content: node('div', { class: 'team-list' }, latest && node('p', {}, stateBadge(latest.state), ` · 还招 ${latest.remaining} 人 · 截止 ${beijingDate(latest.closesAt)}`),
                button('返回最新记录', () => showLatest(ctx))) };
    }), `btn btn-secondary${action === 'end' ? ' team-danger' : ''}`);
}

function ownerControls(ctx, post, detail = false) {
    const editable = EDITABLE.includes(post.state);
    return actions(
        !detail && post.state !== 'hidden' ? link('查看和管理', postPath(post.id), 'btn btn-primary') : null,
        editable ? link('编辑召集', `${postPath(post.id)}/edit`, 'btn btn-secondary') : null,
        post.state === 'paused' ? postActionButton(ctx, post, 'resume') : null,
        ['open', 'full'].includes(post.state) ? postActionButton(ctx, post, 'pause') : null,
        editable && post.type === 'long' ? postActionButton(ctx, post, 'renew') : null,
        editable || (post.type === 'short' && post.state === 'expired') ? postActionButton(ctx, post, 'end') : null,
        ['expired', 'ended'].includes(post.state) ? link('复制为新召集', `/team/new?copy=${encodeURIComponent(post.id)}`, 'btn btn-secondary') : null,
    );
}

const APP_ACTIONS = {
    withdraw: ['撤回报名', '队长不会再处理这次申请。本队重新招募时，你仍可主动报名。', '已撤回报名。'],
    leave: ['退出队伍', '退出会释放一个名额，并立即取消双方查看本次联系方式的权限。已复制的信息无法追回。', '已退出队伍。'],
    accept: ['同意加入', '将占用一个名额，并向此成员开放本队联系方式。如果这是最后一位，其余待确认报名会结清。', '已同意加入。'],
    decline: ['婉拒报名', '这次报名不会占用名额。报名人会收到站内结果。', '已婉拒报名。'],
    remove: ['移除成员', '将释放一个名额，双方不能再查看本次联系方式。已复制的信息无法追回。', '已移除成员。'],
};

function applicationAction(ctx, post, item, action, owner) {
    const [label, explanation, done] = APP_ACTIONS[action];
    const name = owner ? item.profile?.nickname : post?.title;
    return button(label, () => confirmAction(ctx, `${label}？`, `${name ? `「${name}」\n` : ''}${explanation}`, label, async keyed => {
        const result = await writeAsMember(ctx, `${appApi(item.id)}/state`, keyed({ action, expectedVersion: item.version }));
        if (!result?.status) throw new RequestError('需核对报名状态。', { uncertain: true });
        clearContacts();
        showLatest(ctx, done);
    }, async () => {
        const latest = owner ? safeList(await request(`${postApi(post.id)}/applications`, ctx)) : (await readMine(ctx)).applications;
        const record = latest.find(row => sameId(row.id, item.id));
        return { message: '已核对报名记录。不会自动重试，请返回记录确认当前状态。',
            content: node('div', { class: 'team-list' }, record && node('p', {}, '当前状态：', stateBadge(record.status, APPLICATION_STATES)),
                button('返回最新记录', () => showLatest(ctx))) };
    }), action === 'accept' ? 'btn btn-primary' : `btn btn-secondary${['leave', 'remove'].includes(action) ? ' team-danger' : ''}`);
}

function reportDialog(ctx, type, objectId) {
    const modal = dialogFor(ctx, type === 'post' ? '举报召集' : '举报报名资料', '举报仅供管理员查看，不会公开，也不会自动封号。');
    if (!modal) return;
    const reason = select([['', '请选择原因'], ...asOptions(REASONS)], '', { required: true });
    const notes = textArea('', 200);
    const ui = makeForm('team-report');
    const submit = formSubmit('提交举报');
    ui.fields.append(field('reason', '举报原因', reason), field('notes', '补充说明（选填）', notes, '不要填写真实联系方式、密码或其他无关个人信息。'));
    ui.form.append(actions(button('取消', () => modal.close(false)), submit));
    modal.element.append(ui.form);
    bindForm(ctx, ui, submit, async () => {
        const result = await writeAsMember(ctx, '/reports', { type, objectId, reason: reason.value, notes: notes.value.trim() });
        if (!result?.submitted) throw new RequestError('未收到举报结果，请勿频繁重复提交。', { uncertain: true });
        if (!active(ctx)) return;
        modal.close(true);
        announce('举报已提交。');
    });
    modal.open();
}

function applicantRecord(ctx, post, item) {
    const unread = newUnreadMarker(ctx, item);
    const pending = item.status === 'pending';
    const info = node('details', { class: 'team-extra' }, node('summary', {}, '查看本次报名资料'),
        snapshotDisplay(ctx, item.profile ?? {}), item.message ? facts([['留言', prose(item.message)]]) : null);
    info.addEventListener('toggle', () => { if (info.open) void unread.mark(); });
    return node('article', { class: 'team-record' },
        node('div', { class: 'team-card-head' }, node('h3', {}, item.profile?.nickname || '报名玩家'), actions(unread.badge, stateBadge(item.status, APPLICATION_STATES))),
        info, unread.element,
        pending && post.state === 'paused' ? hint('目前已暂停招募，可婉拒；需要同意时请先恢复招募。') : null,
        actions(pending && post.state === 'open' ? applicationAction(ctx, post, item, 'accept', true) : null,
            pending && ['open', 'paused'].includes(post.state) ? applicationAction(ctx, post, item, 'decline', true) : null,
            item.status === 'joined' && post.state !== 'hidden' ? applicationAction(ctx, post, item, 'remove', true) : null,
            button('举报报名资料', () => reportDialog(ctx, 'application', item.id), 'text-button')),
        contactArea(ctx, item, true, post));
}

function applicantControls(ctx, post, item, fromMine = false) {
    if (!item) return null;
    const pending = item.status === 'pending';
    const joined = item.status === 'joined';
    const editable = pending && ['open', 'paused'].includes(post?.state);
    return node('div', { class: 'team-list' },
        actions(editable ? button('修改本次报名', () => applicationDialog(ctx, post, item), 'btn btn-primary') : null,
            pending ? applicationAction(ctx, post, item, 'withdraw', false) : null,
            joined ? applicationAction(ctx, post, item, 'leave', false) : null,
            fromMine && post && canApply(post, item) ? link('重新报名', `${postPath(post.id)}?action=apply`, 'btn btn-primary') : null),
        contactArea(ctx, item, false, post));
}

async function applicationDialog(ctx, post, previous) {
    const editing = previous?.status === 'pending';
    const direct = post.recruitMode === 'direct';
    const modal = dialogFor(ctx, editing ? '修改本次报名' : direct ? '确认直接加入' : '报名组队',
        editing ? '只会改这次报名资料，不改常用名片。修改后队长会看到新快照。' : '请确认要给队长的本次资料。不会发消息或替你加群。');
    if (!modal) return;
    const content = node('div', { class: 'team-list' }, loading('正在读取名片…'), button('取消', () => modal.close(false)));
    modal.element.append(content);
    modal.open();
    try {
        const [profile] = await Promise.all([request('/me', ctx), ctx.characters ? null : roster(ctx)]);
        if (!active(ctx) || app.dialog !== modal) return;
        const snapshot = editing ? previous.profile : {
            ...profile, region: profile?.region || post.region, tasks: safeList(profile?.tasks).length ? profile.tasks : post.tasks,
            flexible: profile?.flexible || !safeList(profile?.times).length,
        };
        const editor = profileFields(ctx, snapshot ?? {}, { contact: false });
        const message = textArea(editing ? previous.message : '', 200);
        const share = checkbox('加入后把个人 QQ 提供给队长（选填）', editing && Boolean(previous.contactNumber));
        const number = contactInput(editing ? previous.contactNumber : profile?.contactNumber);
        const contact = field('contactNumber', '本次提供的个人 QQ', number,
            '仅本帖队长可在你加入后查看这个号码，不留也可以按本队联系方式联系。');
        const summarize = node('div', { class: 'team-list' });
        const requirementHint = node('p', { class: 'team-hint' });
        const preview = node('details', { class: 'team-preview', open: true }, node('summary', {}, '本次报名资料预览'), summarize);
        const ui = makeForm('team-application');
        const submit = formSubmit(editing ? '保存本次报名' : direct ? '确认加入' : '提交报名');
        const update = () => {
            contact.hidden = !share.control.checked;
            number.required = share.control.checked;
            const data = editor.value(false);
            const missing = safeList(post.requirements).filter(role => role.required && !data.roles.some(own => sameId(own.id, role.id) &&
                (role.constellation == null || own.constellation != null && own.constellation >= role.constellation)));
            requirementHint.textContent = missing.length ? `本次资料还未体现：${rolesLabels(ctx, missing, true).join('、')}。可以补选或在留言解释；不会自动淘汰。` : '';
            summarize.replaceChildren(snapshotDisplay(ctx, data), message.value.trim() ? facts([['留言', prose(message.value.trim())]]) : hint('未填写报名留言。'),
                hint(share.control.checked ? '加入之后，队长才能查看你本次提供的 QQ。' : '本次不提供个人 QQ。'));
        };
        ui.fields.append(node('p', {}, '召集：', node('strong', {}, post.title)), ...editor.element,
            requirementHint, field('message', '给队长的留言（选填）', message, '这里不要填写 QQ、邮箱或游戏账号。'), share.element, contact, preview);
        ui.form.append(actions(button('取消', () => modal.close(false)), submit));
        ui.form.addEventListener('input', update);
        ui.form.addEventListener('change', update);
        const moveFocus = content.contains(document.activeElement);
        content.replaceChildren(ui.form);
        update();
        if (moveFocus) ui.form.querySelector('input, select, textarea, button')?.focus();
        let version = previous?.version;
        bindForm(ctx, ui, submit, async keyed => {
            const result = await writeAsMember(ctx, editing ? appApi(previous.id) : `${postApi(post.id)}/applications`, keyed({
                profile: editor.value(), message: message.value.trim(), contactNumber: share.control.checked ? numericContact(number, true) : null,
                expectedVersion: version ?? 0, ...(editing ? {} : { postVersion: post.version }),
            }), editing ? 'PUT' : 'POST');
            if (!result?.status) throw new RequestError('未收到完整报名结果。', { uncertain: true });
            showLatest(ctx, result.status === 'joined' ? '已加入队伍，可以查看本队联系方式。' :
                result.status === 'pending' ? (editing ? '本次报名已更新。' : '已报名，等待队长确认。') :
                    `当前报名状态：${APPLICATION_STATES[result.status]?.[0] ?? '请查看我的组队'}。`);
        }, { snapshot: () => [editor.value(false), message.value.trim(), share.control.checked ? number.value.trim() : null], recover: async () => {
            const [mine, refreshedPost] = await Promise.all([readMine(ctx), request(postApi(post.id), ctx).catch(error => {
                if (error.status === 404) return null;
                throw error;
            })]);
            const latest = mine.applications.find(row => sameId(row.postId, post.id));
            const requirementsChanged = !editing && refreshedPost && refreshedPost.version !== post.version;
            const allowRetry = refreshedPost && !requirementsChanged && (editing ? latest?.status === 'pending' && ['open', 'paused'].includes(refreshedPost.state) : canApply(refreshedPost, latest));
            return { message: requirementsChanged ? '召集已更新。本页资料暂时保留，请返回帖子核对新的报名方式和条件，不会自动提交。' : '本页填写的资料仍在。请先看服务器上的报名结果和余位，再决定是否继续提交。', allowRetry,
                onResume: () => { version = latest?.version; },
                content: node('div', { class: 'team-list' }, node('p', {}, '当前报名：', latest ? stateBadge(latest.status, APPLICATION_STATES) : '未找到报名记录'),
                    latest && editing ? snapshotDisplay(ctx, latest.profile ?? {}) : null,
                    refreshedPost ? node('p', {}, '当前队伍：', stateBadge(refreshedPost.state), ` · 还招 ${refreshedPost.remaining} 人`) : hint('召集目前不可见。'),
                    button('返回最新记录', () => { if (leaveAllowed(ui.form)) showLatest(ctx); })),
            };
        } });
    } catch (error) {
        if (!active(ctx) || app.dialog !== modal || handleSession(ctx, error)) return;
        content.replaceChildren(statusPanel('未能读取本次报名资料', errorText(error),
            actions(button('取消', () => modal.close(false)), button('重试', () => { modal.close(true); void applicationDialog(ctx, post, previous); })), true));
    }
}

function postPublicAction(ctx, post, item, mineError) {
    const loginNeeded = ctx.sessionError ? button('重试登录状态', () => refresh()) :
        link('登录后继续', authPath(`${postPath(post.id)}?action=apply`), 'btn btn-primary', { id: 'team-apply' });
    if (mineError) return auxiliaryError(ctx, '暂时无法核对报名状态', mineError, () => refresh());
    if (!ctx.user) return panel(node('h2', {}, '报名组队'), hint(POST_STATES[post.state]?.[2] ?? '请核对召集状态。'),
        post.state === 'open' ? actions(loginNeeded) : null);
    const resume = ctx.url.searchParams.get('action') === 'apply' && canApply(post, item);
    const unread = item ? newUnreadMarker(ctx, item) : null;
    const apply = canApply(post, item) ? button(item ? '重新报名' : post.recruitMode === 'direct' ? '申请直接加入' : '报名组队',
        () => { void applicationDialog(ctx, post, item); }, 'btn btn-primary', { id: 'team-apply' }) : null;
    const status = item ? APPLICATION_STATES[item.status] : null;
    const box = panel(node('div', { class: 'panel-header' }, node('h2', {}, item ? '我的报名' : '报名组队'),
        item ? actions(unread.badge, stateBadge(item.status, APPLICATION_STATES)) : null),
        status && hint(status[2]),
        post.state !== 'open' ? hint(POST_STATES[post.state]?.[2] ?? '请核对召集状态。') : null,
        resume ? hint('已返回原召集，请核对条件后再确认报名。') : null,
        item ? applicantControls(ctx, post, item) : null,
        apply ? actions(apply) : null,
        unread ? unread.element : null);
    if (unread) void unread.mark();
    return box;
}

async function renderPost(ctx) {
    const [projection, catalog, myData] = await Promise.allSettled([
        request(postApi(ctx.route.id), ctx), roster(ctx), ctx.user ? readMine(ctx) : null,
    ]);
    if (!active(ctx)) return;
    if (projection.status === 'rejected') throw projection.reason;
    const post = projection.value;
    if (!post?.id || post.state === 'hidden') throw new RequestError('该召集目前不可查看。', { status: 404 });
    if (catalog.status === 'rejected') ctx.characters = null;
    const mine = myData.status === 'fulfilled' ? myData.value : null;
    if (myData.status === 'rejected' && handleSession(ctx, myData.reason)) return;
    ctx.unread = mine?.unread ?? 0;
    setUnread(ctx.unread);
    const owner = sameId(ctx.user?.id, post.ownerId);
    const item = mine?.applications.find(row => sameId(row.postId, post.id));
    const reportPath = `${postPath(post.id)}?action=report`;
    const tools = actions(button('复制分享', () => copyText(ctx, shareSummary(post, location.origin, ctx.options), '已复制公开分享内容。', '手动复制分享内容')),
        !owner ? ctx.user ? button('举报', () => reportDialog(ctx, 'post', post.id), 'text-button', { id: 'team-report-button' }) : link('举报', authPath(reportPath)) : null);
    const managing = owner ? panel(node('h2', {}, '队长管理'), hint('暂停期间，已加入的队员仍可查看本队联系方式和退出。'), ownerControls(ctx, post, true)) : null;
    const members = owner ? node('section', { class: 'panel', 'aria-labelledby': 'team-members' }, node('h2', { id: 'team-members' }, '报名与成员'),
        node('p', { class: 'team-hint', role: 'status' }, '正在读取报名记录…')) : null;
    const right = node('div', { class: 'team-stack' }, managing ?? postPublicAction(ctx, post, item, myData.reason), members);
    if (!active(ctx)) return;
    app.main.replaceChildren(...[
        link('返回招募大厅', app.hall),
        heading(post.title, `${typeLabel(post.type)} · 队长 ${post.nickname || '未设置昵称'} · ${beijingDate(post.updatedAt || post.createdAt)} 更新`, tools),
        community(ctx),
        node('div', { class: 'detail-grid' }, node('section', { class: 'panel' },
            node('div', { class: 'panel-header' }, node('h2', {}, '召集条件'), stateBadge(post.state)), hint('以下时间均为北京时间。'),
            postDetails(ctx, post), catalog.status === 'rejected' ? actions(hint('角色目录暂未读到，仍可查看其他条件。'), button('重试目录', () => refresh(), 'text-button')) : null), right),
    ].filter(Boolean));
    if (!members) return;
    try {
        const items = await request(`${postApi(post.id)}/applications`, ctx);
        if (!active(ctx)) return;
        if (!Array.isArray(items)) throw new RequestError('未读取到报名记录。');
        members.lastElementChild.replaceWith(node('div', {}, ...(!items.length ? [hint('还没有收到报名。')] : items.map(item => applicantRecord(ctx, post, item)))));
    } catch (error) {
        if (!active(ctx) || handleSession(ctx, error)) return;
        members.lastElementChild.replaceWith(auxiliaryError(ctx, '报名记录加载失败', error, () => refresh()));
    }
}

function myApplicationCard(ctx, item) {
    const post = item.post;
    const archived = post && !item.postId;
    if (archived) return panel(node('h3', {}, post.title), stateBadge('closed', APPLICATION_STATES), hint('历史占位不再包含申请资料或联系方式。'));
    const hidden = !post || post.state === 'hidden';
    const title = hidden ? '召集暂不可见' : post.title;
    const unread = newUnreadMarker(ctx, item);
    const record = node('details', { class: 'team-extra' }, node('summary', {}, '查看本次报名资料'),
        snapshotDisplay(ctx, item.profile ?? {}), item.message ? facts([['留言', prose(item.message)]]) : null);
    record.addEventListener('toggle', () => { if (record.open) void unread.mark(); });
    return node('article', { class: 'panel team-list' },
        node('div', { class: 'team-card-head' }, node('h3', {}, title), actions(stateBadge(item.status, APPLICATION_STATES), unread.badge)),
        hint(APPLICATION_STATES[item.status]?.[2] ?? '请核对最新结果。'),
        hidden ? hint('该召集已无法公开查看，也不会显示联系方式。仍可撤回或退出有效报名。') :
            node('p', { class: 'muted' }, stateBadge(post.state), ` · 报名截止 ${beijingDate(post.closesAt)}（北京时间）`),
        record, unread.element, applicantControls(ctx, post, item, true),
        !hidden ? actions(link('查看召集详情', postPath(item.postId))) : null);
}

async function renderMine(ctx) {
    const [mine, catalog] = await Promise.allSettled([readMine(ctx), roster(ctx)]);
    if (!active(ctx)) return;
    if (mine.status === 'rejected') throw mine.reason;
    if (catalog.status === 'rejected') ctx.characters = null;
    const { posts, applications, unread } = mine.value;
    ctx.unread = unread;
    setUnread(unread);
    const applied = ctx.url.searchParams.get('view') === 'applications';
    const links = node('nav', { class: 'page-nav team-nav', 'aria-label': '我的组队视图' },
        link(`我发起的（${posts.length}）`, '/team/mine', '', { 'aria-current': applied ? null : 'page' }),
        link(`我报名的（${applications.length}）`, '/team/mine?view=applications', '', { 'aria-current': applied ? 'page' : null }));
    const content = applied ?
        (applications.length ? node('div', { class: 'team-stack' }, applications.map(item => myApplicationCard(ctx, item))) :
            statusPanel('还没有报名记录', '可以到招募大厅查看当前队伍。', link('去招募大厅', HALL, 'btn btn-secondary'))) :
        (posts.length ? node('div', { class: 'team-stack' }, posts.map(post => node('article', { class: 'panel team-list' },
            node('div', { class: 'team-card-head' }, node('h3', {}, post.title), stateBadge(post.state)),
            tags([typeLabel(post.type), post.region, ...safeList(post.tasks)].filter(Boolean)),
            hint(`站内已加入 ${post.joined} 人 · 还招 ${post.remaining} 人 · 截止 ${beijingDate(post.closesAt)}（北京时间）`), ownerControls(ctx, post)))) :
            statusPanel('还没有发起过召集', '已有队友也可以发帖补位。', link('发起召集', '/team/new', 'btn btn-primary')));
    app.main.replaceChildren(...[
        heading('我的组队', '查看自己发起的召集、报名结果及可用的联系入口。', posts.length || applied ? link('发起召集', '/team/new', 'btn btn-primary') : null),
        links, catalog.status === 'rejected' && applied ?
            node('div', { class: 'team-warning' }, '角色目录暂不可用，其他报名信息仍可查看。', button('重新读取', () => refresh(), 'text-button')) : null,
        content,
    ].filter(Boolean));
}

if (typeof document !== 'undefined' && document.getElementById('team-main')) setup();
