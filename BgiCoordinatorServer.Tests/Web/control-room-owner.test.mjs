import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import { dom, flush, plain } from './desktop-control-harness.mjs';

const source = readFileSync(new URL('../../BgiCoordinatorServer/wwwroot/control-room-owner.js', import.meta.url), 'utf8');
const roster = ['123456789','223456789','323456789','423456789'].map((uid,i)=>({uid,name:`登记成员 ${i+1}`}));
const profiles = ['ROOM01','ROOM02','ROOM03'].map((roomCode,i)=>({id:String(i+1),name:`房间 ${i+1}`,roomCode,
    roomType:'auto',serverUrl:'https://fixture.invalid',memberUids:[roster[0].uid],expectedPlayers:3,hasPassword:true,
    isActiveRoom:i===0,isLocalRoom:i===0,canRemove:i!==0}));
const chuan = {mainUids:[roster[1].uid,roster[0].uid],holdersPerGroup:2,holderWorlds:17,mainWorlds:false,
    holdersFollow:false,prepareNext:true,stopOnAllExp:false};
const pot = {holderUids:[roster[1].uid],mainWorlds:true,holderWorlds:false,limit:4};
const purchase = {holderUids:roster.slice(1).map(m=>m.uid),mainOnlineWaitSeconds:0,finalOnlineWaitSeconds:3601,
    holderPreparationWaitSeconds:7,gatheringRecoveryWaitSeconds:59,shortRouteMode:false};
const fields = { chuansan:'chuanSanSettings', pot:'potSettings', purchase:'purchaseSettings' };

function fixture(t, options={}){
    const {document}=dom(), root=document.createElement('main');document.body.appendChild(root);
    const Element=root.constructor, matches=Element.prototype.matches;
    Element.prototype.matches=function(selector){
        const attr=/^\[data-([a-z-]+)\]$/.exec(selector);
        return matches.call(this,selector)||!!attr&&Object.hasOwn(this.dataset,attr[1].replace(/-([a-z])/g,(_,letter)=>letter.toUpperCase()));
    };
    Element.prototype.append=function(...children){for(const child of children){
        if(typeof child==='string'){const node=document.createElement('span');node.textContent=child;this.appendChild(node);}
        else this.appendChild(child);
    }};
    Element.prototype.prepend=function(child){child.parentElement=this;this.children.unshift(child);};
    Element.prototype.after=function(child){child.parentElement=this.parentElement;this.parentElement.children.splice(this.parentElement.children.indexOf(this)+1,0,child);};
    Element.prototype.closest=function(selector){return this.matches(selector)?this:this.parentElement?.closest(selector)||null;};
    Element.prototype.replaceChildren=function(...children){this.textContent='';this.append(...children);};
    Element.prototype.reportValidity=()=>true;
    Element.prototype.focus=function(){document.activeElement=this;};
    Object.defineProperties(Element.prototype,{
        childElementCount:{get(){return this.children.length;}},
        options:{get(){return this.children.filter(x=>x.tagName==='OPTION');}},
        elements:{get(){return Object.fromEntries(this.querySelectorAll('[name]').map(e=>[e.getAttribute('name'),e]));}},
        isConnected:{get(){let el=this;while(el.parentElement?.children.includes(el))el=el.parentElement;return el===document.body;}}
    });
    function Option(label,value){const el=document.createElement('option');el.textContent=label;el.value=value;return el;}
    const state = new Map([
        ['1',{type:'chuansan',settings:plain(chuan),revision:'shared1'}],
        ['2',{type:'pot',settings:plain(pot),revision:'shared2'}],
        ['3',{type:'purchase',roomType:'auto',settings:plain(purchase),revision:'shared3'}]
    ]);
    const ownProfiles=plain(profiles);
    const target={uid:roster[0].uid,instanceId:'instance',machineId:'machine',local:true,online:true};
    const requests=[], storage=new Map(), waiting=[];
    let serial=0, profileRevision='profiles1', ready=true;
    const context=vm.createContext({document,Option,confirm:()=>true,setTimeout,clearTimeout,
        localStorage:{getItem:k=>storage.get(k),setItem:(k,v)=>storage.set(k,v)},
        escapeHtml:s=>String(s??'').replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c])),
        mtRoomOperationKind:()=> 'profiles', mtDurable:op=>['room.profiles.save','room.profiles.create'].includes(op),
        newRequestId:()=>String(++serial),mtCredentialFor:()=>null,
        roomOrchestration:{purchaseWaitingEditor({profileId}) {waiting.push(profileId);return {changes:()=>null};}}});
    context.window=context;
    vm.runInContext(source,context);
    const shell=context.webRoomOwner.mount(root,{targets:()=>[target],ready:()=>ready,async send(executor,operation,payload,request){
        assert.equal(executor,target);
        requests.push({operation,payload:payload===undefined?undefined:plain(payload),request});
        if(operation==='web.identity')return {status:'ok',data:{instanceId:target.instanceId,machineId:target.machineId,owner:options.owner!==false,
            isExecutor:true,capabilities:['roomProfilesV1'],roomRequestPrefixes:{profiles:'profiles-owner-'}}};
        if(operation==='room.profiles.get')return {status:'ok',revision:profileRevision,data:{profiles:plain(ownProfiles),activeProfileId:'1',
            playerUid:target.uid,roomSettingsVersion:1,canEdit:true,canCreate:true,maxProfiles:5,defaultServerUrl:'https://fixture.invalid'}};
        if(operation==='room.profiles.type'){
            const current=state.get(payload), profile=ownProfiles.find(p=>p.id===payload);
            const reply={status:'ok',revision:current.revision,data:{profileId:payload,RoomCode:profile.roomCode,roomType:current.roomType??current.type,
                effectiveRoomType:current.type,members:plain(roster),canEdit:true,canEditPurchaseWaitingTask:current.type==='purchase'&&!current.settings.holderUids.includes(target.uid),
                [fields[current.type]]:plain(current.settings)}};
            return options.read?.(payload,reply)??reply;
        }
        if(operation==='room.profiles.legacyCode')return {status:'ok',data:{roomCode:'GEN001'}};
        if(operation==='room.profiles.save'||operation==='room.profiles.create'){
            const id='profiles-owner-'+request.requestId;
            if(options.write)return options.write(payload,request,id);
            assert.equal(request.expectedRevision,profileRevision);
            if(payload.sharedSettings){
                const old=state.get(payload.profileId), edit=payload.sharedSettings;
                assert.equal(edit.revision,old.revision);
                assert.equal(edit.roomType,old.type);
                old.settings=plain(edit[fields[old.type]]);old.revision+='-saved';
                return {status:'ok',operationId:id,message:'执行端已读回并确认共享设置'};
            }
            const profile=ownProfiles.find(p=>p.id===payload.profileId);
            if(profile)profile.name=payload.name;
            profileRevision+='-saved';
            return {status:'ok',operationId:id,data:{id:profile?.id||'1'}};
        }
        throw new Error(`意外请求 ${operation}`);
    }});
    t.after(()=>shell.dispose());
    const q=s=>root.querySelector(s), clean=()=>flush(), form=()=>q('form');
    const activate=p=>q(`[data-profile="${p}"]`).click();
    const field=name=>form().elements[name];
    const check=(name,value)=>{const input=field(name);input.checked=value;input.closest('fieldset').oninput({target:input});};
    const set=(name,value,section)=>{const input=field(name);input.value=String(value);
        if(section==='shared')input.closest('fieldset').oninput({target:input});
        else {form().oninput({target:input});input.onchange?.({target:input});}
    };
    return {root,state,requests,storage,waiting,q,clean,activate,field,check,set,disconnect(){ready=false;shell.refresh();},
        save(){q('[data-settings-save]').click();}, saveProfile(){form().onsubmit({preventDefault(){}});},
        writes:()=>requests.filter(r=>r.operation==='room.profiles.save'||r.operation==='room.profiles.create')};
}

test('只写所选登记成员变动的白名单昵称，不重写组队或采集设置', async t=>{
    const x=fixture(t,{read:(_,reply)=>({...reply,data:{...reply.data,gameNicknames:{[roster[0].uid]:'原昵称'}}}),
        write:(_payload,_request,id)=>({status:'ok',operationId:id,message:'服务器已确认游戏昵称白名单'})});
    await x.clean();
    const input=x.q('[data-game-nickname]');
    assert.equal(input.value,'原昵称');
    input.value=' 新昵称 ';input.oninput({stopPropagation(){}});
    x.save();await x.clean();
    assert.deepEqual(x.writes()[0].payload,{profileId:'1',sharedSettings:{roomType:'chuansan',revision:'shared1',gameNicknames:{[roster[0].uid]:' 新昵称 '}}});
});

test('传三按登记房型、名单、分组和四项开关回显，独立使用原房间和原修订保存并读回',async t=>{
    const x=fixture(t); await x.clean();
    assert.equal(x.field('roomType').value,'chuansan');
    assert.equal(x.field('expectedPlayers').closest('label').hidden,true);
    assert.match(x.q('[data-room-type-status]').textContent,/传三/);
    assert.match(x.q('[data-settings-roles]').textContent,/2 主 \+ 2 小 · 计划 8 整组，剩余 1/);
    assert.equal(x.field('holdersPerGroup').options.length,2);
    assert.equal(x.field('prepareNext').checked,true);
    assert.equal(x.field('holdersFollow').checked,false);
    assert.match(x.q('[data-room-settings]').textContent,/登记成员 4/);
    x.check('holdersFollow',true);x.check('stopOnAllExp',true);
    x.save();await x.clean();
    const one=x.writes()[0];
    assert.deepEqual(one.payload,{profileId:'1',sharedSettings:{revision:'shared1',roomType:'chuansan',
        chuanSanSettings:{...chuan,holdersFollow:true,stopOnAllExp:true}}});
    assert.equal(one.request.expectedRevision,'profiles1');
    assert.equal(x.field('stopOnAllExp').checked,true);
    assert.equal(x.field('holdersFollow').checked,true);
    assert.equal(x.requests.filter(r=>r.operation==='room.profiles.type').length,2);
    assert.equal(x.state.get('2').revision,'shared2');
    assert.equal(x.q('[data-settings-save]').disabled,true);
});

test('罐子设置可单独修改已登记的未登录房间，无世界来源时不发送',async t=>{
    const x=fixture(t);await x.clean();x.activate('2');await x.clean();
    assert.equal(x.field('roomType').value,'pot');
    assert.equal(x.field('limit').value,'4');
    x.check('mainWorlds',false);x.save();await x.clean();
    assert.equal(x.writes().length,0);assert.match(x.q('[data-owner-status]').textContent,/至少选择一种/);
    x.check('holderWorlds',true);x.set('limit',6,'shared');x.save();await x.clean();
    assert.deepEqual(x.writes()[0].payload,{profileId:'2',sharedSettings:{revision:'shared2',roomType:'pot',
        potSettings:{holderUids:pot.holderUids,mainWorlds:false,holderWorlds:true,limit:6}}});
    assert.equal(x.field('limit').value,'6');
    assert.deepEqual(x.state.get('1').settings,chuan);
});

test('自动识别的团购从真实共享快照回显，非整数秒被阻止，短线开关和四项等待均正确提交',async t=>{
    const x=fixture(t);await x.clean();x.activate('3');await x.clean();
    assert.equal(x.field('roomType').value,'auto');
    assert.match(x.q('[data-room-type-status]').textContent,/自动识别为团购/);
    assert.equal(x.field('expectedPlayers').closest('label').hidden,true);
    assert.deepEqual(x.waiting,['3']);
    assert.equal(x.field('finalOnlineWaitSeconds').value,'3601');
    x.set('finalOnlineWaitSeconds','2.5','shared');x.save();await x.clean();
    assert.match(x.q('[data-owner-status]').textContent,/非负整数秒/);
    assert.equal(x.writes().length,0);
    x.set('finalOnlineWaitSeconds',61,'shared');x.check('shortRouteMode',true);x.save();await x.clean();
    assert.deepEqual(x.writes()[0].payload.sharedSettings.purchaseSettings,{...purchase,finalOnlineWaitSeconds:61,shortRouteMode:true});
    assert.equal(x.field('shortRouteMode').checked,true);
});

test('旧服务器不暴露未确认的短线开关；实际占位小号没有个人等待任务入口',async t=>{
    const x=fixture(t);x.state.get('3').settings={...purchase,holderUids:roster.slice(0,3).map(m=>m.uid),shortRouteMode:null};
    await x.clean();x.activate('3');await x.clean();
    assert.equal(x.field('shortRouteMode'),undefined);
    assert.equal(x.q('[data-room-waiting]').hidden,true);
    assert.equal(x.waiting.length,0);
    x.set('mainOnlineWaitSeconds',5,'shared');x.save();await x.clean();
    assert.equal('shortRouteMode' in x.writes()[0].payload.sharedSettings.purchaseSettings,false);
});

test('房间档案备注／名称正常保存，不把识别出的传三配置重新发送或清空',async t=>{
    const x=fixture(t);await x.clean();
    x.set('name','房间新名称');x.saveProfile();await x.clean();
    const one=x.writes()[0];assert.equal(one.payload.name,'房间新名称');assert.equal(one.payload.profileId,'1');
    for(const name of ['roomType','sharedSettings','chuanSanSettings','settingsRevision']) assert.equal(one.payload[name],undefined);
    assert.deepEqual(x.state.get('1').settings,chuan);
    assert.equal(x.field('roomType').value,'chuansan');
});

test('传三建房随已验证的分组和世界设置提交；现有房间改为传三必须带原服务器修订',async t=>{
    const x=fixture(t,{write:(_,__,id)=>({status:'rejected',operationId:id,message:'隔离测试不变更房间'})});await x.clean();
    x.activate('2');await x.clean();x.set('roomType','chuansan');x.saveProfile();await x.clean();
    assert.equal(x.writes()[0].payload.settingsRevision,'shared2');
    assert.equal(x.writes()[0].payload.roomType,'chuansan');
    assert.deepEqual(x.writes()[0].payload.chuanSanSettings.mainUids,[roster[0].uid]);
    x.q('[data-add]').click();x.set('roomType','chuansan');x.set('name','新传三');x.set('password','fixture-only');
    x.q('[data-create]').click();await x.clean();
    const built=x.writes()[1];assert.equal(built.operation,'room.profiles.create');assert.equal(built.payload.roomCode,'');
    assert.equal(built.payload.roomType,'chuansan');assert.equal(built.payload.chuanSanSettings.holderWorlds,30);
    assert.deepEqual(built.payload.chuanSanSettings.mainUids,[roster[0].uid]);
});

test('未授权不读取设置；迟到的原房读取不覆盖新的档案',async t=>{
    const denied=fixture(t,{owner:false});await denied.clean();
    assert.ok(denied.q('[data-owner-authorize]'));assert.deepEqual(denied.requests.map(r=>r.operation),['web.identity']);
    let complete;
    const x=fixture(t,{read:(id,reply)=>id==='1'?new Promise(r=>{complete=()=>r(reply);}):reply});await x.clean();
    assert.equal(x.q('[data-settings-save]'),null);
    x.activate('2');await x.clean();complete();await x.clean();
    assert.equal(x.field('roomType').value,'pot');assert.equal(x.field('limit').value,'4');
    assert.equal(x.field('holdersPerGroup'),undefined);
});

test('房间或档案编号不匹配的回包不可用于编辑或保存',async t=>{
    const x=fixture(t,{read:(id,reply)=>({...reply,data:{...reply.data,profileId:id==='1'?'2':id,RoomCode:'OTHER1'}})});
    await x.clean();
    assert.match(x.q('[data-room-type-status]').textContent,/未采用该设置/);
    assert.equal(x.field('roomType').value,'auto');
    assert.equal(x.field('roomType').disabled,true);
    assert.equal(x.q('[data-settings-save]'),null);
    assert.equal(x.writes().length,0);
});

test('共享写入缺失原回执时保留待核对，不再发送；断开后停止编辑',async t=>{
    const x=fixture(t,{write:()=>({status:'ok',message:'缺失原编号'})});await x.clean();
    x.check('prepareNext',false);x.save();await x.clean();
    assert.equal(x.writes().length,1);
    assert.ok(x.q('[data-room-profile-pending]'));
    assert.match(x.q('[data-owner-status]').textContent,/回执编号缺失/);
    assert.equal(x.q('[data-settings-save]').disabled,true);
    x.save();await x.clean();assert.equal(x.writes().length,1);
    x.disconnect();assert.equal(x.field('roomType').disabled,true);
    assert.ok([...x.storage.values()].every(value=>!value.includes('holderWorlds')));
});
