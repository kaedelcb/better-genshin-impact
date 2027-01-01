// 槲寄生 · 启动中心（方向 B：左侧大纲负责编辑与排序，右侧画布显示与 PC 流程图同构的整图）。
// 结构规则与 PC 一致：条件节点分「是/否」两条子链，跑完回到父链；定时/电子狗/日志触发器挂「触发执行」链；
// 「结束流程」「跳转」必须是所在链的最后一个节点；全树只能有一个任务中心交接节点（含启动计划表）；节点不能移进自己的分支。
const MT_KINDS = [
    ['timeRange','condition','时间区间','◷','#E8C96D'], ['weekday','condition','星期判断','▦','#E8C96D'],
    ['bgiRunning','condition','BGI 进程状态','◇','#6FD8CE'], ['gameRunning','condition','游戏进程状态','◇','#6FD8CE'],
    ['processRunning','condition','指定进程状态','◇','#6FD8CE'], ['bgiTaskRunning','condition','BGI 任务状态','◇','#6FD8CE'],
    ['bgiTaskName','condition','BGI 当前任务名','◇','#6FD8CE'], ['judgeRegister','condition','判断寄存器','◇','#E8C96D'], ['manualConfirm','condition','人工确认','?','#B39DDB'],
    ['setRegister','action','设置寄存器','▦','#E8C96D'], ['startBgi','action','启动 BGI','▶','#48C87E'], ['stopBgi','action','关闭 BGI','■','#EF5350'],
    ['startGame','action','启动游戏','▶','#48C87E'], ['startProgram','action','启动第三方程序','▶','#64B5F6'],
    ['killProgram','action','关闭程序','■','#EF5350'], ['runCmd','action','执行 CMD 命令','›_','#9575CD'],
    ['wait','action','等待','⧗','#9C97C0'], ['notifyOnline','action','联机锄地上线','▶','#E8C96D'], ['switchAssistantRoom','action','切换助手房间','▶','#E8C96D'],
    ['manageHolders','taskOnly','小号管理','▶','#E8C96D'], ['enterTaskCenter','action','进入任务中心执行','➤','#E8C96D'],
    ['timerTrigger','trigger','定时触发器','⏰','#FFC857'], ['watchdog','trigger','电子狗','🐕','#E88A6F'],
    ['logTrigger','trigger','日志触发器','📜','#4FC3F7'], ['jumpTo','action','跳转','↪','#B39DDB'], ['endFlow','action','结束流程','■','#EF5350'],
    ['startGroup','legacy','旧版 · 启动配置组','▶','#90A4AE'], ['startOneClick','legacy','旧版 · 启动一条龙','▶','#90A4AE']
];
const MT_KIND = Object.fromEntries(MT_KINDS.map(([key,type,name,icon,color]) => [key,{key,type,name,icon,color}]));
const MT_COND = new Set(MT_KINDS.filter(k => k[1] === 'condition').map(k => k[0]));
const MT_FIRE = new Set(['timerTrigger','watchdog','logTrigger']);
const MT_EMPH = new Set(['endFlow','enterTaskCenter','timerTrigger','watchdog','logTrigger']);
const MT_WATCHABLE = ['bgiRunning','gameRunning','processRunning','bgiTaskRunning','bgiTaskName'];
const MT_RUN = ['', 'running', 'success', 'failed', 'skipped', 'condTrue', 'condFalse', 'accepted', 'waitEnded', 'waitCancelled'];
const MT_RUN_TEXT = { running:'执行中', success:'已执行', failed:'失败', skipped:'已跳过', condTrue:'走「是」', condFalse:'走「否」',
    accepted:'已受理，未等待完成', waitEnded:'限时等待结束', waitCancelled:'已停止等待，原结果未确认' };
const MT_WEEK = ['一','二','三','四','五','六','日'];
const MT_BGI_LAUNCH_MODES = [['normal','普通启动'], ['arguments','自定义参数'], ['group','启动配置组'], ['onedragon','启动一条龙'], ['workflow','启动计划表']];

const su = { config:null, revision:'', schemes:[], schemesRevision:'', isRunning:false, statusText:'', autoLaunch:null,
    triggers:[], unifiedTriggers:null, triggerFilter:"all", triggersExpanded:false, triggerStale:false, triggerSequence:0, triggerEpoch:"", triggerCapturedAt:0, prompts:[], states:new Map(), selected:null, dirty:false, saving:false, saveError:'', saveTimer:null,
    loaded:false, loading:false, view:{ zoom:1, x:0, y:0, mode:'fit', follow:true }, inspectorOpen:true, mobilePane:'outline',
    flows:[], roomCatalog:null, bgiCatalog:null, schemeSaving:false, addTarget:null };

// ---------- 模型工具 ----------
function mtNewStep(kind) {
    const info = MT_KIND[kind];
    const s = { id:mtNewId(), nodeType:info.type === 'condition' ? 'condition' : 'action', kind, name:'', enabled:true,
        trueSteps:[], falseSteps:[], fireSteps:[], expectRunning:true, processName:'', timeStart:'00:00', timeEnd:'23:59', weekdays:[],
        confirmMessage:'', confirmTimeoutSeconds:60, confirmTimeoutGoTrue:false, path:'', arguments:'', windowsUserName:'', waitSeconds:10,
        triggerTime:'08:00', repeatDaily:false, watchKind:'bgiTaskRunning', watchIntervalSeconds:30, watchRepeat:true,
        watchConfirmSeconds:1, watchConfirmTimes:1, killBeforeStart:false, statusSource:'currentSession', statusTargetOrder:1,
        statusTargetUser:'', taskName:'', logKeyword:'', taskCenterFlowId:'', taskCenterHandoffMode:'start', continueAfterTaskCenterHandoff:false, jumpTargetId:'' };
    if (kind === 'startBgi') s.bgiLaunchMode = mtBgiLaunchModesSupported() ? 'normal' : 'arguments';
    if (kind === 'switchAssistantRoom') s.roomProfileId = '';
    if (kind === 'setRegister') s.registerWrite = { values:Array(10).fill(null) };
    if (kind === 'judgeRegister') s.registerCondition = { values:Array(10).fill(null), match:'all' };
    if (kind === 'weekday') s.weekdays = [1,2,3,4,5,6,7];
    if (kind === 'processRunning') s.processName = 'notepad';
    if (kind === 'runCmd') s.arguments = 'echo hello';
    return s;
}
function mtChains(step) { return MT_COND.has(step.kind) ? [['trueSteps','是'],['falseSteps','否']] : MT_FIRE.has(step.kind) ? [['fireSteps', step.kind === 'timerTrigger' ? '到点执行' : '触发执行']] : []; }
/** 深度遍历：回调 (step, chain, index, parent, parentKey)。 */
function mtWalk(chain, fn, parent = null, key = 'steps') {
    (chain || []).forEach((step, index) => { fn(step, chain, index, parent, key); for (const [k] of mtChains(step)) mtWalk(step[k] || (step[k] = []), fn, step, k); });
}
function mtFind(id) { let hit = null; mtWalk(su.config?.steps, (s, chain, index, parent, key) => { if (!hit && s.id === id) hit = { step:s, chain, index, parent, key }; }); return hit; }
function mtChainLabel(parent, key) {
    if (!parent) return '主流程';
    // 与 PC StepChainViewModel.BranchName 同一口径。
    return `「${mtDisplayName(parent)}」的${key === 'trueSteps' ? '是分支' : key === 'falseSteps' ? '否分支' : parent.kind === 'timerTrigger' ? '到点执行链' : '触发执行链'}`;
}
/** 节点编号：与 PC StartupStepNumbering 同口径（先序：节点 → 是 → 否 → 触发链），只用于显示。 */
function mtNumbers() {
    const map = new Map(); mtWalk(su.config?.steps, s => { if (!map.has(s.id)) map.set(s.id, map.size + 1); });
    return map;
}
function mtNo(id) { const n = mtNumbers().get(id); return n ? '#' + n : '#?'; }
/** 跳转到 targetId 会不会再次走到 jumpId（目标链从目标起的剩余部分含跳转节点）。与 PC JumpWouldLoop 同口径。 */
function mtJumpLoops(jumpId, targetId) {
    const hit = mtFind(targetId); if (!hit) return false;
    let found = false; mtWalk(hit.chain.slice(hit.index), s => { if (s.id === jumpId) found = true; });
    return found;
}
function mtJumpSummary(s) {
    if (!(s.jumpTargetId || '').trim()) return '（未选择跳转目标）';
    const hit = mtFind(s.jumpTargetId); if (!hit) return '（跳转目标已删除，请重新选择）';
    return `接到 ${mtNo(s.jumpTargetId)} ${mtDisplayName(hit.step)}，本分支到此结束`;
}
function mtDisplayName(s) { return (s.name || '').trim() || MT_KIND[s.kind]?.name || s.kind || '未知节点'; }
function mtWatchDesc(s) {
    const on = s.expectRunning;
    return ({ bgiRunning:`BGI 进程${on?'在跑':'不在'}`, gameRunning:`游戏进程${on?'在跑':'不在'}`, processRunning:`进程 ${s.processName} ${on?'存在':'不存在'}`,
        bgiTaskRunning:on?'BGI 有任务在跑':'BGI 空闲', bgiTaskName:`当前任务名${on?'包含':'不包含'}「${s.taskName}」` })[s.watchKind] || s.watchKind;
}
// 缺字段的旧节点不能改成普通启动，否则原手填参数将失效。
function mtBgiLaunchMode(s) { return s.bgiLaunchMode === undefined ? 'arguments' : typeof s.bgiLaunchMode === 'string' ? s.bgiLaunchMode : ''; }
function mtBgiNamedMode(mode) { return mode === 'group' || mode === 'onedragon' || mode === 'workflow'; }
function mtBgiRequiresRestart(mode) { return mode === 'group' || mode === 'onedragon'; }
function mtBgiLaunchModesSupported() {
    return !!mt.identity?.capabilities?.includes('startupBgiLaunchModesV1') || (typeof mtBgiCatalogReceiptPrefix === 'function' && !!mtBgiCatalogReceiptPrefix());
}
function mtIsTaskCenterHandoff(s) { return s.kind === 'enterTaskCenter' || s.kind === 'startBgi' && mtBgiLaunchMode(s) === 'workflow'; }
function mtOtherTaskCenterHandoff(step) {
    let found = false; mtWalk(su.config?.steps, s => { if (s !== step && mtIsTaskCenterHandoff(s)) found = true; }); return found;
}
function mtSetBgiLaunchMode(s, mode) {
    if (!MT_BGI_LAUNCH_MODES.some(([key]) => key === mode) || mode !== 'arguments' && !mtBgiLaunchModesSupported()) return false;
    if (mtBgiLaunchMode(s) === mode) return false;
    if (mode === 'workflow' && mtOtherTaskCenterHandoff(s)) { mtToast('启动流程中只能有一个任务中心交接节点（含「启动计划表」）；请先调整原交接节点。', true); return false; }
    s.bgiLaunchMode = mode;
    if (mtBgiNamedMode(mode)) {
        // TaskName 复用给三种类型，不能把另一类型的同名目标当成本次明确选择。
        s.taskName = ''; s.taskCenterFlowId = '';
    }
    if (mode === 'workflow') { s.taskCenterHandoffMode = 'start'; s.continueAfterTaskCenterHandoff = false; }
    // 其他方式不覆盖原 Arguments 和手工重启偏好；配置组/一条龙及计划表按模式锁定重启语义。
    return true;
}
function mtUnsupportedBgiLaunchError(steps) {
    if (mtBgiLaunchModesSupported()) return '';
    let found = false; mtWalk(steps, s => { if (s.kind === 'startBgi' && mtBgiLaunchMode(s) !== 'arguments') found = true; });
    return found ? '当前助手尚未提供新版 BGI 启动方式；原配置保留，请更新助手后再保存或执行。' : '';
}
function mtBgiLaunchSummary(s) {
    const mode = mtBgiLaunchMode(s), restart = s.killBeforeStart ? '，先关闭再启动' : '';
    switch (mode) {
        case 'normal': return '普通启动本机 BGI' + restart;
        case 'arguments': return ((s.arguments || '').trim() ? `启动本机 BGI（参数：${s.arguments}）` : '启动本机 BGI') + restart;
        case 'group': return (s.taskName || '').trim() ? `启动配置组「${s.taskName}」，先关闭再启动` : '（未选择配置组）';
        case 'onedragon': return (s.taskName || '').trim() ? `启动一条龙「${s.taskName}」，先关闭再启动` : '（未选择一条龙）';
        case 'workflow': return (s.taskCenterFlowId || '').trim() ? `移交任务中心：${s.taskName || s.taskCenterFlowId}（从头执行，不重启 BGI）` : '（未选择计划表）';
        default: return `未知 BGI 启动方式「${mode}」（运行时会拒绝）`;
    }
}
/** 与 PC StartupStepViewModel.BuildSummary 同一口径。 */
function mtSummary(s) { return (s.id && mtAfterTerminal(s.id) ? '【位于链尾节点之后，不会执行，请移走或删除】' : '') + mtBaseSummary(s); }
function mtBaseSummary(s) {
    const clamp = (v, a, b) => Math.min(b, Math.max(a, Number(v) || 0));
    switch (s.kind) {
        case 'setRegister': case 'judgeRegister': return mtRegisterSummary(s);
        case 'timeRange': return `${s.timeStart} ~ ${s.timeEnd}`;
        case 'weekday': return (s.weekdays || []).length === 7 ? '每天' : !(s.weekdays || []).length ? '（未勾选任何星期）' : '周' + [...s.weekdays].sort().map(d => MT_WEEK[d - 1]).join('、');
        case 'bgiRunning': return s.expectRunning ? 'BGI 正在运行 → 是' : 'BGI 未运行 → 是';
        case 'gameRunning': return s.expectRunning ? '游戏正在运行 → 是' : '游戏未运行 → 是';
        case 'processRunning': return `${s.processName} ${s.expectRunning ? '存在' : '不存在'} → 是`;
        case 'bgiTaskRunning': return s.expectRunning ? 'BGI 有任务在跑 → 是' : 'BGI 空闲 → 是';
        case 'bgiTaskName': return (s.taskName || '').trim() ? `当前任务名${s.expectRunning ? '包含' : '不包含'}「${s.taskName}」→ 是` : '（未填写任务名）';
        case 'manualConfirm': return ((s.confirmMessage || '').trim() || '（未填提示内容）') + (s.confirmTimeoutSeconds > 0 ? `；${s.confirmTimeoutSeconds} 秒超时走「${s.confirmTimeoutGoTrue ? '是' : '否'}」` : '；不限时');
        case 'startBgi': return mtBgiLaunchSummary(s);
        case 'stopBgi': return '强制结束本会话 BGI 进程';
        case 'startGame': case 'startProgram': return ((s.path || '').trim() || '（未填写程序路径）') + (s.kind === 'startProgram' && (s.windowsUserName || '').trim() ? `（Windows 用户：${s.windowsUserName.trim()}）` : '');
        case 'runCmd': return (s.arguments || '').trim() || '（未填写命令）';
        case 'killProgram': return (s.processName || '').trim() ? `结束进程 ${s.processName}` : '（未填写进程名）';
        case 'wait': return `等待 ${s.waitSeconds} 秒`;
        case 'switchAssistantRoom': case 'notifyOnline': return mtRoomSwitchSummary(s);
        case 'manageHolders': return '只在任务中心执行；此启动节点的原配置保留';
        case 'timerTrigger': return `${s.triggerTime} 触发「到点执行」链（${(s.fireSteps || []).length} 个节点${s.repeatDaily ? '，每天重复' : ''}）`;
        case 'watchdog': return !(s.fireSteps || []).length ? `每 ${Math.max(1, s.watchIntervalSeconds)}s 盯「${mtWatchDesc(s)}」，仅显示状态（无触发动作，持续盯梢）`
            : `每 ${Math.max(1, s.watchIntervalSeconds)}s 盯「${mtWatchDesc(s)}」，成立执行 ${s.fireSteps.length} 个节点（${s.watchRepeat ? '触发后继续循环' : '触发后停止'}，复核 ${clamp(s.watchConfirmSeconds,1,60)}s×${clamp(s.watchConfirmTimes,1,10)}）`;
        case 'logTrigger': return (s.logKeyword || '').trim() ? `日志出现「${s.logKeyword}」时执行 ${(s.fireSteps || []).length} 个节点（${s.watchRepeat ? '循环触发' : '触发后停止'}）` : '（未填写日志关键字）';
        case 'enterTaskCenter': {
            const mode = { start:'立即执行', resume:'恢复既有运行', armTrigger:'挂载触发器' }[s.taskCenterHandoffMode] || `未知语义「${s.taskCenterHandoffMode}」（运行时将响亮拒绝）`;
            if (!(s.taskCenterFlowId || '').trim()) return '移交任务中心（未配置目标流程）';
            const flow = su.flows.find(f => f.id === s.taskCenterFlowId);
            return `移交任务中心：${flow ? flow.name : s.taskCenterFlowId}（${mode}）`;
        }
        case 'endFlow': return '立即终止整条启动流程';
        case 'jumpTo': return mtJumpSummary(s);
        case 'startGroup': return (s.taskName || '').trim() ? `（旧版节点）配置组「${s.taskName}」` : '（旧版节点 · 未填写配置组名）';
        case 'startOneClick': return (s.taskName || '').trim() ? `（旧版节点）一条龙「${s.taskName}」` : '（旧版节点 · 未填写一条龙名）';
        default: return '';
    }
}
function mtNodeState(s) { return su.states.get(s.id)?.state || ''; }
function mtTaken(s) { const st = mtNodeState(s); return st === 'condTrue' ? 'trueSteps' : st === 'condFalse' ? 'falseSteps' : ''; }

// ---------- 启动 BGI 的名称目录（不使用成员上报或其他类别的缓存） ----------
function mtBgiCatalogRoute() {
    const t = mt.target, i = mt.identity, prefix = mtBgiCatalogReceiptPrefix();
    const machineId = i?.machineId;
    if (!t || !i?.owner || !i.isExecutor || !prefix || !machineId || !mtTargetReady(t)
        || i.instanceId !== t.instanceId || i.uid !== t.uid || t.machineId && t.machineId !== machineId) return null;
    return { ...t, machineId };
}
function mtBgiCatalogCurrent(state) {
    if (!state || su.bgiCatalog !== state || mt.target !== state.target || mt.identity !== state.identity || mt.generation !== state.generation) return false;
    const route = mtBgiCatalogRoute();
    return !!route && route.instanceId === state.route.instanceId && route.uid === state.route.uid && route.machineId === state.route.machineId
        && route.local === state.route.local && mtBgiCatalogReceiptPrefix() === state.prefix;
}
function mtBgiCatalogState() {
    if (mtBgiCatalogCurrent(su.bgiCatalog)) return su.bgiCatalog;
    const route = mtBgiCatalogRoute();
    if (!route) { su.bgiCatalog = null; return null; }
    return su.bgiCatalog = { target:mt.target, identity:mt.identity, generation:mt.generation, route, prefix:mtBgiCatalogReceiptPrefix(),
        configGroups:null, oneClickConfigs:null, workflows:null, namesError:'', workflowsError:'', status:'', cancelStatus:'', pending:null, connectId:'', lastStep:null, lastMode:'' };
}
function mtBgiCatalogClear(state) {
    state.configGroups = state.oneClickConfigs = state.workflows = null;
    state.namesError = state.workflowsError = ''; state.cancelStatus = '';
}
function mtApplyBgiCatalog(state, data) {
    const validNames = list => Array.isArray(list) && list.every(n => typeof n === 'string' && n.trim() && n.length <= 1024) && new Set(list).size === list.length;
    const groups = mtPick(data, 'configGroups'), dragons = mtPick(data, 'oneClickConfigs'), error = mtPick(data, 'error');
    state.configGroups = state.oneClickConfigs = state.workflows = null;
    state.namesError = state.workflowsError = '';
    if (!error && validNames(groups) && validNames(dragons)) { state.configGroups = groups; state.oneClickConfigs = dragons; }
    else state.namesError = error || '执行端未返回完整实时任务名称目录；请重新读取或连接 BGI。';
    const raw = mtPick(data, 'workflows');
    const flows = Array.isArray(raw) ? raw.map(f => ({ id:mtPick(f, 'workflowId'), name:mtPick(f, 'name') })) : null;
    if (flows && flows.every(f => typeof f.id === 'string' && f.id.trim() && typeof f.name === 'string' && f.name.trim()) && new Set(flows.map(f => f.id)).size === flows.length) state.workflows = flows;
    else state.workflowsError = '执行端未返回有效计划表目录；请重新读取。';
    state.status = '';
}
function mtBgiCatalogChoices(state, mode) {
    if (!state) return null;
    if (mode === 'workflow') return state.workflows;
    const names = mode === 'group' ? state.configGroups : state.oneClickConfigs;
    return names && names.map(name => ({ id:name, name }));
}
function mtBgiStepCurrent(s, mode = mtBgiLaunchMode(s)) {
    return mt.active && mt.tab === 'startup' && !su.loading && su.inspectorOpen && su.selected === s.id
        && mtFind(s.id)?.step === s && s.kind === 'startBgi' && mtBgiLaunchMode(s) === mode;
}
function mtSelectBgiCatalogTarget(s, value) {
    const mode = mtBgiLaunchMode(s), state = mtBgiCatalogState();
    if (!mtBgiNamedMode(mode) || !state || state.pending || !mtBgiStepCurrent(s, mode)) return false;
    const choice = mtBgiCatalogChoices(state, mode)?.find(x => x.id === value);
    if (value && !choice) return false;
    if (mode === 'workflow') s.taskCenterFlowId = value;
    s.taskName = choice?.name || '';
    return true;
}
function mtBgiCatalogPendingEntry(state) {
    const e = mt.unconfirmed, t = state?.route;
    return e && t && e.operation === 'startup.bgiCatalog.connect' && e.instanceId === t.instanceId && e.uid === t.uid
        && e.local === t.local && e.machineId === t.machineId && typeof e.id === 'string' && e.id.startsWith(state.prefix) ? e : null;
}
function mtFinishBgiCatalog(state, reply) {
    if (reply.status === 'ok') mtApplyBgiCatalog(state, reply.data);
    else state.status = (reply.status === 'accepted' || reply.status === 'unknown' ? '目录连接结果尚未确认，不会自动重发：' : '目录未读取：') + (reply.message || '请核对执行端状态。');
}
// 核对台账可能先于连接请求本身收到终态；只采用同一来源、同一回执且未被后续读取取代的目录。
function mtBgiCatalogReconciled(entry, reply) {
    const state = su.bgiCatalog;
    if (!mtBgiCatalogCurrent(state) || state.connectId !== entry.id || reply.operationId !== entry.id) return;
    if (state.pending) { state.pending.reconciled = reply; return; }
    mtFinishBgiCatalog(state, reply); mtRefreshBgiCatalogView();
}
function mtDiscardBgiCatalogIfLeft(state = su.bgiCatalog, leaving = false) {
    const p = state?.pending;
    if (!p || !leaving && mtBgiCatalogCurrent(state) && mtBgiStepCurrent(p.step, p.mode) && (!p.explicitStart || !su.isRunning && !mt.busy)) return;
    // 切换节点/方式/执行端或离开编辑器：只撤销原连接请求，不补发、不关闭已启动的 BGI。
    state.pending = null; state.lastStep = null; state.connectId = '';
    if (p.sent && !p.terminal && !p.reconciled && !p.cancelRequested && mtTargetReady(state.route)) {
        p.cancelRequested = true;
        void mtOperate('startup.bgiCatalog.cancel', p.id, { target:state.route, allowWhilePending:true, label:'取消原 BGI 目录连接' }).catch(() => {});
    }
    if (mtBgiCatalogCurrent(state)) {
        state.status = '已离开原目录读取；任务选择保留。';
        mtRefreshBgiCatalogView();
    }
}
async function mtLoadBgiCatalog(explicitStart, step) {
    const mode = mtBgiLaunchMode(step), state = mtBgiCatalogState();
    if (!state || state.pending || !mtBgiNamedMode(mode) || !mtBgiStepCurrent(step, mode) || explicitStart && !mtBgiRequiresRestart(mode)) return;
    if (explicitStart && (su.isRunning || mt.busy)) { state.status = '启动流程正在执行，请等本轮结束后再连接 BGI 刷新目录。'; mtRefreshBgiCatalogView(); return; }
    const requestId = explicitStart ? newRequestId() : '';
    const pending = { explicitStart, step, mode, id:explicitStart ? state.prefix + requestId : '', sent:false, reconciled:null };
    state.pending = pending; state.connectId = ''; state.lastStep = step; state.lastMode = mode;
    mtBgiCatalogClear(state);
    state.status = explicitStart ? '正在连接执行端 BGI 并读取目录（可能需要冷启动，最长约 180 秒）…' : '正在读取当前目录（不会启动 BGI）…';
    mtRefreshBgiCatalogView();
    const current = () => mtBgiCatalogCurrent(state) && state.pending === pending && mtBgiStepCurrent(step, mode)
        && (!explicitStart || !su.isRunning && !mt.busy);
    let observer = null;
    const onLeave = () => { if (!current()) mtDiscardBgiCatalogIfLeft(state); };
    const onPageHide = () => { if (state.pending === pending) mtDiscardBgiCatalogIfLeft(state, true); };
    if (explicitStart) {
        if (typeof MutationObserver !== 'undefined' && document.body) {
            observer = new MutationObserver(onLeave);
            observer.observe(document.body, {childList:true, subtree:true, attributes:true, attributeFilter:['hidden']});
        }
        window.addEventListener?.('pagehide', onPageHide);
    }
    try {
        let reply;
        if (explicitStart) reply = await mtOperate('startup.bgiCatalog.connect', undefined, { target:state.route, requestId,
            label:'连接执行端 BGI 刷新启动目录', timeout:25000, waitBudget:190000,
            stillCurrent:current,
            onStage:(stage, message) => {
                if (stage === 'sent') { pending.sent = true; state.connectId = pending.id; }
                if (!current()) return;
                state.status = message; mtRefreshBgiCatalogView();
            } });
        else reply = await mtRead('startup.bgiCatalog.get', undefined, { target:state.route, timeout:25000 });
        reply = pending.reconciled || reply;
        if (explicitStart && reply.status === 'ok' && reply.operationId !== pending.id) reply = { status:'unknown', message:'目录连接回执身份未确认' };
        if (explicitStart && ['ok','rejected','denied','blocked'].includes(reply.status)) pending.terminal = true;
        if (current()) mtFinishBgiCatalog(state, reply);
    } catch (error) { if (current()) state.status = '目录未读取：' + error.message; }
    finally {
        observer?.disconnect(); if (explicitStart) window.removeEventListener?.('pagehide', onPageHide);
        if (current()) {
            state.pending = null; mtRefreshBgiCatalogView();
            // 目录连接期间被未确认台账阻断的自动保存，在本次终态核对后继续按原修订保存。
            if (explicitStart && su.dirty && !su.saving && !mt.unconfirmed) {
                clearTimeout(su.saveTimer); su.saveTimer = setTimeout(mtSaveConfig, 600);
            }
        } else if (state.pending === pending) mtDiscardBgiCatalogIfLeft(state);
    }
}
function mtEnsureBgiCatalog(step) {
    const mode = mtBgiLaunchMode(step);
    if (!mtBgiNamedMode(mode)) return;
    const state = mtBgiCatalogState();
    if (state && !state.pending && (state.lastStep !== step || state.lastMode !== mode)) void mtLoadBgiCatalog(false, step);
}
async function mtCancelBgiCatalog(step) {
    const state = mtBgiCatalogState(), entry = mtBgiCatalogPendingEntry(state);
    if (!state || state.canceling || !entry || !mtBgiStepCurrent(step)) return;
    state.canceling = true; state.cancelStatus = '正在请求取消目录连接…'; mtRefreshBgiCatalogView();
    if (state.pending?.id === entry.id) state.pending.cancelRequested = true;
    const current = () => mtBgiCatalogCurrent(state);
    try {
        const reply = await mtOperate('startup.bgiCatalog.cancel', entry.id, { target:state.route, allowWhilePending:true,
            stillCurrent:() => current() && mtBgiCatalogPendingEntry(state)?.id === entry.id,
            label:'取消 BGI 目录连接' });
        if (current()) state.cancelStatus = reply.status === 'ok' || reply.status === 'accepted'
            ? '已请求取消连接，是否结束以原操作终态为准；不会关闭已启动的 BGI。' : '取消结果未确认：' + (reply.message || '请核对原操作。');
    } catch (error) { if (current()) state.cancelStatus = '取消未确认：' + error.message; }
    finally { if (current()) { state.canceling = false; mtRefreshBgiCatalogView(); } }
}

// ---------- 编辑操作（规则同 PC） ----------
/** 链尾节点（结束流程 / 跳转）：之后不能再有节点。与 PC StartupStepKinds.IsChainTerminal 同口径。 */
function mtIsTerminal(kind) { return kind === 'endFlow' || kind === 'jumpTo'; }
function mtChainTerminal(chain) { return (chain || []).find(s => mtIsTerminal(s.kind)); }
function mtChainHasEnd(chain) { return !!mtChainTerminal(chain); }
/** 旧配置里位于链尾节点之后的节点（执行时不会走到）。 */
function mtAfterTerminal(id) { const hit = mtFind(id); return !!hit && hit.chain.slice(0, hit.index).some(s => mtIsTerminal(s.kind)); }
function mtCountKind(kind) { let n = 0; mtWalk(su.config.steps, s => { if (s.kind === kind) n++; }); return n; }
function mtIsRoomAction(kind) { return kind === 'switchAssistantRoom' || kind === 'notifyOnline'; }
function mtRoomCatalogRoute() {
    const t = mt.target, i = mt.identity;
    if (!t || !i?.owner || !i.isExecutor || !i.capabilities?.includes('roomOrchestrationV1') || !i.machineId
        || i.instanceId !== t.instanceId || i.uid !== t.uid || t.machineId && i.machineId !== t.machineId) return null;
    const route = { ...t, machineId:i.machineId };
    return mtTargetReady(route) ? route : null;
}
function mtFlowRoomAndHoldersSupported() {
    return !!mtRoomCatalogRoute() && !!mt.identity.capabilities.includes('flowRoomAndHoldersV1');
}
function mtRoomActionSupported(kind) {
    return kind === 'switchAssistantRoom' ? !!mtRoomCatalogRoute() : kind === 'notifyOnline' && mtFlowRoomAndHoldersSupported();
}
function mtRoomCatalogCurrent(state) {
    if (!state || state !== su.roomCatalog || state.target !== mt.target || state.identity !== mt.identity || state.generation !== mt.generation) return false;
    const route = mtRoomCatalogRoute();
    return !!route && route.local === state.route.local && route.source === state.route.source
        && route.uid === state.route.uid && route.instanceId === state.route.instanceId && route.machineId === state.route.machineId;
}
function mtRoomCatalog() { return mtRoomCatalogCurrent(su.roomCatalog) ? su.roomCatalog : null; }
function mtRoomChoices() { return mtRoomCatalog()?.choices || []; }
function mtRoomHasValue(value) { return typeof value === 'string' && !!value.trim(); }
function mtSameRoomName(left, right) {
    // 执行端使用 OrdinalIgnoreCase；不把多字符大小写扩展或非 ASCII 字符变成另一个 ASCII 档案。
    const key = value => Array.from(value, c => {
        const upper = c.toUpperCase();
        return upper.length === c.length && (c.charCodeAt(0) < 128 || upper.charCodeAt(0) >= 128) ? upper : c;
    }).join('');
    return left === right || left.length === right.length && key(left) === key(right);
}
// 旧名称仅在唯一匹配时回显；ID 已失效时绝不按同名档案回退。
function mtResolveRoom(id, name, choices = mtRoomChoices()) {
    if (mtRoomHasValue(id)) return choices.find(r => r.id === id);
    if (!mtRoomHasValue(name)) return undefined;
    const matches = choices.filter(r => mtSameRoomName(r.name, name.trim()));
    return matches.length === 1 ? matches[0] : undefined;
}
function mtRoomActionError(s) {
    const id = mtRoomHasValue(s.roomProfileId), name = mtRoomHasValue(s.targetRoomName);
    if (id && name) return '房间档案 ID 和名称不能同时指定';
    if (!id && !name && s.kind === 'switchAssistantRoom') return '请选择目标房间';
    return '';
}
function mtRoomSwitchSummary(s) {
    const error = mtRoomActionError(s); if (error) return error;
    const { roomProfileId:id, targetRoomName:name } = s;
    const online = s.kind === 'notifyOnline';
    if (!mtRoomHasValue(id) && !mtRoomHasValue(name)) return online ? '在当前房间上线，确认登记后继续' : '请选择目标房间';
    const room = mtResolveRoom(id, name);
    if (!room) return `${online ? '指定房间上线' : '切换助手房间'} · 原目标 ${id || name}（未核对或已不可用）`;
    return online ? `切换到 ${room.label} 并上线` : `等待 ${room.label} 就绪`;
}
function mtSetFlowRoom(s, room) {
    if (room) s.roomProfileId = room.id;
    else delete s.roomProfileId;
    delete s.targetRoomName;
}
function mtIsBackgroundChain(chain) {
    let background = false;
    function visit(list, inside) {
        if (list === chain) background = inside;
        for (const s of list || []) for (const [key] of mtChains(s)) visit(s[key], inside || key === 'fireSteps');
    }
    visit(su.config?.steps, false); return background;
}
function mtHasOrdinaryRoomAction(step) {
    return mtIsRoomAction(step.kind) || MT_COND.has(step.kind)
        && ((step.trueSteps || []).some(mtHasOrdinaryRoomAction) || (step.falseSteps || []).some(mtHasOrdinaryRoomAction));
}
function mtLoadRoomSwitchChoices(force = false) {
    let state = mtRoomCatalog();
    if (!state) {
        const route = mtRoomCatalogRoute();
        if (!route) return Promise.resolve();
        state = su.roomCatalog = { route, target:mt.target, identity:mt.identity, generation:mt.generation, choices:null, error:'', pending:null };
    }
    if (state.pending) return state.pending;
    if (!force && (state.choices !== null || state.error)) return Promise.resolve();
    state.choices = null; state.error = '';
    state.pending = Promise.resolve().then(async () => {
        if (!mtRoomCatalogCurrent(state)) return;
        try {
            const { route } = state;
            const { data } = await mtRead('room.orchestration.get', undefined, { target:route });
            if (!mtRoomCatalogCurrent(state)) return;
            if (mtPick(data, 'playerUid') !== route.uid || mtPick(data, 'instanceId') !== route.instanceId || mtPick(data, 'machineId') !== route.machineId)
                throw new Error('执行端房间目录身份不匹配，请重新选择执行端');
            const cards = mtPick(mtPick(data, 'presentation'), 'cards');
            if (!Array.isArray(cards)) throw new Error('执行端未返回可核对的房间列表');
            const rooms = cards.map(c => ({ id:mtPick(c, 'id'), name:mtPick(c, 'name'), code:mtPick(c, 'identity') }));
            const seen = new Set(), duplicates = new Set();
            for (const { id } of rooms) { if (seen.has(id)) duplicates.add(id); seen.add(id); }
            state.choices = rooms.filter(r => mtRoomHasValue(r.id) && mtRoomHasValue(r.name) && !duplicates.has(r.id))
                .map(r => ({ ...r, label:[r.name, r.code].filter(mtRoomHasValue).join(' · ') }));
        } catch (error) { if (mtRoomCatalogCurrent(state)) state.error = '读取执行端房间失败：' + error.message; }
    }).finally(() => { state.pending = null; });
    return state.pending;
}
function mtAddStep(kind, chain, label) {
    if (!MT_KIND[kind] || ['legacy','taskOnly'].includes(MT_KIND[kind].type)) return;
    if (mtIsRoomAction(kind) && (!mtRoomActionSupported(kind) || mtIsBackgroundChain(chain))) return mtToast('房间动作仅支持具备相应能力的本人执行端，且只能放在主链和普通条件分支。', true);
    if (['setRegister','judgeRegister'].includes(kind) && !mtRegistersSupported()) return mtToast('当前执行端未提供寄存器能力，未添加；请检查连接或版本。', true);
    if (mtChainHasEnd(chain)) return mtToast(`「${label}」已以「${mtDisplayName(mtChainTerminal(chain))}」收尾，它是这条链的终点，之后不能再添加节点`, true);
    if (kind === 'enterTaskCenter' && mtOtherTaskCenterHandoff()) return mtToast('启动流程中只能有一个任务中心交接节点（含「启动计划表」）；请先调整原交接节点。', true);
    const step = mtNewStep(kind);
    chain.push(step); su.selected = step.id; su.inspectorOpen = true;
    mtEdited(`已在「${label}」添加节点「${mtDisplayName(step)}」`);
}
function mtCountDeep(chain) { let n = 0; mtWalk(chain, () => n++); return n; }
function mtRemoveStep(id) {
    const hit = mtFind(id); if (!hit) return;
    const nested = mtChains(hit.step).reduce((n, [k]) => n + mtCountDeep(hit.step[k]), 0);
    const removed = new Set(); mtWalk([hit.step], s => removed.add(s.id));
    let jumps = 0; mtWalk(su.config.steps, s => { if (s.kind === 'jumpTo' && !removed.has(s.id) && removed.has(s.jumpTargetId)) jumps++; });
    const warn = [nested ? `会同时删除它下面的 ${nested} 个节点` : '', jumps ? `有 ${jumps} 个跳转节点指向它，删除后这些跳转会失效` : '',
        !MT_KIND[hit.step.kind] || MT_KIND[hit.step.kind].type === 'taskOnly' ? '删除会移除保留的原节点及其配置' : ''].filter(Boolean).join('；');
    if (warn && !confirm(`删除「${mtDisplayName(hit.step)}」${warn}，是否继续？`)) return;
    hit.chain.splice(hit.index, 1); su.selected = null;
    mtEdited(`已删除节点「${mtDisplayName(hit.step)}」`);
}
function mtMoveStep(id, delta) {
    const hit = mtFind(id); if (!hit) return;
    const target = hit.index + delta;
    if (target < 0 || target >= hit.chain.length) return;
    if (mtIsTerminal(hit.step.kind) || mtIsTerminal(hit.chain[target].kind)) return mtToast('「结束流程」「跳转」必须是链的最后一个节点，不能这样移动', true);
    hit.chain.splice(hit.index, 1); hit.chain.splice(target, 0, hit.step);
    mtEdited();
}
/** 跨链拖拽：含环检测；结束流程只能落在链尾；普通节点不能落在结束流程之后。 */
function mtMoveStepTo(id, targetChain, insertIndex, targetLabel) {
    const hit = mtFind(id); if (!hit) return;
    const contains = step => mtChains(step).some(([k]) => step[k] === targetChain || (step[k] || []).some(contains));
    if (contains(hit.step)) return mtToast(`不能把「${mtDisplayName(hit.step)}」拖进它自己的分支里`, true);
    if (mtIsBackgroundChain(targetChain) && mtHasOrdinaryRoomAction(hit.step)) return mtToast('房间动作不能移到后台触发链。', true);
    if (mtIsTerminal(hit.step.kind) && targetChain !== hit.chain && mtChainHasEnd(targetChain))
        return mtToast(`「${targetLabel}」已以「${mtDisplayName(mtChainTerminal(targetChain))}」收尾，不能再放入「${mtDisplayName(hit.step)}」`, true);
    hit.chain.splice(hit.index, 1);
    if (hit.chain === targetChain && hit.index < insertIndex) insertIndex--;
    if (mtIsTerminal(hit.step.kind)) insertIndex = targetChain.length;
    else {
        insertIndex = Math.max(0, Math.min(insertIndex, targetChain.length));
        const end = targetChain.findIndex(s => mtIsTerminal(s.kind));
        if (end >= 0 && insertIndex > end) { insertIndex = end; mtToast(`「${targetLabel}」以「${mtDisplayName(targetChain[end])}」收尾，节点已自动放到它前面`); }
    }
    targetChain.splice(insertIndex, 0, hit.step);
    mtEdited(`节点「${mtDisplayName(hit.step)}」已移动到「${targetLabel}」第 ${insertIndex + 1} 位`);
}
/** light=true：节点设置面板里改字段，只刷新大纲/画布/保存状态，保留正在输入的表单焦点。 */
function mtEdited(message, light) {
    su.dirty = true; su.saveError = '';
    if (message) mtToast(message);
    clearTimeout(su.saveTimer); su.saveTimer = setTimeout(mtSaveConfig, 1200);
    if (!mtEl('mtOutline')) { mtRenderStartupBody(); return; }
    // 只重绘编辑区：运行卡片、方案栏的输入状态和大纲滚动位置都保留。
    mtRenderOutline(); mtRenderCanvas(); mtRenderSaveState();
    if (!light) { mtRenderInspector(); mtEl('mtEditor')?.classList.toggle('has-selection', !!su.selected); if (su.selected) mtRevealRow(su.selected); }
}

// ---------- 与执行端同步 ----------
async function mtLoadStartup(force) {
    if (su.loading) return;
    if (su.dirty && !force) return;
    su.loading = true; mtRenderStartupBody();
    const targetKey = mt.target?.key, registerVersion = mtRegistersVersion();
    try {
        const reply = await mtRead('startup.get');
        if (mt.target?.key !== targetKey) return;
        const d = reply.data || {};
        su.config = mtPick(d, 'config') || { enabled:false, delaySeconds:5, steps:[], autoExpandBranch:true };
        su.config.steps = su.config.steps || [];
        su.revision = mtPick(d, 'revision') || reply.revision || '';
        su.schemes = mtPick(d, 'schemes') || []; su.schemesRevision = mtPick(d, 'schemesRevision') || '';
        su.autoLaunch = { enabled:!!mtPick(d, 'autoLaunchOnBoot'), mode:mtPick(d, 'autoLaunchOnBootModeIndex') || 0, revision:mtPick(d, 'autoLaunchRevision') || '' };
        mtApplyStatus(d, registerVersion);
        su.dirty = false; su.saveError = ''; su.loaded = true; su.statusSig = ''; mtViewReset();
        if (su.selected && !mtFind(su.selected)) su.selected = null;
        mtToast('已读取执行端启动中心。');
    } catch (error) { if (mt.target?.key === targetKey) mtToast('启动中心读取失败：' + error.message, true); }
    finally { if (mt.target?.key === targetKey) { su.loading = false; mtRenderStartupBody(); } }
    if (mt.target?.key === targetKey && mt.identity?.isExecutor) mtLoadFlowChoices();
}
function mtApplyStatus(d, registerVersion = mtRegistersVersion()) {
    const u = mtPick(d, 'unifiedTriggers');
    if (u && mtPick(u, 'version') === 1) {
        const at = Date.parse(mtPick(u, 'capturedAtUtc')) || 0, seq = mtPick(u, 'sequence') || 0, epoch = mtPick(u, 'epoch') || '';
        if (at < su.triggerCapturedAt || epoch === su.triggerEpoch && seq < su.triggerSequence) return false;
        su.unifiedTriggers = u; su.triggerCapturedAt = at; su.triggerSequence = seq; su.triggerEpoch = epoch;
    } else su.unifiedTriggers = null;
    su.isRunning = !!mtPick(d, 'isRunning'); su.statusText = mtPick(d, 'statusText') || '';
    mtRegistersApply(mtPick(d, 'registers'), registerVersion);
    su.triggerStale = false;
    su.triggers = mtPick(d, 'triggers') || []; su.prompts = [...(mtPick(d, 'prompts') || []), ...(mtPick(d, 'taskPrompts') || [])];
    su.states = new Map((mtPick(d, 'nodeStates') || []).map(x => [mtPick(x, 'stepId'), { state:MT_RUN[mtPick(x, 'state')] || '', note:mtPick(x, 'note') || '' }]));
    return true;
}
async function mtLoadFlowChoices() {
    const targetKey = mt.target?.key;
    try {
        const reply = await mtRead('task.list');
        if (mt.target?.key !== targetKey) return;
        su.flows = (mtPick(reply.data, 'flows') || []).map(f => ({ id:mtPick(f, 'workflowId'), name:mtPick(f, 'name'), status:mtPick(f, 'status') }));
        // 只影响「进入任务中心执行」的目标名称显示。
        if (mt.tab === 'startup' && mtEl('mtOutline')) { mtRenderOutline(); mtRenderCanvas(); mtRenderInspector(); }
    } catch { /* 目标流程下拉退化为显示原身份 */ }
}
async function mtPollStartup() {
    if (!mt.active || mt.busy || !mtTargetReady() || !mtOwner() || su.statusLoading) return;
    const targetKey = mt.target?.key, registerVersion = mtRegistersVersion(), pending = {};
    su.statusLoading = pending;
    try {
        const reply = await mtRead('startup.status', undefined, { timeout:12000 });
        if (mt.target?.key !== targetKey) return;
        if (mt.unconfirmed) await mtReconcile(true);
        if (mt.target?.key !== targetKey) return;
        // 状态没变就不重绘，避免每 3 秒替换大纲和画布打断点击、拖动。
        const d = reply.data || {}, u = mtPick(d, 'unifiedTriggers');
        const sig = JSON.stringify([mtPick(d, 'isRunning'), mtPick(d, 'statusText'), mtPick(d, 'triggers'), u ? mtPick(u, 'items') : null, mtPick(d, 'prompts'), mtPick(d, 'taskPrompts'), mtPick(d, 'nodeStates'), mtPick(d, 'registers')]);
        if (sig === su.statusSig && !su.triggerStale) { mtRegistersApply(mtPick(d, 'registers'), registerVersion); mtRenderTriggers(); mtRenderTaskPrompts(mtEl('mtTaskPrompts')); return; }
        su.statusSig = sig;
        if (mtApplyStatus(reply.data || {}, registerVersion) === false) return;
        mtRenderTriggers();
        if (mt.tab === 'startup') mtRenderStartupLive();
        else mtRenderTaskPrompts(mtEl('mtTaskPrompts'));
    } catch (error) { if (mt.target?.key === targetKey) { su.triggerStale = true; mtRegistersFail('执行端状态未确认：' + error.message); mtRenderTriggers(); mtRenderTaskPrompts(mtEl('mtTaskPrompts')); mtToast('运行状态刷新失败：' + error.message, true); } }
    finally { if (su.statusLoading === pending) su.statusLoading = false; }
}
async function mtSaveConfig() {
    clearTimeout(su.saveTimer);
    if (!su.dirty || su.saving || !su.config) return;
    const registerError = mtValidateRegisterSteps(su.config.steps), launchError = mtUnsupportedBgiLaunchError(su.config.steps);
    if (registerError || launchError) { su.saveError = registerError || launchError; mtRenderSaveState(); return; }
    su.saving = true; mtRenderSaveState();
    const target = mt.target, config = su.config, snapshot = JSON.stringify(config);
    const reply = await mtOperate('startup.save', mtClone(config), { target, stillCurrent:() => mt.target === target && su.config === config,
        expectedRevision:() => su.revision, flowEditVersion:1, label:'保存启动流程', proceedAfterCheck:true });
    if (mt.target !== target) return;
    su.saving = false;
    if (su.config !== config) return;
    if (reply.status === 'ok') {
        su.revision = reply.revision || su.revision;
        su.dirty = JSON.stringify(su.config) !== snapshot;
        if (su.dirty) su.saveTimer = setTimeout(mtSaveConfig, 600);
        mtToast('已保存到执行端。');
    } else {
        su.saveError = reply.message || '保存未完成';
        mtToast((reply.status === 'unknown' ? '保存结果未确认，草稿保留：' : reply.status === 'blocked' ? '草稿保留，' : '保存未完成，草稿保留：') + su.saveError, true);
    }
    mtRenderSaveState();
}
async function mtSaveSchemes(next, label) {
    if (su.schemeSaving) return false;
    const launchError = next.map(s => mtUnsupportedBgiLaunchError(s.config?.steps)).find(Boolean);
    if (launchError) { mtToast(launchError, true); return false; }
    su.schemeSaving = true;
    const reply = await mtOperate('startup.schemes.save', next, { expectedRevision:su.schemesRevision, flowEditVersion:1, label });
    su.schemeSaving = false;
    if (reply.status === 'ok') { su.schemes = next; su.schemesRevision = reply.revision || su.schemesRevision; mtToast(label + '已保存到执行端方案库。'); mtRenderSchemes(); return true; }
    mtToast(reply.status === 'blocked' ? reply.message : label + (reply.status === 'unknown' ? '结果未确认：' : '未完成：') + (reply.message || ''), true);
    return false;
}

// ---------- 方案（同 PC：同名覆盖；恢复前自动备份；导入只入方案库并自动改名避重） ----------
const MT_BACKUP = '恢复前自动备份';
function mtNowText() { return new Date(Date.now() - new Date().getTimezoneOffset() * 60000).toISOString().slice(0, 19); }
async function mtSchemeSave() {
    const name = (mtEl('mtSchemeName')?.value || '').trim();
    if (!name) return mtToast('请先给方案起个名字再保存', true);
    if (su.dirty) await mtSaveConfig();
    const next = mtClone(su.schemes), existing = next.find(s => s.name === name);
    if (existing) { existing.savedAt = mtNowText(); existing.config = mtClone(su.config); }
    else next.unshift({ name, savedAt:mtNowText(), config:mtClone(su.config) });
    await mtSaveSchemes(next, existing ? `方案「${name}」覆盖更新` : `方案「${name}」`);
}
async function mtSchemeRestore() {
    const name = mtEl('mtSchemeSelect')?.value; const scheme = su.schemes.find(s => s.name === name);
    if (!scheme) return mtToast('请先选择一个方案', true);
    if (su.isRunning) return mtToast('流程正在执行中，请先取消或等执行完再恢复方案', true);
    if (!confirm(`恢复方案「${name}」会替换当前启动流程；当前配置会先自动备份为「${MT_BACKUP}」。是否继续？`)) return;
    const next = mtClone(su.schemes), backup = next.find(s => s.name === MT_BACKUP);
    if (backup) { backup.savedAt = mtNowText(); backup.config = mtClone(su.config); }
    else next.push({ name:MT_BACKUP, savedAt:mtNowText(), config:mtClone(su.config) });
    if (!await mtSaveSchemes(next, '恢复前备份')) return;
    const restored = mtClone(scheme.config); restored.steps = restored.steps || [];
    su.config = restored; su.selected = null; su.dirty = true; mtViewReset();
    await mtSaveConfig(); mtRenderStartupBody();
}
async function mtSchemeDelete() {
    const name = mtEl('mtSchemeSelect')?.value; if (!name) return mtToast('请先选择一个方案', true);
    if (!confirm(`删除方案「${name}」？`)) return;
    await mtSaveSchemes(su.schemes.filter(s => s.name !== name), `删除方案「${name}」`);
}
function mtSchemeExport() {
    const name = mtEl('mtSchemeSelect')?.value; const scheme = su.schemes.find(s => s.name === name);
    if (!scheme) return mtToast('请先选择一个方案', true);
    mtDownload(JSON.stringify(scheme, null, 2), `${name}.json`); mtToast(`已导出方案「${name}」到这台设备。`);
}
async function mtSchemeImport() {
    try {
        const text = (await mtReadFile(await mtPickFile())).trim(); if (!text) return mtToast('文件里没有可用的方案', true);
        const parsed = JSON.parse(text), list = (Array.isArray(parsed) ? parsed : [parsed]).filter(x => x && typeof x === 'object' && x.config);
        if (!list.length) return mtToast('导入失败：文件里没有可用的方案（不是启动中心方案文件）', true);
        const now = new Date(), pad = n => String(n).padStart(2, '0');
        const stamp = `${pad(now.getMonth() + 1)}${pad(now.getDate())} ${pad(now.getHours())}${pad(now.getMinutes())}`;
        const names = su.schemes.map(s => s.name), next = mtClone(su.schemes);
        for (let i = list.length - 1; i >= 0; i--) {
            const s = list[i]; const base = (s.name || '').trim() || `导入方案 ${stamp}`; let name = base;
            if (names.includes(name)) { name = `${base}-导入${stamp}`; let n = 2; while (names.includes(name)) name = `${base}-导入${stamp}(${n++})`; }
            names.push(name); next.unshift({ ...s, name, config:{ ...s.config, steps:s.config.steps || [] } });
        }
        await mtSaveSchemes(next, `导入 ${list.length} 份方案`);
    } catch (error) { mtToast('方案导入失败（文件损坏或不是启动中心方案文件）：' + error.message, true); }
}

// ---------- 运行 ----------
async function mtRunStartup() {
    if (su.isRunning || mt.busy) return mtToast('启动流程正在提交或已运行', true);
    const target = mt.target, generation = mt.generation, config = su.config;
    const current = () => target === mt.target && generation === mt.generation && config === su.config && mtTargetReady(target);
    if (!target || !config || !current()) return;
    const registerError = mtValidateRegisterSteps(config.steps), launchError = mtUnsupportedBgiLaunchError(config.steps);
    if (registerError || launchError) return mtToast(registerError || launchError, true);
    mt.busy = true; mtRenderStartupRun();
    let reply;
    try {
        if (su.dirty) await mtSaveConfig();
        if (!current()) return;
        if (su.dirty) return mtToast('启动流程尚未确认保存，已取消执行', true);
        reply = await mtOperate('startup.run', undefined, { target, stillCurrent:current, label:'立即执行启动流程',
            onStage:(...args)=>{if(current())mtStageBar(...args);}, waitBudget:4000 });
    } finally {
        mt.busy = false;
        if (mt.active && mt.tab === 'startup') mtRenderStartupRun();
    }
    if (!current()) return;
    if (reply.status === 'accepted') mtStageBar('accepted', '启动流程已受理；是否已开始或完成，以执行端显示的运行状态为准。');
    await mtPollStartup(); if (current()) mtRenderStartupRun();
}
async function mtCancelStartup() {
    const reply = await mtOperate('startup.cancel', undefined, { label:'停止启动流程', allowWhilePending:true, onStage:mtStageBar });
    if (reply.status !== 'accepted' && reply.status !== 'ok') mtToast('停止请求未确认：' + (reply.message || ''), true);
    setTimeout(mtPollStartup, 800);
}
async function mtAnswerPrompt(runtimeId, yes, source) {
    if (su.triggerStale) return mtToast('执行端状态未确认，请刷新后操作', true);
    const reply = await mtOperate((source === 'taskCenter' || su.prompts.find(p => mtPick(p, 'runtimeId') === runtimeId && mtPick(p, 'source') === 'taskCenter')) ? 'task.prompt.answer' : 'startup.prompt.answer', { runtimeId, yes }, { label:`人工确认选择「${yes ? '是' : '否'}」`, onStage:mtStageBar });
    if (reply.status !== 'ok') mtToast(reply.message || '人工确认未送达', true);
    mtPollStartup();
}
async function mtCancelTrigger(runtimeId, text, source = 'startup', runId = '') {
    if (su.triggerStale) return mtToast('执行端状态未确认，请刷新后操作', true);
    const effect = source === 'taskCenter' ? '依赖此监听的分流可能需要核对，本次取消不删除配置。' : '不影响其他触发实例。';
    if (!confirm(`取消触发器「${text}」？${effect}`)) return;
    const reply = await mtOperate(source === 'taskCenter' ? 'task.trigger.cancel' : 'startup.trigger.cancel',
        source === 'taskCenter' ? { runtimeId, runId } : runtimeId, { label:'取消触发器', onStage:mtStageBar });
    if (reply.status !== 'ok') mtToast(reply.message || '取消未完成', true);
    mtPollStartup();
}
async function mtClearRunStates() {
    const reply = await mtOperate('startup.runStates.clear', undefined, { label:'清除路径显示' });
    if (reply.status === 'ok') { su.states.clear(); su.statusSig = ''; mtRenderStartupLive(); mtRenderInspector(); } else mtToast(reply.message || '清除未完成', true);
}
/** 开机自启动：与 PC 监控端相同，携带读取时的修订；远程不能代替执行端账户确认 UAC，无权限时执行端明确返回失败。 */
async function mtSaveAutoLaunch(enabled, mode) {
    su.autoLaunchSaving = true;
    const reply = await mtOperate('startup.autoLaunch.save', { enabled, modeIndex:mode }, { expectedRevision:su.autoLaunch?.revision, label:'修改开机自启动' });
    su.autoLaunchSaving = false;
    if (reply.status === 'ok') { su.autoLaunch = { enabled, mode, revision:reply.revision || su.autoLaunch.revision }; mtToast('执行端开机自启动设置已应用。'); }
    else mtToast('开机自启动' + (reply.status === 'unknown' ? '结果未确认：' : '未修改：') + (reply.message || '') + '；请读取最新启动设置核对。', true);
    mtRenderStartupRun(true);
}
