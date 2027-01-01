// Loopback-only, synthetic presentation fixture. No real gateway, credentials, or User access.
import http from 'node:http';
import {readFile} from 'node:fs/promises';
import path from 'node:path';
import {fileURLToPath} from 'node:url';
const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'../../BgiCoordinatorServer/wwwroot');
const base='http://127.0.0.1:8957';
const app=`<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>房间编排隔离预览</title><link rel="stylesheet" href="/control-room.css"><link rel="stylesheet" href="/control-room-owner.css"><link rel="stylesheet" href="/control-room-profiles.css"><link rel="stylesheet" href="/control-room-orchestration.css"></head><body><main class="container"><header class="topbar"><div class="brand"><div><strong>提瓦特生物灭绝计划</strong><small>Nexus BGI · 隔离模拟数据</small></div></div></header><nav class="page-nav"><button>房间成员</button><button>成员详情</button><button class="active">查看：任务编排</button></nav><p class="note">以下数据仅用于浏览器布局与编辑交互检查，不连接游戏、助手或协调服务。</p><section id="roomOwnerView"></section></main><script src="/control-room-owner.js"></script><script src="/control-room-orchestration.js"></script><script>
const escapeHtml=s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const state=(Kind,Text,Detail='')=>({Kind,Text,Detail});
const cards=[{Id:'a',Name:'罐传精队',Identity:'B54387',Current:true,CanEdit:true,Status:state('running','进行中'),UpdatedText:'11-26 02:22',Detail:'',Tasks:[{Number:1,Name:'罐传精英',Type:'配置组',Status:state('done','已完成')},{Number:2,Name:'精英收尾及一段很长的任务名称用于验证换行和状态显示',Type:'配置组',Status:state('running','进行中','当前线路 2 / 4')}],NextTasks:[],TasksCaption:'本轮绑定',ExpectedPlayers:'4 人',Schedule:'08:00',Completion:'切换到讨伐房',Edge:{Relation:'罐传精队 → 讨伐房 · 24D888',ContinuesToNext:true,SwitchStatus:state('waiting','等待旧批次结清'),PostAction:'切换成功后：执行配置组「乙房准备」',PostStatus:state('pending','未提交'),OnlineResult:'',Detail:''}},
{Id:'b',Name:'讨伐房',Identity:'24D888',Current:false,CanEdit:true,Status:state('none','无执行记录'),UpdatedText:'',Tasks:[{Number:1,Name:'精英讨伐',Type:'配置组',Status:state('none','无执行记录')}],NextTasks:[],TasksCaption:'',ExpectedPlayers:'3 人',Schedule:'19:30',Completion:'切换到地脉房',Edge:{Relation:'讨伐房 → 地脉房 · C12345',ContinuesToNext:true,SwitchStatus:state('none','无切换记录'),PostAction:'切换成功后：待命'}},
{Id:'c',Name:'地脉房',Identity:'C12345',Current:false,CanEdit:true,Status:state('unknown','待核对'),UpdatedText:'11-25 22:00',Tasks:[{Number:1,Name:'地脉循环',Type:'配置组',Status:state('unknown','待核对','连接未确认')}],NextTasks:[],TasksCaption:'最近运行',ExpectedPlayers:'4 人',Schedule:'未启用',Completion:'恢复任务',ProgressUnconfirmed:true},{Id:'d',Name:'独立房间',Identity:'D09281',SectionTitle:'独立房间',Current:false,CanEdit:false,Status:state('none','无执行记录'),Tasks:[],NextTasks:[],ExpectedPlayers:'2 人',Schedule:'未启用',Completion:'停止'}];
let presentation={LoginText:'当前登录：罐传精队 B54387',LoginContext:'第 2 / 2 项 · 精英收尾',CurrentStatus:state('running','进行中'),Cards:cards};
const target={uid:'123456789',instanceId:'fixture-instance',machineId:'fixture-machine',name:'本机执行端（模拟）',requestPrefixes:{orchestration:'fixture-orchestration-'}};
const data={PlayerUid:target.uid,InstanceId:target.instanceId,MachineId:target.machineId,ExecutorName:target.name,CapturedAtUtc:new Date().toISOString(),Presentation:presentation};
const replies={get:()=>({status:'ok',data:{...data,CapturedAtUtc:new Date().toISOString()}})};
const read=async(op,payload)=>{
  if(op==='room.orchestration.get')return replies.get();
  if(op==='room.orchestration.edit') { const room=cards.find(c=>c.Id===payload);return {status:'ok',data:{Revision:'fixture-revision',HasPeerSnapshot:true,Choices:cards.filter(c=>c.Id!==payload).map(c=>({SourceProfileId:payload,SourceServerUrl:'https://fixture.invalid/',SourceRoomCode:room.Identity,TargetProfileId:c.Id,TargetServerUrl:'https://fixture.invalid/',TargetRoomCode:c.Identity,TargetName:c.Name,RunAfterSwitch:false})),Snapshot:{Key:{ProfileId:payload,ServerUrl:'https://fixture.invalid/',RoomCode:room.Identity,PlayerUid:target.uid},Name:room.Name,CanEditPurchaseWaitingTask:payload==='c',PurchaseWaitingTaskJson:null,BgiPath:'',Names:room.Tasks.map(t=>t.Name),Types:room.Tasks.map(()=> 'group'),ExpectedPlayers:4,Schedule:'08:00',ScheduleRequiresConfirmation:false,ScheduleSuppressed:false,Completion:{Policy:0,SpecifiedTaskType:'group',SpecifiedTaskName:'',SpecifiedTaskPriority:0,SpecifiedStartMode:'default',SpecifiedStartTaskId:'',SpecifiedStartTaskName:'',SpecifiedConfigRevision:'',SpecifiedWorkflowId:'',RoomSwitch:null},QuickCommands:{'一键传奇':'GROUP:罐传精英'}}}}; }
  if(op==='room.orchestration.catalog')return {status:'ok',data:{Workflows:[{WorkflowId:'fixture-plan',Name:'候场计划'}],Target:payload.WorkflowId||payload.Name?{Type:payload.Type,WorkflowId:payload.WorkflowId,Name:payload.Name||'候场计划',Revision:'fixture-rev',Nodes:[{TaskId:'step-1',Name:'准备队伍',Enabled:false},{TaskId:'step-2',Name:'落单小怪',Enabled:true}]}:null}};
  if(op==='room.orchestration.names')return {status:'ok',data:{Groups:['罐传精英','精英收尾','地脉循环'],OneClicks:['每日准备']}};
  if(op==='room.orchestration.layout')return {status:'ok',data:null};
  throw new Error('隔离模拟不执行游戏任务或真实配置变更。');
};
window.roomOrchestration.mount(document.getElementById('roomOwnerView'),{target,read,operate:async()=>({status:'rejected',message:'隔离展示不发送任何操作'}),ready:()=>true,onMessage:()=>{},operationId:(_,id)=>'fixture-orchestration-'+id});
</script></body></html>`;
const parityApp=`<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>网页版联机助手 · 隔离验证</title><link rel="stylesheet" href="/control-room.css"><link rel="stylesheet" href="/control-room-owner.css"></head>
<body><main class="container"><h1>网页版联机助手</h1><p class="note">隔离测试数据；不连接实际助手或游戏。</p><section id="roomOwnerView"></section></main>
<script src="/control-room-owner.js"></script><script src="/control-room-execution.js"></script><script src="/control-room-tools.js"></script><script>
const escapeHtml=s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
const mtCredentialFor=()=>null, mtRoomOperationKind=()=> 'actions', mtDurable=op=>op.endsWith('.save')||op.endsWith('.run');
const mtSaveCredential=()=>{}, newRequestId=()=>crypto.randomUUID().replaceAll('-','');
const target={uid:'100000001',instanceId:'fixture-instance',machineId:'fixture-machine',name:'隔离测试执行端',online:true,local:true};
const fields=[{key:'联机队伍',label:'联机队伍',group:true,hint:'配置组使用的队伍。'},{key:'战斗超时',label:'战斗超时',group:false,hint:'秒'}];
let revision=0, groupValues={'联机队伍':'自动'}, taskValues={'战斗超时':'40'};
const result=()=>({snapshot:{roomCode:'B54387',uid:target.uid,instanceId:target.instanceId,session:'fixture-session',canWrite:true,relatedRooms:[],groups:['默认锄地组','周末锄地组'],values:{roomType:'hoeing',group:'默认锄地组',revision:'r'+revision,groupValues,groupOptions:{'联机队伍':['自动','第一队','第二队']},tasks:[{taskId:'test-task',enabled:true,name:'锄地一条龙（联机）',values:taskValues}]}},fields});
window.roomFixture={writes:0};
window.confirm=message=>{window.roomFixture.lastConfirmation=message;return true;};
async function send(t,op,data,o){
  if(t!==target)return {status:'rejected',message:'模拟发现目标已变化'};
  if(op==='web.identity')return {status:'ok',data:{instanceId:t.instanceId,machineId:t.machineId,owner:true,isExecutor:true,capabilities:['roomExecutionWebV1','roomHoldersWebV1','roomLogsWebV1','roomProfilesV1'],roomRequestPrefixes:{actions:'fixture-actions-'}}};
  if(op==='room.execution.web.get')return {status:'ok',data:data?result():{roomCode:'B54387',roomType:'hoeing',uid:t.uid}};
  if(op==='room.execution.web.save'){
    if(data.session!=='fixture-session'||data.revision!=='r'+revision)return {status:'rejected',message:'模拟拒绝旧修订'};
    window.roomFixture.writes++;revision++;
    if(data.taskId)Object.assign(taskValues,data.changes);else Object.assign(groupValues,data.changes);
    return {status:'ok',operationId:'fixture-actions-'+o.requestId,data:result(),message:'隔离环境已保存原设置'};
  }
  if(op==='room.profiles.get')return {status:'ok',revision:'profiles-fixture',data:{profiles:[{id:'current',name:'传三演示房间',isActiveRoom:true,hasPassword:true,serverUrl:'https://fixture.invalid',roomCode:'B54387',roomType:'chuansan',memberUids:[t.uid,'100000002','100000003','100000004']}],activeProfileId:'current',playerUid:t.uid,canEdit:true,roomSettingsVersion:1,activeRoomConfirmed:true}};
  if(op==='room.profiles.type')return {status:'ok',revision:'settings-fixture',data:{profileId:'current',roomCode:'B54387',roomType:'chuansan',effectiveRoomType:'chuansan',canEdit:true,members:[{uid:t.uid,name:'演示主号'},{uid:'100000002',name:'演示小号一'},{uid:'100000003',name:'演示小号二'},{uid:'100000004',name:'演示小号三'}],chuanSanSettings:{mainUids:[t.uid],holdersPerGroup:2,holderWorlds:30,mainWorlds:false,holdersFollow:false,prepareNext:true,stopOnAllExp:false}}};
  if(op==='room.logs.get')return {status:'ok',data:{roomCode:'B54387',day:'2027-01-02',canUpload:false,canNotify:false}};
  if(op==='room.holders.get')return {status:'ok',revision:'holders-fixture',data:{roomCode:'B54387',rows:[{uid:'100000008',name:'隔离测试小号',status:'online'}]}};
  return {status:'rejected',message:'隔离环境不发送真实操作'};
}
window.webRoomOwner.mount(document.getElementById('roomOwnerView'),{mode:'execution',targets:()=>[target],ready:()=>true,send});
</script></body></html>`;
const mockGateway=`(()=>{const rooms={B54387:[{playerUid:'100000001',playerName:'罐传精队 · A',clientInstanceId:'fixture-instance-a',machineId:'fixture-machine-a',connectionId:'fixture-conn-a',online:true,onlineReady:true,bgiStatus:'running',bgiVersion:'0.3.6',taskStatusAvailable:true,taskRunning:true,currentTaskName:'罐传精英',onlineHoeingGroupNames:['罐传精英'],onlineHoeingGroupTypes:['group'],hoeingCompletionAction:{policy:'resume',taskType:'group',taskName:'',startMode:'default'}}],C12345:[{playerUid:'100000002',playerName:'地脉房 · B',clientInstanceId:'fixture-instance-b',machineId:'fixture-machine-b',connectionId:'fixture-conn-b',online:true,bgiStatus:'stopped',taskStatusAvailable:true,onlineHoeingGroupNames:[],onlineHoeingGroupTypes:[],hoeingCompletionAction:{policy:'stop',taskType:'group',taskName:''}}]};class Hub{constructor(){this.callbacks={};this.connectionId='fixture-browser';}on(n,h){this.callbacks[n]=h}onreconnecting(h){this.reconnecting=h}onreconnected(h){this.reconnected=h}onclose(h){this.closed=h}start(){return Promise.resolve()}stop(){this.closed?.();return Promise.resolve()}async invoke(channel,e){const payload=e.payload||{};let data={ack:true};if(e.name==='session.hello')data={protocolVersion:3,capabilities:['hoeing.start.v2','hoeing.completionChoice.v1','hoeing.quickCommandCompletion.v1']};if(e.name==='control.joinRoom'){this.code=payload.roomCode;const p=rooms[this.code]||[];const update={full:true,revision:1,players:p};this.callbacks.evt?.({name:'control.playersUpdated',payload:update});data={success:true,playersUpdate:update};}if(e.name==='control.roomSnapshot')data={success:true,playersUpdate:{full:true,revision:1,players:rooms[this.code]||[]}};return {name:e.name,requestId:e.requestId,payload:data};}}class Builder{withUrl(){return this}withAutomaticReconnect(){return this}build(){return new Hub()}}window.signalR={HubConnectionBuilder:Builder};})();`;
http.createServer(async(req,res)=>{try{
    const pathname=new URL(req.url,base).pathname;
    if(pathname==='/'||pathname==='/fixture'){res.writeHead(200,{'Content-Type':'text/html; charset=utf-8','Cache-Control':'no-store'});return res.end(app);}
    if(pathname==='/tools'){res.writeHead(200,{'Content-Type':'text/html; charset=utf-8','Cache-Control':'no-store'});return res.end(parityApp);}
    if(pathname==='/product'){const html=(await readFile(path.join(root,'index.html'),'utf8')).replace('src="signalr.min.js"','src="/fixture-gateway.js"');res.writeHead(200,{'Content-Type':'text/html; charset=utf-8','Cache-Control':'no-store'});return res.end(html);}
    if(pathname==='/fixture-gateway.js'){res.writeHead(200,{'Content-Type':'text/javascript; charset=utf-8','Cache-Control':'no-store'});return res.end(mockGateway);}
    if(!/^\/(?:[a-z0-9-]+\.(?:js|css)|gengdi-avatars\/[a-z0-9-]+\.png)$/i.test(pathname)){res.writeHead(404);return res.end();}
    const filename=path.join(root,pathname.slice(1));const body=await readFile(filename);
    res.writeHead(200,{'Content-Type':pathname.endsWith('.png')?'image/png':pathname.endsWith('.css')?'text/css; charset=utf-8':'text/javascript; charset=utf-8','Cache-Control':'no-store'});res.end(body);
}catch{res.writeHead(404);res.end();}}).listen(8957,'127.0.0.1',()=>console.log('synthetic room UI fixture: '+base));
