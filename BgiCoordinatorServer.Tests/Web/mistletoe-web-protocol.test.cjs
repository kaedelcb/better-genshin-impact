const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

function setup(local, replyFor = () => ({status:'ok',targetInstanceId:'inst'})) {
    const calls = [];
    const ctx = vm.createContext({
        console, setTimeout, clearTimeout, Map, Set,
        document:{getElementById:()=>null}, localStorage:{getItem:()=>null,setItem(){},removeItem(){}},
        escapeHtml:String, newRequestId:()=>String(calls.length + 1),
        window:{bgiLocalBridge:{available:true, execute:async(op,args)=>{
            calls.push({op,request:args.request}); return replyFor(args.request);
        }}},
        roomReady:true, roomCode:'room', players:[],
        makeEnvelope:(_type,_name,payload)=>({payload}), checkGatewayError:()=>{},
        connection:{invoke:async(_op,env)=>{
            calls.push({op:'remote',request:env.payload.request});
            ctx.replyId = env.payload.requestId;
            ctx.replyData = replyFor(env.payload.request);
            vm.runInContext("mtEvent({name:'mistletoe.result',payload:{requestId:replyId,reply:replyData}})",ctx);
        }}
    });
    vm.runInContext(fs.readFileSync(path.join(__dirname,'../../BgiCoordinatorServer/wwwroot/mistletoe-core.js'),'utf8'),ctx);
    vm.runInContext(`mt.target={key:'target',instanceId:'inst',uid:'owner',local:${local}};mtTargetReady=()=>true;mtCredentialFor=()=>({browserId:'browser',secret:'secret'});`,ctx);
    return {calls,run:s=>vm.runInContext(s,ctx)};
}

for (const local of [true,false]) test(`${local?'本机':'远程'}保存计划携带独立编辑版本和修订`,async()=>{
    const x=setup(local);
    await x.run("mtSend('task.flow.save',{workflowId:'wf',nodes:[]},{expectedRevision:'r1',flowEditVersion:1})");
    const request=x.calls[0].request;
    assert.equal(request.flowEditVersion,1);
    assert.equal(request.expectedRevision,'r1');
    assert.equal(request.targetInstanceId,'inst');
    assert.equal(request.payload.workflowId,'wf');
    assert.equal(x.calls[0].op,local?'mistletoe.request':'remote');
    assert.equal(!!request.browserSecret,!local);
});

test('寄存器读取走只读桥，配置、归零和归一均有持久回执保护',async()=>{
    const x=setup(true);
    await x.run("mtSend('registers.get')");
    assert.equal(x.calls[0].op,'mistletoe.read');
    for(const op of ['registers.configure','registers.reset','registers.set']) {
        assert.equal(x.run(`mtDurable('${op}')`),true);
        await x.run(`mtSend('${op}',{number:1})`);
        assert.equal(x.calls.at(-1).op,'mistletoe.request');
    }
    assert.equal(x.run("mtDurable('task.trigger.cancel')"),false);
    assert.equal(x.run("mtDurable('task.prompt.answer')"),false);
});

const catalogPrefix = 'startup-bgi-catalog-web-' + 'a'.repeat(32) + '-';
for (const local of [true,false]) test(`${local?'本机':'远程'}启动目录只读与显式连接使用本人独立回执和机器身份`, async () => {
    const catalog = {configGroups:['配置一'],oneClickConfigs:[],workflows:[],error:null};
    const x = setup(local, request => {
        const base = {status:'ok',targetInstanceId:'inst'};
        if (request.operation === 'startup.bgiCatalog.get') return {...base,data:catalog};
        if (request.operation === 'startup.bgiCatalog.connect') return {...base,status:'accepted',operationId:catalogPrefix+request.requestId};
        if (request.operation === 'operation.get') return {...base,operationId:request.payload,data:catalog};
        return base;
    });
    x.run(`mt.target.machineId='machine'; mt.identity={roomRequestPrefixes:{StartupBgiCatalog:'${catalogPrefix}'}}`);
    await x.run("mtRead('startup.bgiCatalog.get')");
    assert.equal(x.calls[0].op,local?'mistletoe.read':'remote');
    assert.equal(x.run("mtDurable('startup.bgiCatalog.get')"),false);
    assert.equal(x.run("mtDurable('startup.bgiCatalog.connect')"),true);
    assert.equal(x.run("mtDurable('startup.bgiCatalog.cancel')"),false);
    const pending = x.run("mtOperate('startup.bgiCatalog.connect',undefined,{requestId:'connect1',waitBudget:190000})");
    assert.equal(x.run('mt.unconfirmed.id'),catalogPrefix+'connect1');
    // 停止/取消不受同一连接的未确认记录阻挡，不发送新的 BGI 启动操作。
    await x.run("mtOperate('startup.bgiCatalog.cancel',mt.unconfirmed.id,{allowWhilePending:true})");
    const result = await pending;
    assert.equal(result.status,'ok');
    assert.equal(result.operationId,catalogPrefix+'connect1');
    assert.equal(result.data.configGroups[0],'配置一');
    assert.equal(x.run('mt.unconfirmed'),null);
    const connect = x.calls.find(c=>c.request.operation==='startup.bgiCatalog.connect');
    assert.equal(connect.op,local?'mistletoe.request':'remote');
    const cancel = x.calls.find(c=>c.request.operation==='startup.bgiCatalog.cancel');
    assert.equal(cancel.request.payload,catalogPrefix+'connect1');
    assert.equal(cancel.op,local?'mistletoe.request':'remote');
    const query = x.calls.find(c=>c.request.operation==='operation.get');
    assert.equal(query.request.payload,catalogPrefix+'connect1');
    for (const c of x.calls) {
        assert.equal(c.request.targetInstanceId,'inst');
        assert.equal(c.request.expectedMachineId,'machine');
        assert.equal(!!c.request.browserSecret,!local);
    }
});

test('启动目录终态缺回执仍未确认，切换原编辑目标时本次连接不得发送', async () => {
    const x = setup(true);
    x.run(`mt.target.machineId='machine'; mt.identity={roomRequestPrefixes:{startupBgiCatalog:'${catalogPrefix}'}}`);
    const reply = await x.run("mtOperate('startup.bgiCatalog.connect',undefined,{requestId:'missingReceipt'})");
    assert.equal(reply.status,'unknown');
    assert.equal(x.run('mt.unconfirmed.id'),catalogPrefix+'missingReceipt');
    x.run("const previousTarget = mt.target; mtReconcile=async()=>{mt.target={key:'another',instanceId:'other',uid:'owner',local:true};mtRemember(null);return null}");
    const blocked = await x.run("mtOperate('startup.bgiCatalog.connect',undefined,{target:previousTarget,stillCurrent:()=>mt.target===previousTarget})");
    assert.equal(blocked.status,'blocked');
    assert.equal(x.calls.length,1);
});

test('另一执行端的目录连接待核对，不以新的保存操作覆盖其原台账', async () => {
    const x = setup(true);
    x.run(`mtRemember({id:'${catalogPrefix}original',operation:'startup.bgiCatalog.connect',label:'原目录连接',instanceId:'previous'})`);
    const blocked = await x.run("mtOperate('startup.save',{steps:[]})");
    assert.equal(blocked.status,'blocked');
    assert.equal(x.run('mt.unconfirmed.id'),catalogPrefix+'original');
    assert.equal(x.calls.length,0);
});
