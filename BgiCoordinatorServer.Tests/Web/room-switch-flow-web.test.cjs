const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');
const root = path.resolve(__dirname, '../../BgiCoordinatorServer/wwwroot');
const roomCaps = ['roomOrchestrationV1', 'flowRoomAndHoldersV1'];
const defaultCards = [{Id:'a', Name:'甲房', Identity:'ABC123'}, {Id:'b', Name:'B 房 <预备>', Identity:'DEF456'}];
const snapshot = (target, cards = defaultCards) => ({data:{PlayerUid:target.uid, InstanceId:target.instanceId, MachineId:target.machineId, Presentation:{Cards:cards}}});
function setup(options = {}) {
    const notices = [], reads = [], saves = [], target = { key:'local', local:true, uid:'test-user', instanceId:'test-instance', machineId:'test-machine', online:true };
    const identity = t => ({ uid:t.uid, instanceId:t.instanceId, machineId:t.machineId, owner:true, isExecutor:true, capabilities:options.capabilities || roomCaps });
    let id = 0;
    const ctx = vm.createContext({ console, Map, Set, clearTimeout, setTimeout,
        mt:{ target, identity:identity(target), tab:'taskcenter', generation:0, active:true }, mtTargetReady:t=>t.online,
        mtEl:()=>null, mtNewId:()=>String(++id), mtClone:structuredClone,
        mte:s=>String(s ?? '').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c])),
        mtPick:(obj,k)=>obj?.[k] ?? obj?.[k[0].toUpperCase()+k.slice(1)], mtValidateRegisterSteps:()=>'',
        mtToast:(...x)=>notices.push(x), mtRead:(operation,payload,opts)=>{
            reads.push({operation,payload,target:opts.target});
            return options.read ? options.read(opts.target) : Promise.resolve(snapshot(opts.target, options.cards));
        }, mtOperate:async(...args)=>{saves.push(args);return {status:'ok',revision:'r2'};}
    });
    for (const file of ['mistletoe-startup.js','mistletoe-startup-view.js','mistletoe-taskcenter.js','mistletoe-composition.js'])
        vm.runInContext(fs.readFileSync(path.join(root,file),'utf8'),ctx);
    const run = script=>vm.runInContext(script,ctx);
    run(`su.config={steps:[]}; mtEdited=()=>{}; tcEdited=()=>{tc.dirty=true}; tc.selected='p'; tc.revision='r1';
        tc.list={flows:[{workflowId:'p', revision:'r1', unsupportedKinds:[]}]};`);
    return { ctx, notices, reads, saves, run, identity };
}
test('启动前保存尚未完成时切换执行端，不把立即执行发送到新目标', async () => {
    const x=setup();
    let done;
    x.ctx.saveDelay=new Promise(r=>{done=r;});
    x.run(`mtRenderStartupRun=()=>{}; mtUnsupportedBgiLaunchError=()=>''; mtSaveConfig=()=>saveDelay; su.dirty=true; mt.tab='startup';`);
    const started=x.run('mtRunStartup()');
    x.run(`mt.target={key:'new-executor',online:true};mt.generation++;su.config={steps:[]};su.dirty=false;`);
    done();await started;
    assert.equal(x.saves.some(([op])=>op==='startup.run'),false);
    assert.equal(x.ctx.mt.busy,false);
});

test('旧执行端迟到的同名计划不能覆盖当前执行端的已打开计划', async () => {
    const pending=new Map();
    const x=setup({read:target=>new Promise(r=>pending.set(target.key,r))});
    const first=x.run("tcOpen('p', false)");
    x.run(`mt.target={key:'new-executor',online:true};mt.generation++;tcReset();`);
    const second=x.run("tcOpen('p', false)");
    pending.get('new-executor')({data:{workflowId:'p',name:'新端计划',nodes:[]},revision:'new'});
    await second;
    pending.get('local')({data:{workflowId:'p',name:'旧端计划',nodes:[]},revision:'old'});
    await first;
    assert.equal(x.run('tc.doc.name'),'新端计划');
    assert.equal(x.run('tc.revision'),'new');
    assert.equal(x.run('tc.loadingDoc'),false);
});

const plain = o => JSON.parse(JSON.stringify(o));
function pickerHost() {
    const select = {value:'',disabled:false}, refresh = {disabled:false};
    return {select, refresh, isConnected:true, querySelector:s=>({'[data-room-choice]':select,'[data-room-refresh]':refresh}[s] ?? null),
        set innerHTML(html) { this.html=html; select.disabled=/<select data-room-choice disabled>/.test(html); refresh.disabled=/data-room-refresh disabled/.test(html); }, get innerHTML() { return this.html; }};
}

test('房间切换与上线复用本人执行端档案；旧名称唯一回显，过期 ID 不按同名回退', async () => {
    const x = setup(); await x.run('mtLoadRoomSwitchChoices()');
    assert.deepEqual(x.reads.map(r=>r.operation), ['room.orchestration.get']);
    assert.equal(x.reads[0].target.machineId,'test-machine');
    assert.equal(x.run("mtRoomSwitchSummary({kind:'switchAssistantRoom',roomProfileId:'a'})"),'等待 甲房 · ABC123 就绪');
    assert.equal(x.run("mtResolveRoom('', 'b 房 <预备>').id"),'b');
    assert.equal(x.run("mtSameRoomName('ſ', 'S')"),false,'不要把旧名称绑定到不同的 ASCII 档案');
    assert.equal(x.run("mtResolveRoom('old', '甲房')"),undefined);
    x.run("mtAddStep('switchAssistantRoom',su.config.steps,'主流程'); mtAddStep('notifyOnline',su.config.steps,'主流程')");
    assert.equal(x.run('su.config.steps.length'),2);
    assert.equal(x.run('su.config.steps[0].roomProfileId'),'');
    assert.match(x.run('mtBaseSummary(su.config.steps[1])'),/当前房间上线/);
    x.run("mtSetFlowRoom(su.config.steps[1],mtResolveRoom('a'))");
    assert.match(x.run('mtBaseSummary(su.config.steps[1])'),/切换到 甲房 · ABC123 并上线/);
});

test('启动中心只允许普通链的两种房间动作，不把小号管理添加到启动流程', () => {
    const x = setup();
    x.run(`const tabs=su.config.steps;const condition=mtNewStep('weekday'),timer=mtNewStep('timerTrigger');tabs.push(condition,timer);
        mtAddStep('switchAssistantRoom',tabs,'主流程'); mtAddStep('notifyOnline',condition.trueSteps,'是');
        mtAddStep('switchAssistantRoom',timer.fireSteps,'触发执行'); mtAddStep('notifyOnline',timer.fireSteps,'触发执行');
        mtMoveStepTo(condition.id,timer.fireSteps,0,'触发执行'); mtMoveStepTo(tabs[2].id,timer.fireSteps,0,'触发执行');
        mtAddStep('manageHolders',tabs,'主流程');`);
    assert.equal(x.run('tabs.length'),3);
    assert.equal(x.run('condition.trueSteps.length'),1);
    assert.equal(x.run('timer.fireSteps.length'),0);
    assert.equal(x.notices.length,4);
    assert.ok(x.notices.every(n=>n[1]===true));
});

test('较旧执行端保留旧切房能力，不新增该端未声明支持的上线/小号/任务房间', async () => {
    const x = setup({capabilities:['roomOrchestrationV1']});
    x.run("mtAddStep('switchAssistantRoom',su.config.steps,'主流程'); mtAddStep('notifyOnline',su.config.steps,'主流程')");
    assert.equal(x.run('su.config.steps.length'),1);
    assert.match(x.run("mtKindFields({kind:'notifyOnline',targetRoomName:'原房间'})"),/原目标保留：原房间/);
    assert.doesNotMatch(x.run("mtKindFields({kind:'notifyOnline',targetRoomName:'原房间'})"), /data-flow-room-picker/);
    assert.equal(x.run('mtFlowRoomAndHoldersSupported()'),false);
});

test('房间请求只走当前本人执行端，迟到、身份不符、重复 ID 与歧义名称不进入选择', async () => {
    let finish;
    const x=setup({read:t=>t.local ? new Promise(r=>finish=r) : Promise.resolve(snapshot(t,[...defaultCards,
        {Id:'dup',Name:'第一份'},{Id:'dup',Name:'第二份'},{Id:'same',Name:'甲房',Identity:'AAA111'}]))});
    const oldTarget=x.ctx.mt.target;
    const first=x.run('mtLoadRoomSwitchChoices()');
    await Promise.resolve();
    const next={ key:'remote', uid:'other-user', instanceId:'remote-instance', machineId:'remote-machine', online:true };
    Object.assign(x.ctx.mt,{target:next,identity:x.identity(next),generation:1});
    await x.run('mtLoadRoomSwitchChoices()');
    finish(snapshot(oldTarget,[{Id:'late',Name:'迟到目录'}])); await first;
    assert.deepEqual(plain(x.run('mtRoomChoices().map(r=>r.id)')), ['a','b','same']);
    assert.equal(x.run("mtResolveRoom('', '甲房')"),undefined);
    assert.equal(x.run("mtResolveRoom('same', '甲房').id"),'same');
    assert.equal(x.reads[1].target.instanceId,'remote-instance');
    x.ctx.mt.identity={...x.identity(next),owner:false};
    await x.run('mtLoadRoomSwitchChoices(true)');
    assert.equal(x.reads.length,2);
    assert.equal(x.run('mtRoomChoices().length'),0);
    const wrong=setup({read:t=>Promise.resolve(snapshot({...t,machineId:'other-machine'}))});
    await wrong.run('mtLoadRoomSwitchChoices()');
    assert.match(wrong.run('mtRoomCatalog().error'),/身份不匹配/);
    assert.equal(wrong.run('mtRoomChoices().length'),0);
});

test('上线选择器不自动写回旧名称，新选择使用稳定 ID，回到当前房间时清除两个目标字段', async () => {
    const x=setup(); await x.run('mtLoadRoomSwitchChoices()');
    const picker=pickerHost(), step={kind:'notifyOnline', targetRoomName:'甲房', originalField:{keep:true}};
    x.ctx.host={querySelector:()=>picker}; x.ctx.step=step;
    let changes=0; x.ctx.changed=()=>changes++;
    x.run('mtBindFlowRoomPicker(host,step,()=>true,changed)');
    assert.match(picker.innerHTML,/value="room:a" selected/);
    assert.match(picker.innerHTML,/B 房 &lt;预备&gt;/);
    assert.equal(changes,0); assert.equal(step.targetRoomName,'甲房');
    picker.select.value='room:b'; picker.select.onchange();
    assert.equal(step.roomProfileId,'b'); assert.ok(!('targetRoomName' in step));
    picker.select.value=''; picker.select.onchange();
    assert.deepEqual(step,{kind:'notifyOnline',originalField:{keep:true}});
    assert.equal(changes,2);
});

test('保存启动流程保留仅任务中心支持的小号节点与其他不识别节点，不显示误导性编辑控件', async () => {
    const x=setup(), unsupported=[{id:'h',kind:'manageHolders',nodeType:'action',managedHolders:{room:'旧房',operation:'cancelStart',uids:['1234'],waitSeconds:55}, future:true},
        {id:'f',kind:'futureKind',nodeType:'action',fireSteps:[{id:'f2',kind:'futureKind'}],whatever:{keep:true}}];
    x.ctx.original=structuredClone(unsupported);
    x.run("su.config.steps=[...original,mtNewStep('wait')];su.config.steps.at(-1).waitSeconds=7;su.dirty=true;su.revision='r1'");
    assert.match(x.run('mtKindFields(su.config.steps[0])'),/启动中心不执行小号管理/);
    assert.match(x.run('mtKindFields(su.config.steps[1])'),/保留原样/);
    await x.run('mtSaveConfig()');
    assert.equal(x.saves[0][0],'startup.save');
    assert.deepEqual(x.saves[0][1].steps.slice(0,2),unsupported);
});

test('任务中心房间动作要求普通链；小号管理可在车道判断前，四种子链不能藏入禁用位置', () => {
    const x = setup();
    x.run(`const s=tcNewFlowStep('switchAssistantRoom'), n=tcNewFlowStep('notifyOnline'), h=tcNewFlowStep('manageHolders');
        s.targetRoomName='旧房间';const f={name:'接力',steps:[s,n,h]};tcFlowValidate(f,[],[])`);
    assert.throws(()=>x.run("s.roomProfileId='a';tcFlowValidate(f,[],[])"),/不能同时指定/);
    assert.throws(()=>x.run("delete s.roomProfileId;s.targetRoomName='';tcFlowValidate(f,[],[])"),/请选择目标房间/);
    x.run("f.steps=[h];tcFlowValidate(f,[],[],false,true)");
    assert.throws(()=>x.run("f.steps=[n];tcFlowValidate(f,[],[],false,true)"),/车道选择流程/);
    assert.throws(()=>x.run("f.exitStepId='bad';tcFlowValidate(f,[],[])"),/车道选择流程/);
    x.run("delete f.exitStepId;const trigger=tcNewFlowStep('timerTrigger');const cond=tcNewFlowStep('weekday');f.steps=[trigger]");
    assert.throws(()=>x.run('trigger.fireSteps=[cond];cond.trueSteps=[n];tcFlowValidate(f,[],[])'),/后台子链/);
    assert.throws(()=>x.run('trigger.fireSteps=[];trigger.beforeAttemptSteps=[h];tcFlowValidate(f,[],[])'),/后台子链/);
    assert.throws(()=>x.run("const wait=tcNewFlowStep('wait');wait.falseSteps=[n];f.steps=[wait];tcFlowValidate(f,[],[])"),/非普通条件分支/);
});

test('小号管理校验全部/指定、四种操作及等待语义，缺失或空白 UID 不扩大目标', async () => {
    const x=setup(); await x.run('mtLoadRoomSwitchChoices()');
    x.run("const h=tcNewFlowStep('manageHolders');const cfg=h.managedHolders;const f={name:'小号',steps:[h]};tcFlowValidate(f,[],[])");
    assert.equal(x.run('tcHolderSummary(cfg)'),'当前控制房 · 启动全部小号 · 确认受理后继续');
    assert.match(x.run("cfg.room='ABC123';cfg.waitSeconds=45;cfg.uids=['123','456'];tcFlowValidate(f,[],[]);tcHolderSummary(cfg)"),/甲房 · ABC123 · 启动小号 123、456 · 最多等待 45 秒/);
    assert.match(x.run("cfg.waitSeconds=-1;cfg.operation='stop';tcFlowValidate(f,[],[]);tcHolderSummary(cfg)"),/等待完成/);
    for (const op of ['cancelStart','cancelStop']) {
        x.ctx.op=op;
        assert.match(x.run('cfg.operation=op;tcFlowValidate(f,[],[]);tcHolderSummary(cfg)'),/确认受理后继续/);
        assert.match(x.run('tcHolderFields(cfg)'),/取消请求确认受理后继续/);
    }
    for (const invalid of ['undefined','null',"['']","['12a']","['1','1']","['12345678901234567']"])
        assert.throws(()=>x.run(`cfg.uids=${invalid};tcFlowValidate(f,[],[])`),/UID/);
    assert.throws(()=>x.run('cfg.uids=["888"];cfg.waitSeconds=2147483648;tcFlowValidate(f,[],[])'),/等待秒数/);
    assert.throws(()=>x.run("cfg.waitSeconds=0;cfg.operation='noop';tcFlowValidate(f,[],[])"),/小号管理操作/);
});

test('小号编辑沿用原参数，在明确改目标后更新范围和等待，不抹除旧字段', async () => {
    const x=setup(); await x.run('mtLoadRoomSwitchChoices()');
    const picker=pickerHost(), operation={}, scope={}, wait={}, uids={}, seconds={};
    x.ctx.host={querySelector:s=>({'[data-holder-room-picker]':picker,'[data-f="holderOperation"]':operation,'[data-f="holderScope"]':scope,
        '[data-f="holderWait"]':wait,'[data-holder-uids]':uids,'[data-holder-seconds]':seconds}[s] ?? null)};
    x.ctx.step={kind:'manageHolders',managedHolders:{room:'ABC123',operation:'start',uids:['123'],waitSeconds:15,future:'保留'}};
    const before=structuredClone(x.ctx.step.managedHolders);let edits=0;x.ctx.changed=()=>edits++;
    x.run('tcBindHolderFields(host,step,changed,()=>{},()=>true)');
    assert.match(picker.innerHTML,/value="room:a" selected/);
    assert.deepEqual(x.ctx.step.managedHolders,before);
    edits=0; // 首次回显刷新摘要，但不得修改任何参数。
    picker.select.value='room:b';picker.select.onchange();
    operation.value='stop';operation.onchange();
    uids.value='781、 782';uids.oninput();
    assert.deepEqual(plain(x.ctx.step.managedHolders),{room:'b',operation:'stop',uids:['781','782'],waitSeconds:15,future:'保留'});
    scope.value='all';scope.onchange();wait.value='done';wait.onchange();
    assert.deepEqual(plain(x.ctx.step.managedHolders),{room:'b',operation:'stop',uids:[],waitSeconds:-1,future:'保留'});
    assert.equal(edits,5);
});

function roomDialog(x) {
    const picker=pickerHost(), online={}, error={}, save={}, clear={}, cancel={};
    const panel={querySelector:s=>({'[data-online]':online,'[data-error]':error,'[data-task-room-picker]':picker}[s] ?? null)};
    const dialog={open:true,close(){this.open=false;},querySelector:s=>({'[data-room-editor]':panel,'[data-ok]':save,'[data-room-clear]':clear,'[data-cancel]':cancel}[s] ?? null)};
    x.ctx.tcDialogShell=(_title,_sub,body)=>{dialog.open=true;online.checked=/data-online checked/.test(body);return dialog;};
    return {picker,online,error,save,clear,cancel,dialog};
}

test('逐任务房间可在旧车道成员配置；只保存单项改动和修订，不发送上线或切房', async () => {
    const x=setup(); await x.run('mtLoadRoomSwitchChoices()');
    x.run(`const node={nodeId:'n',kind:'resource.configGroup',ref:{config:'组'},strategies:[{kind:'future'}], room:{name:'甲房',online:false, extra:42}};
        const lane={nodeId:'l',kind:'control.lanes',lanes:{yesNodeIds:['n'],noNodeIds:[]}};tc.doc={name:'计划',nodes:[lane,node]};`);
    const d=roomDialog(x); x.run('tcNodeRoomDialog(node)');
    assert.equal(x.run("tcLaneOwner('n').node.nodeId"),'l');
    assert.match(d.picker.innerHTML,/value="room:a" selected/);
    assert.equal(d.save.disabled,true);
    d.online.checked=true; d.online.onchange(); d.save.onclick();
    assert.deepEqual(plain(x.run('node.room')),{name:'甲房',online:true,profileId:'a',extra:42});
    x.run('tcNodeRoomDialog(node)'); d.online.checked=false;
    d.picker.select.value='room:b';d.picker.select.onchange(); d.save.onclick();
    assert.deepEqual(plain(x.run('node.room')),{name:'B 房 <预备>',online:false,profileId:'b',extra:42});
    assert.equal(await x.run('tcSave()'),true);
    const [operation,sent,opts]=x.saves[0];
    assert.deepEqual(x.saves.map(s=>s[0]),['task.flow.save']);
    assert.equal(operation,'task.flow.save');assert.equal(opts.flowEditVersion,1);assert.equal(opts.target,x.ctx.mt.target);
    assert.equal(sent.nodes[1].strategies[0].kind,'future'); assert.equal(sent.nodes[1].room.profileId,'b');
    assert.equal(x.run('tc.revision'),'r2');
});

test('逐任务房间失效不回退；计划或原配置改变后不写入旧草稿，明确清除才不切换', async () => {
    const x=setup(); await x.run('mtLoadRoomSwitchChoices()');
    x.run(`const node={nodeId:'n',kind:'resource.independentTask',ref:{config:'任务'},room:{name:'甲房',profileId:'expired',online:false}};tc.doc={nodes:[node]};`);
    const d=roomDialog(x);x.run('tcNodeRoomDialog(node)');
    assert.match(d.picker.innerHTML,/value="saved" selected disabled/);
    d.online.checked=true;d.online.onchange();assert.equal(d.save.disabled,true);
    d.picker.select.value='room:a';d.picker.select.onchange();assert.equal(d.save.disabled,false);
    x.run('node.room={...node.room,profileId:"other"}');d.save.onclick();
    assert.match(d.error.textContent,/原任务或房间设置已被修改/);assert.equal(x.run('node.room.profileId'),'other');
    x.run("tcNodeRoomDialog(node);mt.generation++");d.clear.onclick();
    assert.match(d.error.textContent,/执行端或计划已改变/);assert.equal(x.run('node.room.profileId'),'other');
    x.run('tcNodeRoomDialog(node)');d.clear.onclick();assert.equal(x.run('node.room'),undefined);
});
