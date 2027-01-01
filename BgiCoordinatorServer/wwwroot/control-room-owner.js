// 本人档案和编排的视图入口；房间控制权限与本人授权保持分离。
(() => {
    const e = value => escapeHtml(value);
    const pick = (obj, key) => obj?.[key] ?? obj?.[key[0].toUpperCase() + key.slice(1)];
    const pendingKey = 'bgi.room.owner.pending.v1';
    const targetKey = t => JSON.stringify([t.uid, t.instanceId, t.machineId || '']);
    const pending = (() => { try { return JSON.parse(localStorage.getItem(pendingKey) || '{}') || {}; } catch { return {}; } })();
    const persist = () => { try { localStorage.setItem(pendingKey, JSON.stringify(pending)); } catch {} };
    const operationId = (identity, operation, requestId) => {
        const prefix = pick(pick(identity,'roomRequestPrefixes'),mtRoomOperationKind(operation));
        if (!prefix) throw new Error('执行端尚未提供此房间操作的回执合同。');
        return prefix + requestId;
    };
    function makeAdapter(target, identity, send, ready, onMessage) {
        const key = targetKey(target);
        const read = async (operation, payload, options = {}) => {
            if (!ready()) throw new Error('原执行端连接未确认，请重新核对。');
            const reply = await send(target, operation, payload, options);
            if (operation === 'operation.get') {
                if (pending[key]?.id===payload && reply.operationId===payload && ['ok','rejected'].includes(reply.status)) { delete pending[key];persist(); }
                return reply;
            }
            if (reply.status !== 'ok') throw new Error(reply.message || '执行端未返回数据');
            return reply;
        };
        async function reconcile() {
            const item = pending[key];
            if (!item || !ready()) return null;
            try {
                const reply = await send(target, 'operation.get', item.id, {});
                if (reply.operationId === item.id && (['ok','rejected'].includes(reply.status) || reply.status==='unknown' && pick(reply.data,'recoveryCleared')===true)) {
                    if (pending[key]?.id === item.id) { delete pending[key]; persist(); }
                    return reply;
                }
                return { ...reply, status:reply.status === 'accepted' ? 'accepted' : 'unknown' };
            } catch (error) { return {status:'unknown',message:error.message}; }
        }
        async function operate(operation, payload, options = {}) {
            if (!ready()) return {status:'rejected',message:'原执行端连接未确认，未提交。'};
            const track = mtDurable(operation,payload) && !options.allowWhilePending;
            const stage = options.onStage || (() => {});
            if (track && pending[key]) {
                const checked = await reconcile();
                if (pending[key]) return {status:'blocked',message:'上次房间操作仍未确认；本次未发送。'};
                if (checked) return {status:'blocked',message:'上次操作已核对，请重新读取配置后再次确认。'};
            }
            const requestId = options.requestId || newRequestId();
            let id;
            if (track) {
                id = operationId(identity,operation,requestId);
                pending[key] = {id,operation,label:options.label || operation,at:Date.now()}; persist();
            }
            stage('sent','已发送，等待执行端确认。');
            let reply;
            try { reply = await send(target,operation,payload,{...options,requestId}); }
            catch (error) {
                if (track && !error.unconfirmed && pending[key]?.id === id) { delete pending[key]; persist(); }
                return { status:error.unconfirmed?'unknown':'rejected',message:error.message,operationId:error.unconfirmed?id:undefined };
            }
            if (track && (reply.operationId && reply.operationId !== id || reply.status==='ok' && reply.operationId!==id)) return {status:'unknown',message:'原回执编号缺失或不匹配，未确认。',operationId:id};
            if (track && reply.status === 'accepted') {
                if (reply.operationId !== id) return {status:'unknown',message:'执行端受理编号不匹配，未确认。',operationId:id};
                stage('accepted','已受理；正在等待终态。');
                const deadline = Date.now() + (options.waitBudget || 12000);
                while (ready() && Date.now() < deadline) {
                    await new Promise(r=>setTimeout(r,700));
                    if (!ready()) break;
                    const state = await reconcile();
                    if (state && ['ok','rejected'].includes(state.status)) return state;
                    if (state?.status === 'unknown') return {...state,operationId:id};
                }
                return {status:'accepted',message:'已受理，终态尚未确认；不会重发。',operationId:id};
            }
            if (track && ['ok','rejected','denied'].includes(reply.status) && pending[key]?.id === id) { delete pending[key]; persist(); }
            stage(reply.status==='ok'?'done':reply.status==='unknown'?'unknown':'failed',reply.message || '执行端已回复');
            return reply;
        }
        return {target:{...target,requestPrefixes:pick(identity,'roomRequestPrefixes')},read,operate,ready,onMessage,reconcile,
            pending:()=>pending[key],acknowledgeUnknown:()=>{if(pending[key]){delete pending[key];persist();}},operationId:(operation,requestId)=>operationId(identity,operation,requestId)};
    }
    function mount(host, options) {
        let chosen = null, identity = null, adapter = null, inner = null, disposed = false, generation = 0;
        let mode = options.mode || 'profiles';
        const modes = [['profiles','房间档案'],['orchestration','任务编排'],['special','联机房间操作'],['execution','房间执行设置'],['holders','小号管理'],['groupConfig','编辑配置组'],['logs','日志备份'],['avatar','成员头像']];
        let content;
        const message = text => { const status=host.querySelector('[data-owner-status]'); if(status)status.textContent=text || ''; options.onMessage?.(text); };
        const current = () => !!chosen && options.ready(chosen) && !disposed;
        const getTargets = () => options.targets().filter(t => t?.instanceId && t?.machineId && !t.isObserver);
        const shell = () => {
            const targets = getTargets();
            host.innerHTML = `<div class="room-owner-head"><label>本人执行端<select data-owner-target><option value="">选择执行端</option>${targets.map(t=>`<option value="${e(targetKey(t))}" ${chosen&&targetKey(t)===targetKey(chosen)?'selected':''}>${e(t.name || t.uid)} · ${e(t.uid)} · ${e(t.local?'本机':t.roomLabel || t.instanceId.slice(0,8))}${t.online?'':'（待确认）'}</option>`).join('')}</select></label><button class="btn btn-secondary" data-owner-refresh>刷新</button>${modes.map(([id,label])=>`<button type="button" class="btn btn-secondary" data-owner-mode="${id}" aria-pressed="${mode===id}">${label}</button>`).join('')}</div><p class="room-owner-status note" data-owner-status role="status"></p><div data-owner-content></div>`;
            content = host.querySelector('[data-owner-content]');
            host.querySelector('[data-owner-target]').onchange = async ev => { chosen = targets.find(t=>targetKey(t)===ev.target.value)||null; options.onSelect?.(chosen?targetKey(chosen):''); await load(); };
            host.querySelector('[data-owner-refresh]').onclick = () => { if(chosen)chosen=getTargets().find(t=>targetKey(t)===targetKey(chosen))||chosen;load(); };
            host.querySelectorAll('[data-owner-mode]').forEach(button=>button.onclick=()=>{
                if(mode!==button.dataset.ownerMode){mode=button.dataset.ownerMode;load();}
            });
        };
        async function load() {
            const epoch=++generation;
            inner?.dispose?.();inner=null; shell();
            if (!chosen) { content.textContent='请选择自己的执行端。网页房间密码不代表个人授权。'; return; }
            if (!current()) { content.textContent='原执行端暂不可用，不能编辑房间配置。';return; }
            try {
                const reply=await options.send(chosen,'web.identity',undefined,{});
                if (disposed || epoch!==generation) return;
                identity=reply.data;
                if(reply.status!=='ok'||pick(identity,'instanceId')!==chosen.instanceId||pick(identity,'machineId')!==chosen.machineId||!pick(identity,'isExecutor')) throw new Error('执行端身份未确认。');
                if(!pick(identity,'owner')) {
                    content.innerHTML='<section class="panel"><h3>本人授权</h3><p class="note">请在自己的执行端助手设置中生成网页授权码。房间密码不等于本人授权。</p><label>授权码<input data-owner-code autocomplete="off"></label><button class="btn btn-primary" data-owner-authorize>确认授权</button></section>';
                    content.querySelector('[data-owner-authorize]').onclick=async ev=>{
                        const code=content.querySelector('[data-owner-code]').value.trim(); if(!code||!current())return;
                        ev.target.disabled=true;
                        try { const r=await options.send(chosen,'web.authorize',undefined,{extra:{code,label:'耕地机网页'}});
                            if(epoch!==generation||disposed)return;
                            if(r.status!=='ok'||!r.data?.browserId||!r.data?.secret)throw new Error(r.message||'授权失败');
                            mtSaveCredential(chosen,{browserId:r.data.browserId,secret:r.data.secret,uid:chosen.uid});await load();
                        }catch(error){message(error.message);ev.target.disabled=false;}
                    };return;
                }
                adapter=makeAdapter(chosen,identity,options.send,()=>current()&&epoch===generation&&!!pick(identity,'owner')&&(chosen.local||!!mtCredentialFor(chosen)),message);
                if(adapter.pending()) {
                    message('上次房间操作尚未核对。请使用「核对上次操作」，不会重发。');
                }
                const target = chosen;
                const baseAdapter = adapter;
                const scoped = {...adapter, memberUid:options.memberUid, reconcile:async ()=>{
                    try {return await baseAdapter.reconcile();} finally {if(!disposed&&epoch===generation)renderPendingAction();}
                }, acknowledgeUnknown:()=>{baseAdapter.acknowledgeUnknown();if(!disposed&&epoch===generation)renderPendingAction();},
                    members:()=>options.members?.(target)||[], selectedUids:()=>options.selectedUids?.(target)||[],
                    roomCode:()=>options.roomCode?.(target)||'', operate:async (...args)=>{
                        try { return await baseAdapter.operate(...args); }
                        finally { if(!disposed&&epoch===generation)renderPendingAction(); }
                    }};
                let mounted;
                if (mode==='special') {
                    if(!pick(identity,'capabilities')?.includes('roomSpecialWebV1') || !window.webRoomSpecial)
                        throw new Error('此执行端未提供网页联机房间操作。');
                    const expectedRoom = scoped.roomCode();
                    if(!expectedRoom)throw new Error('请先确认目标执行端在网页已连接的房间中。');
                    const ready = () => baseAdapter.ready() && scoped.roomCode() === expectedRoom;
                    mounted=window.webRoomSpecial.mount(content,{...scoped, ready, read:async (...args)=>{
                        const r=await baseAdapter.read(...args);
                        const room=pick(r.data,'roomCode');
                        if(!ready()||expectedRoom&&room&&room!==expectedRoom)throw new Error('执行端所在房间已变化，请重新打开。');
                        return r;
                    }});
                } else if (mode==='execution') {
                    if(!pick(identity,'capabilities')?.includes('roomExecutionWebV1') || !window.webRoomExecution)
                        throw new Error('此执行端未提供网页房间执行设置。');
                    mounted=window.webRoomExecution.mount(content,scoped);
                } else if (mode==='groupConfig') {
                    if(!pick(identity,'capabilities')?.includes('roomGroupConfigWebV1') || !window.webRoomGroupConfig)
                        throw new Error('此执行端未提供网页配置组编辑。');
                    mounted=window.webRoomGroupConfig.mount(content,scoped);
                } else if (mode==='avatar') {
                    if(!pick(identity,'capabilities')?.includes('roomAvatarWebV1') || !window.webRoomAvatar)
                        throw new Error('此执行端未提供网页头像编辑。');
                    mounted=window.webRoomAvatar.mount(content,scoped);
                } else if (mode==='holders') {
                    if(!pick(identity,'capabilities')?.includes('roomHoldersWebV1') || !window.webRoomHolderTools)
                        throw new Error('此执行端未提供网页小号管理。');
                    mounted=window.webRoomHolderTools.mount(content,scoped);
                } else if (mode==='logs') {
                    if(!pick(identity,'capabilities')?.includes('roomLogsWebV1') || !window.webRoomLogTools)
                        throw new Error('此执行端未提供网页登录备份。');
                    mounted=window.webRoomLogTools.mount(content,scoped);
                } else if (mode==='orchestration') {
                    if(!pick(identity,'capabilities')?.includes('roomOrchestrationV1'))throw new Error('此执行端未提供网页编排。');
                    mounted=window.roomOrchestration.mount(content,adapter);
                } else if(pick(identity,'capabilities')?.includes('roomProfilesV1')) mounted=await mountProfiles(content,adapter);
                else throw new Error('此执行端未提供网页房间档案。');
                if(epoch!==generation||disposed){mounted?.dispose?.();return;}
                inner=mounted;
                function renderPendingAction() {
                    const existing=host.querySelector('[data-owner-pending]');
                    if(!baseAdapter.pending()){existing?.remove();return;}
                    if(existing)return;
                    const controls=document.createElement('div');controls.dataset.ownerPending='';controls.className='room-owner-actions';
                    const b=document.createElement('button');b.type='button';b.className='btn btn-secondary';b.textContent='核对上次操作';
                    controls.append(b);host.querySelector('.room-owner-head').after(controls);
                    b.onclick=async()=>{
                        b.disabled=true;
                        try {
                            const r=await baseAdapter.reconcile();
                            if(disposed||epoch!==generation)return;
                            message(r?.message||'尚未确认');
                            if(!baseAdapter.pending()){controls.remove();inner?.refresh?.();return;}
                            if(r?.status==='unknown'&&r.operationId===baseAdapter.pending()?.id&&!controls.querySelector('[data-release]')){
                                const release=document.createElement('button');release.type='button';release.className='btn btn-secondary';release.textContent='已人工核对';release.dataset.release='';
                                release.onclick=()=>{if(confirm('请先核对执行端实际状态。解除待核对不会认定原操作成功或失败，也不会重发。确认继续？')){baseAdapter.acknowledgeUnknown();renderPendingAction();}};
                                controls.append(release);
                            }
                        } finally { b.disabled=false; }
                    };
                }
                renderPendingAction();
            } catch(error) { if(epoch===generation&&!disposed) message(error.message); }
        }
        const initial = getTargets();
        chosen = initial.find(t=>targetKey(t)===options.initialTargetKey) || (!options.initialTargetKey
            ? initial.find(t=>t.local&&t.online) || (initial.filter(t=>t.mine&&t.online).length===1 ? initial.find(t=>t.mine&&t.online) : null) : null) || null;
        void load();
        let renewing=false;
        return {refresh:()=>{
            if(disposed||renewing)return;
            const desired=chosen?targetKey(chosen):options.initialTargetKey;
            const candidate=desired&&getTargets().find(t=>targetKey(t)===desired&&options.ready(t));
            if((!chosen||!current())&&candidate){renewing=true;chosen=candidate;void load().finally(()=>{renewing=false;});return;}
            if(!current()&&inner){
                inner.refresh?.();
                message(host.querySelector('[name=mainOnlineWaitSeconds]')?'执行端已断开，以下团购信息仅供查看历史，等待重新连接。':'原执行端状态待核对。');
            }else if(!chosen){const select=host.querySelector('[data-owner-target]');if(select&&select.options.length!==getTargets().length+1)shell();}else inner?.refresh?.();
        },dispose:()=>{disposed=true;generation++;inner?.dispose?.();}};
    }
    const roomTypes = [['auto','自动（默认）'],['hoeing','锄地'],['purchase','团购'],['pot','罐子'],['chuansan','传三']];
    const roomTypeName = type => roomTypes.find(([key])=>key===type)?.[1] || '类型待确认';
    const validRoomType = type => roomTypes.some(([key])=>key===type);
    const memberUids = value => [...new Set(value.split(/[,，\s]+/).filter(Boolean))];
    const waitLabels = [
        ['mainOnlineWaitSeconds','主号未上线顺延'], ['finalOnlineWaitSeconds','主号最终上线'],
        ['holderPreparationWaitSeconds','小号准备上线'], ['gatheringRecoveryWaitSeconds','集合阶段小号恢复']
    ];
    const settingsField = {pot:'potSettings',chuansan:'chuanSanSettings',purchase:'purchaseSettings'};

    function createSettingsFields(type, initial, selfUid, onEdit) {
        const fieldset=document.createElement('fieldset');
        fieldset.className='room-owner-settings-fields';
        const chuan=type==='chuansan', pot=type==='pot';
        const role=chuan?'mainUids':'holderUids';
        const roleLabel=chuan?'传三主号':pot?'采集小号':'占位小号';
        const check=(name,label,defaultValue=false)=>`<label class="room-owner-check"><input type="checkbox" name="${name}" ${((pick(initial,name)??defaultValue)===true)?'checked':''}>${label}</label>`;
        const integer=(name,label,min,defaultValue='')=>`<label>${label}<input type="number" inputmode="numeric" name="${name}" min="${min}" max="2147483647" step="1" value="${e(pick(initial,name)??defaultValue)}"></label>`;
        const limit=`<label>每位主号本次采集上限<select name="limit">${[1,2,3,4,5,6].map(n=>`<option value="${n}">${n} 个世界</option>`).join('')}</select></label>`;
        const shortRoute=typeof pick(initial,'shortRouteMode')==='boolean';
        fieldset.innerHTML=`<legend>${roleLabel}与运行选项</legend><div class="room-owner-pool" role="group" aria-label="${roleLabel}"></div>
            <p class="note" data-settings-roles role="status"></p>
            ${chuan?`<div class="room-owner-settings-counts"><label>每组小号<select name="holdersPerGroup"></select></label>${integer('holderWorlds','本次小号世界数',1,30)}</div>
                ${check('mainWorlds','优先打主号世界')}${check('holdersFollow','小号参与跟跑')}
                <p class="note">关闭跟跑时小号只参与组队并待机。</p>
                ${check('prepareNext','提前准备下一组小号')}${check('stopOnAllExp','基于所有经验判断停止锄地')}`
            :pot?`${check('mainWorlds','采集主号世界',true)}${check('holderWorlds','采集小号世界',true)}${limit}`
            :`<div class="room-owner-settings-counts">${waitLabels.map(([k,label])=>integer(k,label+'（秒）',0)).join('')}</div>
                ${shortRoute?`${check('shortRouteMode','短线调试模式（全房）')}<p class="note">从各主号下一轮起只跑 1 条采集线，保留占位和交接。</p>`
                    :'<p class="note">当前协调服务器未确认支持短线调试，保存其他选项不会更改该开关。</p>'}`}`;
        const input=name=>fieldset.querySelector(`[name="${name}"]`);
        const pool=fieldset.querySelector('.room-owner-pool');
        const feedback=fieldset.querySelector('[data-settings-roles]');
        let roster=[], selected=pick(initial,role) || (initial==null&&chuan?[selfUid]:[]);
        let groupSize=pick(initial,'holdersPerGroup')??1;
        if(pot)input('limit').value=String(pick(initial,'limit')??6);
        const picks=()=>[...pool.querySelectorAll('input')].filter(row=>row.checked).map(row=>row.value);
        const integerValue=(name,min)=>{
            const value=input(name).value;
            const n=Number(value);
            if(!/^\d+$/.test(value)||!Number.isInteger(n)||n<min||n>2147483647)return null;
            return n;
        };
        function validation() {
            const checked=picks();
            if(chuan){
                if(checked.length<1||checked.length>3)return '请从本房成员中选择 1～3 个主号。';
                if(integerValue('holderWorlds',1)==null)return '本次小号世界数须为正整数。';
            }else if(roster.length<=checked.length)return '请至少保留 1 个主号。';
            else if(pot){
                if(!input('mainWorlds').checked&&!input('holderWorlds').checked)return '请至少选择一种采集世界。';
                if(!input('mainWorlds').checked&&!checked.length)return '只采小号世界时，请至少勾选一个小号。';
            }else {
                if(checked.length<3)return '请选择至少 3 个不同的占位小号。';
                if(waitLabels.some(([key])=>integerValue(key,0)==null))return '四项等待时间均须为非负整数秒。';
            }
            return '';
        }
        function showRoles() {
            const count=picks().length;
            if(chuan){
                const select=input('holdersPerGroup'), allowed=Math.min(3,Math.max(1,4-count));
                groupSize=Math.min(allowed,Math.max(1,Number(select.value)||groupSize));
                if(select.options.length!==allowed)select.replaceChildren(...Array.from({length:allowed},(_,i)=>new Option(String(i+1),String(i+1))));
                select.value=String(groupSize);
            }
            const issue=validation();
            const worlds=chuan?integerValue('holderWorlds',1):null;
            const summary=chuan?`${count} 主 + ${groupSize} 小${worlds==null?'':` · 计划 ${Math.floor(worlds/groupSize)} 整组${worlds%groupSize?`，剩余 ${worlds%groupSize} 不足一组` : ''}`}`
                :`${roster.length-count} 个主号 · ${count} 个小号`;
            feedback.textContent=issue?`${summary} · ${issue}`:summary;
            feedback.classList.toggle('error',!!issue);
        }
        fieldset.oninput=()=>{showRoles();onEdit();};
        return {fieldset,
            setMembers(members) {
                if(pool.childElementCount)selected=picks();
                roster=members;
                pool.replaceChildren(...members.map(({uid,name})=>{
                    const label=document.createElement('label'), box=document.createElement('input');
                    box.type='checkbox';box.name=role;box.value=uid;box.checked=selected.includes(uid);
                    label.append(box, name&&name!==uid?`${name} · ${uid}`:uid);
                    return label;
                }));
                showRoles();
            },
            read() {
                const issue=validation();
                if(issue)throw new Error(issue);
                const checked=picks();
                if(chuan){
                    // Preserve the existing main order when only running options are changed.
                    const mains=(pick(initial,'mainUids')||[]).filter(uid=>checked.includes(uid));
                    mains.push(...checked.filter(uid=>!mains.includes(uid)));
                    return {mainUids:mains,holdersPerGroup:groupSize,holderWorlds:integerValue('holderWorlds',1),mainWorlds:input('mainWorlds').checked,
                        holdersFollow:input('holdersFollow').checked,prepareNext:input('prepareNext').checked,stopOnAllExp:input('stopOnAllExp').checked};
                }
                if(pot)return {holderUids:checked,mainWorlds:input('mainWorlds').checked,holderWorlds:input('holderWorlds').checked,limit:Number(input('limit').value)};
                return {holderUids:checked,...Object.fromEntries(waitLabels.map(([key])=>[key,integerValue(key,0)])),
                    ...(shortRoute?{shortRouteMode:input('shortRouteMode').checked}:{})};
            }
        };
    }
    async function mountProfiles(host, adapter) {
        let closed=false, data=null, revision='', selected=null, mobileEditing=false, saving=false, dirty=false, codeTimer=null, codeGeneration=0;
        let refreshAvailability=()=>{};
        const message=text=>adapter.onMessage?.(text);
        const refresh=async()=>{
            if(closed||saving||dirty||!adapter.ready())return;
            try {const reply=await adapter.read('room.profiles.get'); if(closed)return;data=reply.data;revision=reply.revision||pick(data,'revision')||'';selected=selected||pick(data,'activeProfileId')||null;draw();}
            catch(error){message(error.message);}
        };
        function draw(){
            if(closed||!data)return;
            clearTimeout(codeTimer);
            const rooms=pick(data,'profiles')||[], active=pick(data,'activeProfileId');
            const room=rooms.find(r=>pick(r,'id')===selected)||null;
            const p=k=>pick(room,k), locked=!!(p('isLocalRoom')||p('isActiveRoom'));
            const standalone=!!pick(data,'standaloneMode'), supportsSettings=pick(data,'roomSettingsVersion')===1;
            const suppliedMax=pick(data,'maxProfiles'), maxProfiles=Number.isInteger(suppliedMax)&&suppliedMax>0?suppliedMax:5;
            const canEdit=()=>!closed&&adapter.ready()&&!!pick(data,'canEdit')&&!adapter.pending()&&!saving;
            const selfUid=pick(data,'playerUid');
            const storedType=validRoomType(p('roomType'))?p('roomType'):'auto';
            const expectedPlayers=[1,2,3,4].includes(p('expectedPlayers'))?p('expectedPlayers'):4;
            host.innerHTML=`<div class="room-owner-profiles ${mobileEditing?'room-owner-editing':''}">
                <section class="panel room-owner-list"><h3>房间档案</h3><p class="note">执行端独立保存 · ${rooms.length}/${maxProfiles}</p>
                    ${rooms.map(r=>`<button type="button" class="room-owner-item ${pick(r,'id')===selected?'selected':''}" data-profile="${e(pick(r,'id'))}">
                        <b>${e(pick(r,'name'))}</b><small>${e(pick(r,'roomCode'))} · ${e(pick(r,'serverUrl'))}</small>
                        <small>${pick(r,'isActiveRoom')?(pick(data,'activeRoomConfirmed')?'当前登录 · ':'活动档案（连接待核对） · '):''}${pick(r,'isLocalRoom')?'本机房间 · ':''}${roomTypeName(pick(r,'isArtifactsPurchase')?'purchase':pick(r,'roomType'))}</small></button>`).join('')}
                    <button type="button" class="btn btn-secondary" data-add>＋ 添加房间</button></section>
                <form class="panel room-owner-form">
                    <button type="button" class="btn btn-secondary room-owner-back" data-profile-back>‹ 房间列表</button>
                    <h3>${room?'编辑房间':'添加房间'}</h3>
                    <label>档案名称<input name="name" required maxlength="64" value="${e(p('name')||'')}"></label>
                    <label>备注<input name="note" maxlength="256" value="${e(p('note')||'')}"></label>
                    <label>服务器地址<input name="serverUrl" required type="url" ${locked?'readonly':''} value="${e(p('serverUrl')||pick(data,'defaultServerUrl')||'')}"></label>
                    <label>房间号<input name="roomCode" maxlength="${p('preserveRoomCode')?128:6}" ${locked?'readonly':''} value="${e(p('roomCode')||'')}"></label>
                    <label>房间密码<input name="password" type="password" autocomplete="new-password" maxlength="128" placeholder="${room?'留空保留原密码':'请输入房间密码'}"></label>
                    <label>成员 UID（逗号分隔）<input name="memberUids" ${locked?'readonly':''} value="${e((p('memberUids')||[selfUid]).filter(Boolean).join(', '))}"></label>
                    <label>房间类型<select name="roomType">${roomTypes.map(([value,label])=>`<option value="${value}" ${!room&&!supportsSettings&&value==='chuansan'?'disabled':''}>${label}</option>`).join('')}</select></label>
                    <p class="note" data-room-type-status role="status"></p>
                    <label>预期开锄人数<select name="expectedPlayers">${[1,2,3,4].map(n=>`<option value="${n}" ${n===expectedPlayers?'selected':''}>${n}</option>`).join('')}</select></label>
                    <p class="note">${locked?'本机／当前房间的连接信息在执行端设置中维护。':'已有房间填写房号；新建房间由服务器确认房号。'}</p>
                    <div data-room-settings></div><fieldset class="room-owner-settings-fields" data-room-waiting hidden></fieldset>
                    <p class="note" data-room-purchase-view hidden></p>
                    <div class="room-owner-actions"><button type="submit" class="btn btn-primary" data-save-profile>${room?'保存档案':'保存已有房间'}</button>
                        ${!room?'<button type="button" class="btn btn-secondary" data-create>建房并保存</button>':''}
                        ${room&&p('canRemove')?'<button class="btn btn-secondary danger" type="button" data-remove>移除本机档案</button>':''}
                        ${room&&p('id')!==active?'<button type="button" class="btn btn-secondary" data-switch>切换执行端房间</button>':''}</div>
                </form></div>`;
            const form=host.querySelector('form'), field=name=>form.elements[name];
            const roomType=field('roomType'), members=field('memberUids'), code=field('roomCode');
            const typeStatus=form.querySelector('[data-room-type-status]'), box=form.querySelector('[data-room-settings]');
            const waitingBox=form.querySelector('[data-room-waiting]'), viewSummary=form.querySelector('[data-room-purchase-view]');
            const saveProfile=form.querySelector('[data-save-profile]'), create=form.querySelector('[data-create]');
            const remove=form.querySelector('[data-remove]'), sw=form.querySelector('[data-switch]');
            const add=host.querySelector('[data-add]'), back=form.querySelector('[data-profile-back]');
            const originalMembers=JSON.stringify(memberUids(members.value));
            let snapshot=null, settingsRevision='', confirmedType=null, editor=null, editorKey='', editorMembers='', nicknameChanges=new Map(), roleDirty=false;
            let waitingEditor=null, sharedDirty=false, profileDirty=false, reading=false, calculated='';
            const mark=()=>{dirty=sharedDirty||profileDirty;};
            roomType.value=storedType;
            const originalType=()=>confirmedType||storedType;
            const typeChanged=()=>roomType.value!==originalType();
            const connectionChanged=()=>room&&(
                field('serverUrl').value.trim()!==p('serverUrl')||code.value.trim()!==p('roomCode')||field('password').value!==''
                ||JSON.stringify(memberUids(members.value))!==originalMembers);
            const liveType=()=>roomType.value==='auto'&&!typeChanged()
                ? pick(snapshot,'effectiveRoomType')||(p('isArtifactsPurchase')?'purchase':'auto') : roomType.value;
            const matching=()=>!!snapshot&&!typeChanged()&&!connectionChanged();
            const savedEditor=()=>matching()&&Object.hasOwn(settingsField,liveType())&&!!pick(snapshot,settingsField[liveType()]);
            const canSaveShared=()=>canEdit()&&savedEditor()&&pick(snapshot,'canEdit')===true&&!profileDirty&&!reading;
            const canEditWaiting=()=>!typeChanged()&&!connectionChanged()&&(standalone||!supportsSettings
                ? p('canEditPurchaseWaitingTask')===true : matching()&&pick(snapshot,'canEditPurchaseWaitingTask')===true);
            const connectedForm=()=>!closed&&form.isConnected&&adapter.ready();

            function updateControls() {
                const enabled=canEdit();
                for(const name of ['name','note','serverUrl','roomCode','memberUids','expectedPlayers'])field(name).disabled=!enabled||sharedDirty;
                field('password').disabled=!enabled||locked||sharedDirty;
                roomType.disabled=!enabled||sharedDirty||standalone||!!room&&(!snapshot||connectionChanged());
                field('expectedPlayers').closest('label').hidden=Object.hasOwn(settingsField,liveType());
                saveProfile.disabled=!enabled||sharedDirty;
                if(create)create.disabled=!enabled||!pick(data,'canCreate');
                if(remove)remove.disabled=!enabled||dirty;
                if(sw)sw.disabled=!enabled||!pick(data,'canSwitch')||dirty;
                add.disabled=!enabled||rooms.length>=maxProfiles;
                back.disabled=saving;
                waitingBox.disabled=!enabled||sharedDirty||!canEditWaiting();
                const refreshShared=box.querySelector('[data-settings-read]');
                if(refreshShared)refreshShared.disabled=!adapter.ready()||saving||reading||!!connectionChanged();
                const saveShared=box.querySelector('[data-settings-save]');
                if(saveShared)saveShared.disabled=!canSaveShared()||!sharedDirty;
                if(editor)editor.fieldset.disabled=editorKey.startsWith('existing:')?!canSaveShared():!enabled;
            }
            refreshAvailability=updateControls;
            function drawSettings(){
                const type=liveType(), createFields=!room&&supportsSettings&&(type==='pot'||type==='chuansan');
                const converting=!!snapshot&&typeChanged()&&type==='chuansan';
                const initial=!typeChanged()&&Object.hasOwn(settingsField,type)?pick(snapshot,settingsField[type]):null;
                const key=initial?'existing:'+type+':'+settingsRevision:converting?'conversion:chuansan':createFields?'create:'+type:'';
                // A locally remembered display type alone never makes shared settings writable.
                if(editorKey!==key){
                    editor=null;editorMembers='';editorKey=key;nicknameChanges.clear();roleDirty=false;
                    box.replaceChildren();
                    if(key){
                        box.className='panel room-owner-settings';
                        box.innerHTML=`<h3>${roomTypeName(type)}设置</h3><p class="note">${type==='pot'?'罐子使用至冬「盗罐者」线路。':type==='chuansan'?'主号共同执行「传奇（4人）」；账号池和启动器在 PC 端管理。':'每轮 1 主 3 小，未勾选的成员为主号。'} 本设置影响全房，保存不会发起新的任务请求。</p>
                            ${initial?'<p class="note" data-settings-edit-note></p><div class="room-owner-actions"><button type="button" class="btn btn-primary" data-settings-save>保存共享设置</button><button type="button" class="btn btn-secondary" data-settings-read>重新读取</button></div>':'<p class="note">设置随指定房型保存。</p>'}`;
                        editor=createSettingsFields(type,initial,selfUid,()=>{
                            if(initial){sharedDirty=true;roleDirty=true;}else profileDirty=true;
                            mark();updateControls();
                        });
                        box.querySelector('p').after(editor.fieldset);
                        if(initial){
                            const nicknames=pick(snapshot,'gameNicknames');
                            if(nicknames && typeof nicknames==='object'){
                                const names=document.createElement('details'), summary=document.createElement('summary');
                                summary.textContent='游戏昵称白名单';names.append(summary);
                                for(const m of pick(snapshot,'members')||[]){
                                    const uid=pick(m,'uid'), label=document.createElement('label'), input=document.createElement('input');
                                    if(!uid)continue;
                                    const current=Object.hasOwn(nicknames,uid)?String(nicknames[uid]||''):'';
                                    label.textContent=`${pick(m,'name')||uid}（${uid}）`;
                                    input.maxLength=128;input.value=current;input.placeholder='留空取消白名单昵称';input.dataset.gameNickname=uid;
                                    input.oninput=event=>{
                                        event.stopPropagation();
                                        if(input.value.trim()===current)nicknameChanges.delete(uid);else nicknameChanges.set(uid,input.value);
                                        sharedDirty=roleDirty||nicknameChanges.size>0;mark();updateControls();
                                    };
                                    label.append(input); names.append(label);
                                }
                                editor.fieldset.append(names);
                            }
                            box.querySelector('[data-settings-read]').onclick=()=>void readSettings();
                            box.querySelector('[data-settings-save]').onclick=()=>{
                                if(!canSaveShared()||!sharedDirty)return;
                                try {
                                    if(roleDirty&&nicknameChanges.size)throw new Error('请分别保存共享参数和游戏昵称。重新读取后，每次修改其中一项。');
                                    const sharedSettings=nicknameChanges.size?{roomType:type,revision:settingsRevision,gameNicknames:Object.fromEntries(nicknameChanges)}
                                        :{roomType:type,revision:settingsRevision,[settingsField[type]]:editor.read()};
                                    void submit('room.profiles.save',{profileId:p('id'),sharedSettings},`保存 ${p('name')} 的${roomTypeName(type)}共享设置？修改影响该房全部成员。`,'保存共享设置');
                                }catch(error){message(error.message);editor.fieldset.querySelector('input')?.focus();}
                            };
                        }
                    }else box.className='';
                }
                if(editor){
                    const roster=key.startsWith('create:')?memberUids(members.value).filter(uid=>/^\d{1,16}$/.test(uid)).map(uid=>({uid}))
                        :pick(snapshot,'members').map(m=>({uid:pick(m,'uid'),name:pick(m,'name')}));
                    const rosterKey=JSON.stringify(roster);
                    if(editorMembers!==rosterKey){editorMembers=rosterKey;editor.setMembers(roster);}
                    const note=box.querySelector('[data-settings-edit-note]');
                    if(note)note.textContent=connectionChanged()?'连接资料已编辑，请先保存档案后重新读取共享设置。'
                        :profileDirty?'请先保存或取消尚未保存的档案修改。'
                        :pick(snapshot,'canEdit')!==true?'共享设置只读；执行端确认可编辑后请重新读取。':'';
                }
                const waitingVisible=type==='purchase'&&canEditWaiting()&&!!window.roomOrchestration?.purchaseWaitingEditor;
                waitingBox.hidden=!waitingVisible;
                if(waitingVisible&&!waitingEditor){
                    waitingBox.innerHTML='<legend>主号个人等待任务</legend>';
                    waitingEditor=window.roomOrchestration.purchaseWaitingEditor({host:waitingBox,profileId:p('id'),initial:p('purchaseWaitingTask')||{},
                        read:adapter.read,current:()=>connectedForm()&&!waitingBox.hidden,writable:canEdit(),changed:()=>{profileDirty=true;mark();drawSettings();}});
                }
                const view=type==='purchase'&&p('isActiveRoom')?pick(data,'purchaseView'):null;
                viewSummary.hidden=!view;
                if(view){
                    const prefix=pick(data,'purchaseViewHistorical')||!pick(data,'activeRoomConfirmed')?'团购历史（当前状态待确认）':'团购批次';
                    const owner=pick(view,'currentHostUid');
                    const state=pick(view,'ended')?'已结清':owner?'当前占位组服务 '+((pick(view,'activeRounds')||[]).map(r=>pick(r,'mainUid')).join('、')||owner):'等待轮次';
                    const until=pick(view,'waitUntilUtc');
                    viewSummary.textContent=[prefix,state,pick(view,'waitReason'),until?'截止 '+new Date(until).toLocaleString('zh-CN'):''].filter(Boolean).join(' · ');
                }
                updateControls();
            }
            async function readSettings(){
                if(!room||standalone||!p('hasPassword')||!connectedForm()||reading||saving||connectionChanged()
                    ||sharedDirty&&!confirm('放弃尚未保存的共享设置并重新读取？'))return;
                if(sharedDirty){sharedDirty=false;editorKey='refresh';mark();}
                reading=true;typeStatus.textContent='正在读取服务器房型和登记成员…';updateControls();
                try {
                    const r=await adapter.read('room.profiles.type',p('id'));
                    if(!connectedForm())return;
                    const serverType=pick(r.data,'roomType');
                    if(!validRoomType(serverType))throw new Error('服务端未确认房型，档案和共享设置未改动。');
                    const roster=pick(r.data,'members');
                    if(supportsSettings&&!(pick(r.data,'profileId')===p('id')&&pick(r.data,'roomCode')===p('roomCode')
                        &&Array.isArray(roster)&&roster.some(m=>pick(m,'uid')===selfUid)&&r.revision))
                        throw new Error('返回的房间、成员或修订未确认，未采用该设置。');
                    const previouslyChanged=typeChanged();
                    confirmedType=serverType;
                    if(!previouslyChanged)roomType.value=serverType;
                    snapshot=supportsSettings?r.data:null;
                    settingsRevision=supportsSettings?r.revision:'';
                    typeStatus.textContent=snapshot?(serverType==='auto'&&pick(snapshot,'effectiveRoomType')==='purchase'?'服务器已确认自动识别为团购。':'服务器房型：'+roomTypeName(serverType))
                        :'旧执行端仅提供房型查询，请更新后编辑共享设置。';
                }catch(error){if(connectedForm()){
                    snapshot=null;settingsRevision='';typeStatus.textContent=(error.message||'房间读取失败')+' ';
                    const retry=document.createElement('button');retry.className='btn btn-secondary';retry.type='button';retry.textContent='重试读取';
                    retry.onclick=()=>void readSettings();typeStatus.append(retry);
                }}finally{reading=false;if(connectedForm())drawSettings();}
            }
            const changeSelection=id=>{if(saving||dirty&&!confirm('放弃尚未保存的修改？'))return;selected=id;dirty=false;mobileEditing=true;draw();};
            back.onclick=()=>{if(saving||dirty&&!confirm('放弃尚未保存的修改？'))return;mobileEditing=false;dirty=false;draw();};
            host.querySelectorAll('[data-profile]').forEach(b=>b.onclick=()=>changeSelection(b.dataset.profile));
            add.onclick=()=>changeSelection(null);
            form.oninput=ev=>{
                if(ev.target.closest('[data-room-settings]')||ev.target.closest('[data-room-waiting]'))return;
                profileDirty=true;mark();drawSettings();
            };
            roomType.onchange=()=>{profileDirty=true;mark();drawSettings();};
            function deriveCode(){
                const before=code.value, epoch=++codeGeneration;
                if(before&&before!==calculated||p('preserveRoomCode'))return;
                clearTimeout(codeTimer);
                codeTimer=setTimeout(async()=>{
                    try {const r=await adapter.read('room.profiles.legacyCode',memberUids(members.value));
                        if(connectedForm()&&epoch===codeGeneration&&code.value===before){calculated=pick(r.data,'roomCode')||'';code.value=calculated;}
                    }catch{/* 不替换已有房间身份。 */}
                },300);
            }
            if(!locked&&canEdit()){members.addEventListener('input',deriveCode);if(!room&&!code.value)deriveCode();}
            async function submit(op,payload,ask,label='房间档案操作'){
                if(!canEdit()||!revision||ask&&!confirm(ask))return;
                saving=true;updateControls();
                try {
                    const r=await adapter.operate(op,payload,{expectedRevision:revision,label,onStage:(_,text)=>{if(!closed)message(text);}});
                    if(closed)return;
                    message(r.message||r.status);
                    if(r.status==='ok'){
                        dirty=false;selected=op==='room.profiles.remove'?null:pick(r.data,'id')||selected;
                        await reload(true);
                    }else if(op==='room.switch.start'&&r.operationId)showSwitch(r.operationId);
                    else if(adapter.pending())showPending();
                }catch(error){if(!closed)message(error.message);}finally{saving=false;if(!closed)refreshAvailability();}
            }
            function payload(createRoom){
                const roomCode=code.value.trim();
                if(createRoom&&roomCode&&roomCode!==calculated)throw new Error('已填写现有房间号，请选择保存已有房间。');
                if(!createRoom&&!room&&roomType.value!=='auto')throw new Error('已有房间由服务器识别房型。先用「自动」保存档案，再读取和修改设置。');
                if(!createRoom&&typeChanged()&&room&&(!snapshot||connectionChanged()))throw new Error('请先保存连接资料并重新读取服务器房型。');
                const result={profileId:p('id'),name:field('name').value,note:field('note').value,serverUrl:field('serverUrl').value,
                    roomCode:createRoom?'':roomCode,password:locked?'':field('password').value,memberUids:memberUids(members.value),expectedPlayers:Number(field('expectedPlayers').value)};
                if(createRoom||typeChanged())result.roomType=roomType.value;
                if(!createRoom&&typeChanged())result.settingsRevision=settingsRevision;
                if(result.roomType==='chuansan'||createRoom&&supportsSettings&&result.roomType==='pot'){
                    if(!editor)throw new Error('请核对房间成员和运行设置。');
                    result[settingsField[result.roomType]]=editor.read();
                }
                const waiting=waitingEditor?.changes(true);
                if(waiting){
                    if(!canEditWaiting())throw new Error('等待任务未保存。请恢复原连接和房型后处理这个草稿。');
                    result.purchaseWaitingTask=waiting;
                    if(settingsRevision)result.settingsRevision=settingsRevision;
                }
                return result;
            }
            function save(createRoom){
                if(!canEdit()||sharedDirty||!form.reportValidity())return;
                try {
                    const edit=payload(createRoom);
                    const warning=originalType()==='chuansan'&&typeChanged()?' 此操作会清除现有传三共享分组设置。':'';
                    const ask=createRoom?'由执行端创建新房间并保存档案？':room&&typeChanged()?`修改全房房间类型为「${roomTypeName(roomType.value)}」？${warning}`:null;
                    void submit(createRoom?'room.profiles.create':'room.profiles.save',edit,ask);
                }catch(error){message(error.message);}
            }
            form.onsubmit=ev=>{ev.preventDefault();save(false);};
            if(create)create.onclick=()=>save(true);
            if(remove)remove.onclick=()=>void submit('room.profiles.remove',selected,'仅移除本机档案，不删除服务器房间或历史。继续？');
            if(sw)sw.onclick=()=>void submit('room.switch.start',selected,'将此执行端实际切换到所选房间？切房不等于上线。');
            typeStatus.textContent=standalone?'单机模式不读取或修改联网房间的共享设置。':room?'请先核对保存的连接信息和服务器房型。':'已有房间自动读取服务器房型；建房可选择房型。';
            drawSettings();
            void readSettings();
            const switchState=pick(data,'switchStatus')||{};const previousSwitch=pick(data,'switchOperationId')||pick(switchState,'operationId')||pick(switchState,'currentOperationId');if(previousSwitch&&(pick(data,'switchPending')||pick(data,'switchBlocked')||pick(switchState,'state')&&pick(switchState,'state')!=='idle'||adapter.pending()?.id===previousSwitch))showSwitch(previousSwitch);
        }
        async function reload(unlock=false){
            const r=await adapter.read('room.profiles.get');if(closed)return;
            data=r.data;revision=r.revision||pick(data,'revision')||'';
            if(unlock)saving=false;
            draw();
        }
        function showPending(){
            if(host.querySelector('[data-room-profile-pending]'))return;
            const box=document.createElement('section');box.className='panel';box.dataset.roomProfilePending='';box.innerHTML='<p>原档案操作结果尚未确认，不会重发。</p><button type="button" class="btn btn-secondary" data-check>核对原操作</button><p role="status"></p>';host.prepend(box);
            box.querySelector('[data-check]').onclick=async()=>{
                const r=await adapter.reconcile();box.querySelector('[role=status]').textContent=r?.message||'尚未确认';
                if(r&&['ok','rejected'].includes(r.status)){dirty=false;await reload();return;}
                if(r?.status==='unknown'&&r.operationId===adapter.pending()?.id){const release=document.createElement('button');release.type='button';release.className='btn btn-secondary';release.textContent='已人工核对';release.onclick=async()=>{if(confirm('请先核对执行端实际状态。解除待核对不会认定原操作成功或失败，也不会重发。继续？')){adapter.acknowledgeUnknown();dirty=false;await reload();}};box.append(release);}
            };
        }
        function showSwitch(id){
            const box=document.createElement('section');box.className='panel';box.innerHTML='<p>切房已提交，实际结果待核对。</p><div class="room-owner-actions"><button class="btn btn-secondary" data-check>核对切房</button><button class="btn btn-secondary" data-cancel>取消等待</button><button class="btn btn-secondary" data-recheck>重新检查</button></div><p role="status"></p>';host.prepend(box);
            const status=box.querySelector('[role=status]');
            let checking=false;
            const handle=async op=>{if(checking)return;checking=true;try{const r=await (op==='room.switch.status'?adapter.read(op,id):adapter.operate(op,id,{allowWhilePending:true}));status.textContent=r.message||pick(r.data,'message')||pick(r.data,'operationStatus')||r.status;if(op==='room.switch.status'&&r.status==='ok') {
                    const s=pick(r.data,'operationStatus');box.querySelector('[data-cancel]').disabled=!pick(r.data,'canCancel');box.querySelector('[data-recheck]').disabled=!pick(r.data,'canRecheck');
                    if(s==='ok'||s==='rejected'||pick(r.data,'recoveryCleared')===true){await adapter.reconcile();if(!dirty&&!saving)await reload();}
                }}catch(error){status.textContent=error.message;}finally{checking=false;}};
            box.querySelector('[data-check]').onclick=()=>handle('room.switch.status');box.querySelector('[data-cancel]').onclick=()=>handle('room.switch.cancel');box.querySelector('[data-recheck]').onclick=()=>handle('room.switch.recheck');
        }
        await refresh();return {refresh:()=>{refreshAvailability();if(!adapter.ready())message('执行端不在线，保存前请重新核对。');},dispose:()=>{closed=true;clearTimeout(codeTimer);}};
    }
    window.webRoomOwner={mount,makeAdapter};
})();
