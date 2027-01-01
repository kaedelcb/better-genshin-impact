// Owner tools reuse the selected executor's room membership; a browser room password alone does not enable them.
(() => {
    const pick=(obj,key)=>obj?.[key] ?? obj?.[key[0].toUpperCase()+key.slice(1)];
    const holderStatus={online:'在线',stopped:'已停止',closed:'已关闭',failed:'失败',stale:'状态过期',cancelled:'已取消',expired:'已过期',
        missingAction:'缺少绑定动作',unbound:'未绑定',closeSent:'已发送关闭',notOnline:'不在线',queued:'已排队',starting:'启动中',
        closing:'关闭中',idle:'空闲',unknown:'结果未知'};
    function make(tag,text,cls) {
        const node=document.createElement(tag); if(text)node.textContent=text; if(cls)node.className=cls; return node;
    }
    function mount(host,adapter,kind) {
        const logs=kind==='logs', prefix=logs?'room.logs.':'room.holders.';
        let closed=false,busy=false;
        const panel=make('section','','panel'), body=make('div'), status=make('p','','note');
        status.setAttribute('role','status');
        const refresh=make('button','刷新','btn btn-secondary');refresh.type='button';
        panel.append(make('h3',logs?'房间日志备份':'小号管理'),refresh,status,body);host.append(panel);
        const current=()=>!closed&&adapter.ready()&&panel.isConnected;
        async function load() {
            if(!current()||busy)return;
            busy=true;refresh.disabled=true;body.replaceChildren();status.textContent='正在核对执行端和房间…';
            try {
                const reply=await adapter.read(prefix+'get'); if(!current())return;
                const data=reply.data, roomCode=pick(data,'roomCode'), revision=reply.revision;
                if(!roomCode||!logs&&!revision)throw new Error('执行端房间或小号绑定未确认。');
                body.append(make('p',`房间 ${roomCode}${logs?' · '+pick(data,'day'):''}`,'note'));
                const actions=make('div','','room-owner-actions');
                let getTargets=()=>[];
                function addAction(action,title,enabled=true) {
                    const b=make('button',title,'btn btn-secondary'); b.type='button'; b.disabled=!enabled;
                    b.addEventListener('click',async()=>{
                        if(!current()||busy)return;
                        const selected=getTargets();
                        if(!logs&&!selected.length){status.textContent='请选择要操作的小号。';return;}
                        const names=selected.map(x=>x.name+'（'+x.uid+'）').join('、');
                        if(!confirm(`房间 ${roomCode}：${title}${names?' '+names:''}？`))return;
                        busy=true; const wasDisabled=new Map([...actions.querySelectorAll('button')].map(x=>[x,x.disabled]));
                        actions.querySelectorAll('button').forEach(x=>x.disabled=true);refresh.disabled=true;
                        try {
                            const r=await adapter.operate(prefix+'run',{roomCode,action,day:pick(data,'day'),targets:selected.map(x=>x.uid)},
                                {label:title,timeout:logs?85000:30000,expectedRevision:revision});
                            if(current())status.textContent=r.message||'执行端已返回，请刷新核对结果。';
                        }catch(error){ if(current())status.textContent=error.message; }
                        finally{busy=false;refresh.disabled=false;for(const [x,value] of wasDisabled)x.disabled=value;}
                    });
                    actions.append(b);
                }
                if(logs){
                    addAction('upload','备份执行端当天本房日志',pick(data,'canUpload')===true);
                    addAction('notify','通知全员备份',pick(data,'canNotify')===true);
                    if(!pick(data,'canUpload')&&!pick(data,'canNotify'))body.append(make('p','当前房间或执行端未授权备份，可在「嘟嘟可 → 远程日志」查看允许下载的日志。','note'));
                }else{
                    const rows=pick(data,'rows')||[], choices=[];
                    const group=make('fieldset');group.append(make('legend','选择已绑定小号'));
                    for(const row of rows){
                        const uid=pick(row,'uid'), name=pick(row,'name')||uid;
                        if(!uid)continue;
                        const label=make('label'),box=make('input');box.type='checkbox';
                        const state=holderStatus[pick(row,'status')]||'状态待确认';
                        label.append(box,document.createTextNode(` ${name}（${uid}） · ${state}`));
                        if(pick(row,'detail'))label.append(make('small',pick(row,'detail'),'note'));
                        group.append(label);choices.push({box,uid,name});
                    }
                    if(!choices.length)group.append(make('p','此房间尚无已绑定的小号。首次安装和配对仍在 PC 助手完成。','note'));
                    getTargets=()=>choices.filter(x=>x.box.checked);
                    group.className='room-web-holder-choices';body.append(group);
                    addAction('start','启动',!!choices.length);addAction('stop','关闭',!!choices.length);
                    addAction('cancelStart','撤销启动请求',!!choices.length);addAction('cancelStop','撤销关闭请求',!!choices.length);
                }
                body.append(actions);status.textContent='';
            }catch(error){if(current())status.textContent=error.message;}
            finally{busy=false;refresh.disabled=false;}
        }
        refresh.addEventListener('click',load);void load();
        return {dispose(){closed=true;panel.remove();}};
    }
    window.webRoomLogTools={mount:(host,adapter)=>mount(host,adapter,'logs')};
    window.webRoomHolderTools={mount:(host,adapter)=>mount(host,adapter,'holders')};
})();
