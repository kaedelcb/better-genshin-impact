const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const root = path.resolve(__dirname, '../../BgiCoordinatorServer/wwwroot');
const catalog = (groups = ['配置一'], dragons = ['整龙一'], workflows = [{workflowId:'wf-a',name:'每日计划'}]) =>
    ({configGroups:groups,oneClickConfigs:dragons,workflows,error:null});
const owner = (instanceId = 'one') => ({owner:true,isExecutor:true,instanceId,uid:'uid',machineId:'m-'+instanceId,
    capabilities:['startupBgiLaunchModesV1'],roomRequestPrefixes:{StartupBgiCatalog:'startup-bgi-catalog-web-'+'a'.repeat(32)+'-'}});

function setup(read = async () => ({status:'ok',data:catalog()}), extra = {}) {
    const calls = [], notices = [];
    let id = 0;
    const ctx = vm.createContext({console,Map,Set,setTimeout,clearTimeout,
        document:{getElementById:()=>null},localStorage:{getItem:()=>null,setItem(){},removeItem(){}},
        window:{bgiLocalBridge:{available:true}},players:[],roomReady:false,
        newRequestId:()=>String(++id),crypto:{randomUUID:()=>String(++id)},
        escapeHtml:value=>String(value??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]))});
    for (const f of ['mistletoe-core.js','mistletoe-startup.js','mistletoe-startup-view.js']) vm.runInContext(fs.readFileSync(path.join(root,f),'utf8'),ctx);
    ctx.owner = owner('one');
    ctx.read = async (...args)=>{calls.push(args);return read(...args);};
    ctx.operate = async (...args)=>{calls.push(args);return extra.operate?.(...args) ?? {status:'ok',operationId:ctx.owner.roomRequestPrefixes.StartupBgiCatalog+args[2].requestId,data:catalog()};};
    ctx.notice = (...args)=>notices.push(args);
    const run = s=>vm.runInContext(s,ctx);
    run("mt.identity=owner;mt.target={key:'local',local:true,uid:'uid',instanceId:'one',machineId:'m-one'};mt.active=true;mtRead=read;mtOperate=operate;mtToast=notice;mtEdited=()=>{};");
    run("globalThis.step=mtNewStep('startBgi');su.config={steps:[step]};su.selected=step.id;");
    return {ctx,run,calls,notices};
}

test('启动 BGI 新旧模式兼容，锁定重启只改变当前有效语义而不丢手工参数', () => {
    const x=setup();
    assert.equal(x.run('mtBgiLaunchMode(step)'),'normal');
    x.run("delete step.bgiLaunchMode;step.arguments='--old & <内容>';step.killBeforeStart=false");
    assert.equal(x.run('mtBgiLaunchMode(step)'),'arguments');
    assert.match(x.run('mtKindFields(step)'),/data-f="arguments" value="--old &amp; &lt;内容&gt;"/);
    assert.match(x.run('mtBaseSummary(step)'),/--old/);
    assert.equal(x.run("mtSetBgiLaunchMode(step,'group')"),true);
    assert.doesNotMatch(x.run('mtKindFields(step)'),/data-f="arguments"/);
    assert.match(x.run('mtKindFields(step)'),/data-f="killBeforeStart" checked disabled/);
    assert.doesNotMatch(x.run('mtBaseSummary(step)'),/--old/);
    assert.equal(x.run('step.killBeforeStart'),false);
    assert.equal(x.run("mtSetBgiLaunchMode(step,'onedragon')"),true);
    assert.match(x.run('mtKindFields(step)'),/data-f="killBeforeStart" checked disabled/);
    x.run("step.killBeforeStart=true;mtSetBgiLaunchMode(step,'workflow')");
    assert.match(x.run('mtKindFields(step)'),/data-f="killBeforeStart" disabled/);
    assert.doesNotMatch(x.run('mtKindFields(step)'),/data-bgi-connect/);
    x.run("mtSetBgiLaunchMode(step,'normal')");
    assert.match(x.run('mtKindFields(step)'),/data-f="killBeforeStart" checked>/);
    assert.doesNotMatch(x.run('mtBaseSummary(step)'),/--old/);
    x.run("mtSetBgiLaunchMode(step,'arguments')");
    assert.equal(x.run('step.arguments'),'--old & <内容>');
    assert.equal(x.calls.length,0,'仅绘制和改变模式不自动启动或执行任务');
});

test('切换执行端旧版本仅保留原参数方式，不能保存它会忽略的启动方式', () => {
    const x=setup();
    x.run("mt.identity={instanceId:'one',uid:'uid',isExecutor:true,owner:true};delete step.bgiLaunchMode");
    assert.equal(x.run("mtNewStep('startBgi').bgiLaunchMode"),'arguments');
    assert.match(x.run('mtKindFields(step)'),/自定义参数/);
    assert.doesNotMatch(x.run('mtKindFields(step)'),/value="workflow"/);
    assert.equal(x.run("mtSetBgiLaunchMode(step,'normal')"),false);
    assert.equal(x.run('mtUnsupportedBgiLaunchError(su.config.steps)'),'');
    x.run("step.bgiLaunchMode='group'");
    assert.match(x.run('mtUnsupportedBgiLaunchError(su.config.steps)'),/请更新助手/);
});

test('被动读取从当前执行端取目录，未选择和已失效的原值不自动换到另一任务', async () => {
    let reply=catalog(['配置" <1>', '配置二']);
    const x=setup(async()=>({status:'ok',data:reply}));
    x.run("mtSetBgiLaunchMode(step,'group')");
    await x.run('mtLoadBgiCatalog(false,step)');
    assert.equal(x.calls[0][0],'startup.bgiCatalog.get');
    assert.equal(x.calls[0][2].target.instanceId,'one');
    assert.equal(x.run('step.taskName'),'');
    assert.match(x.run('mtKindFields(step)'),/value="" selected>请选择配置组/);
    assert.match(x.run('mtKindFields(step)'),/配置&quot; &lt;1&gt;/);
    assert.equal(x.run("mtSelectBgiCatalogTarget(step,'配置二')"),true);
    reply=catalog(['配置三']);
    await x.run('mtLoadBgiCatalog(false,step)');
    assert.equal(x.run('step.taskName'),'配置二');
    assert.match(x.run('mtKindFields(step)'),/value="配置二" selected>原选择：配置二（已失效或不可用）/);
    reply={workflows:catalog().workflows,configGroups:null,oneClickConfigs:null,error:'BGI 未连接'};
    await x.run('mtLoadBgiCatalog(false,step)');
    assert.match(x.run('mtKindFields(step)'),/BGI 未连接/);
    assert.match(x.run('mtKindFields(step)'),/配置二（尚未核对）/);
    assert.doesNotMatch(x.run('mtKindFields(step)'),/配置三/);
    assert.equal(x.run("mtSelectBgiCatalogTarget(step,'配置三')"),false);
    assert.equal(x.run('step.taskName'),'配置二');
    assert.ok(x.calls.every(c=>c[0]==='startup.bgiCatalog.get'));
});

test('同名计划以稳定身份显示和保存，不需要 BGI 在线；计入全树唯一交接', async () => {
    const x=setup(async()=>({status:'ok',data:{configGroups:null,oneClickConfigs:null,error:'BGI 未连接',workflows:[{workflowId:'wf-a',name:'每日'}, {workflowId:'wf-b',name:'每日'}]}}));
    x.run("mtSetBgiLaunchMode(step,'workflow')");
    await x.run('mtLoadBgiCatalog(false,step)');
    const html=x.run('mtKindFields(step)');
    assert.match(html,/每日 · wf-a/);
    assert.match(html,/每日 · wf-b/);
    assert.match(html,/已读取执行端计划表目录/);
    assert.doesNotMatch(html,/BGI 未连接/);
    assert.equal(x.run('step.taskCenterFlowId'),'');
    assert.equal(x.run("mtSelectBgiCatalogTarget(step,'wf-b')"),true);
    assert.equal(x.run('step.taskCenterFlowId'),'wf-b');
    assert.equal(x.run('step.taskName'),'每日');
    x.run("mtAddStep('enterTaskCenter',su.config.steps,'主流程')");
    assert.equal(x.run('su.config.steps.length'),1);
    x.run("globalThis.second=mtNewStep('startBgi');su.config.steps.push(second)");
    assert.equal(x.run("mtSetBgiLaunchMode(second,'workflow')"),false);
    assert.match(x.notices.at(-1)[0],/只能有一个任务中心交接/);
    await x.run('mtLoadBgiCatalog(true,step)');
    assert.equal(x.calls.length,1,'计划表刷新只能被动读取，不启动 BGI');
});

test('显式连接等待原回执，不发送任务；切换执行端后忽略迟到目录', async () => {
    let finish;
    const x=setup(async()=>({status:'ok',data:catalog(['新端配置'])}), {operate:()=>new Promise(resolve=>finish=resolve)});
    x.run("mtSetBgiLaunchMode(step,'onedragon')");
    const pending=x.run('mtLoadBgiCatalog(true,step)');
    const [operation,payload,opts]=x.calls[0];
    assert.equal(operation,'startup.bgiCatalog.connect');
    assert.equal(payload,undefined);
    assert.equal(opts.waitBudget,190000);
    assert.equal(opts.target.instanceId,'one');
    assert.equal(opts.stillCurrent(),true);
    x.ctx.nextOwner=owner('two');
    x.run("mt.generation++;mt.target={key:'local',local:true,uid:'uid',instanceId:'two',machineId:'m-two'};mt.identity=nextOwner;step=mtNewStep('startBgi');su.config={steps:[step]};su.selected=step.id;mtSetBgiLaunchMode(step,'group')");
    assert.equal(opts.stillCurrent(),false);
    await x.run('mtLoadBgiCatalog(false,step)');
    finish({status:'ok',operationId:x.ctx.owner.roomRequestPrefixes.StartupBgiCatalog+opts.requestId,data:catalog(['原端配置'])});
    await pending;
    const html=x.run('mtKindFields(step)');
    assert.match(html,/新端配置/);
    assert.doesNotMatch(html,/原端配置/);
    assert.equal(x.run('step.taskName'),'');
});
