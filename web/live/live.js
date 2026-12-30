const $=id=>document.getElementById(id)
const tabs=['现场','出发名单','成绩','对阵图']
const icons=['M4 4v16h16 M8 15l4-6 4 3 5-9','M8 5h13M8 12h13M8 19h13M3 5h1M3 12h1M3 19h1','M3 20h18V10h-6V4H9v10H3zM9 14v6m6-10v10','M2 4h6v7h8V4h6M2 20h6v-9m8 0v9h6']
const steps=[28,24,1]
let group=0,tab=0,query='',unit='',only=false,chosen=0,timer=null,round=0,showFinal=false
let stars=new Set()
try{stars=new Set(JSON.parse(localStorage.getItem('ot-demo-stars')||'[]'))}catch{}
let data,step,mixed
const updated=steps.map(()=>new Date())
const go=(i,label)=>'<button data-tab="'+i+'">'+label+' ›</button>'
const bib=a=>'<span class="bib">'+num(a.id)+'</span>'
const note=t=>'<div class="empty">'+t+'</div>'
const tag=t=>'<span class="tag">'+t+'</span>'
function table(headers,body){
 return '<table><thead><tr>'+headers.split('|').map(h=>'<th>'+h+'</th>').join('')+'</tr></thead><tbody>'+body+'</tbody></table>'
}
function line(label,a,right='',now=false){
 return '<div class="line '+(now?'now':'')+'"><small>'+label+'</small>'+bib(a)+'<b>'+a.name+'</b><small>'+a.unit+'</small><strong>'+right+'</strong></div>'
}
function field(){
 const {starts,rows,stage,heats,final}=data
 if(mixed){
  const count=step<3?step:step-3
  return '<section><h2>'+stage+go(2,'分项成绩')+'</h2><progress value="'+count+'" max="2"></progress><div class="sub">已确认 '+count+' / 2 个分项 · 两项用时直接相加</div></section>'+teamTable(step>=3)
 }
 if(step>=33){
  const current=heats.find(h=>h.current)
  return '<section><h2>'+stage+go(3,'对阵图')+'</h2><progress value="'+(step-33)+'" max="3"></progress><div class="sub">已确认 '+(step-33)+' / 3 场 · 只判名次</div></section>'+
  (current?heat(current):ranking(final,true))+
  (step>33 && current?heat(heats[step-34]):'')
 }
 const n=step>=16?step-16:step
 const recent=starts.slice(Math.max(0,n-3),n).reverse()
 return '<section><h2>比赛进度 <span>'+n+' / 16</span></h2><progress value="'+n+'" max="16"></progress>'+
 (step===32?note('两轮已结束，等待确认晋级名单'):
 line('当前出发',starts[n],tag('待确认'),true)+(n<15?line('下一位',starts[n+1]):''))+
 '</section><section><h2>最近确认 <small>本轮用时 · 秒</small></h2>'+
 (recent.map(a=>line('号码',a,time(step>=16?a.second:a.first))).join('')||note('本轮暂无确认成绩'))+
 '</section><section><h2>暂列前四'+go(2,'完整排名')+'</h2>'+ranking(rows.slice(0,4),false,true)+'</section>'
}
function filtered(a){
 return (!only||stars.has(a.id))&&(!unit||unit===a.unit)&&[a.name,a.unit,num(a.id)].some(v=>v.includes(query.trim()))
}
function list(){
 let items=data.starts
 if(mixed&&step>=3)items=data.rows
 if(!mixed&&step>=33)items=data.heats.flatMap(h=>h.list.map((a,i)=>({...a,heat:h.name,pos:i+1,status:h.done?'已确认':h.current?'当前组':'待出发'})))
 const body=items.map((a,i)=>{
  if(!filtered(a))return ''
  const active=step===(round-1)*16+i
  const status=a.status||(mixed?data.stage:(round===1?a.first:a.second)!=null?'已完成':active?'当前出发':'待出发')
  return '<tr class="'+(status==='当前出发'||status==='当前组'?'now':'')+'"><td>'+(a.pos||i+1)+'</td><td>'+num(a.id)+'</td><td class="name"><b>'+a.name+'</b><small>'+(a.heat||a.unit)+'</small></td><td>'+status+'</td><td><button class="star '+(stars.has(a.id)?'on':'')+'" aria-label="关注'+a.name+'" aria-pressed="'+stars.has(a.id)+'" data-star="'+a.id+'">'+(stars.has(a.id)?'★':'☆')+'</button></td></tr>'
 }).join('')
 return '<section>'+table('顺序|号码|'+(mixed?'队伍':'选手')+'|状态|关注',body)+(body?'':note('没有符合条件的出发记录'))+'</section>'
}
function ranking(items,final=false,brief=false){
 const body=items.map((a,i)=>{
  if(!brief&&!filtered(a))return ''
  const status=final?(i<4?'大决赛':i<8?'半决赛':'资格赛'):a.rank<=8?(step>=33?'已晋级':'晋级区'):'—'
  return '<tr><td>'+(final?i+1:a.rank)+'</td><td>'+num(a.id)+'</td><td class="name"><b>'+a.name+'</b><small>'+a.unit+'</small></td>'+
  (final?'':(brief?'':'<td>'+time(a.first)+'</td><td>'+time(a.second)+'</td>')+'<td><b>'+time(a.best)+'</b></td>')+
  (brief?'<td>+'+time(a.best-items[0].best)+'</td>':'<td>'+(a.rank<=8&&!final?tag(status):status)+'</td>')+'</tr>'+
  (!final&&!brief&&a.rank===8&&!unit&&!query?'<tr class="cutline"><td colspan="7">'+(step>=33?'已确认晋级 8 人':'暂列晋级线 · 待确认')+'</td></tr>':'')
 }).join('')
 return table('名次|号码|选手|'+(final?'依据':brief?'最佳|差距':'一轮|二轮|最佳|状态'),body)+(body?'':note('暂无匹配成绩'))
}
function teamTable(fin){
 const items=fin?(data.final.length?data.final:data.rows):data.rows
 return '<section><h2>'+(fin?'决赛':'预赛')+'成绩<small>单位 · 秒</small></h2>'+table('排名|队伍|男子|女子|总用时',items.map((a,i)=>'<tr><td>'+((fin?a.sum:a.total)==null?'—':i+1)+'</td><td>'+a.name+'</td><td>'+time(fin?a.a:a.man,3)+'</td><td>'+time(fin?a.b:a.woman,3)+'</td><td><b>'+time(fin?a.sum:a.total,3)+'</b></td></tr>').join(''))+'<div class="sub">'+(step<2?'等待两项确认':step===2?'待确认入围名单':fin&&step<5?'等待决赛分项确认':fin?'最终排名':'前四队已确认入围')+'</div></section>'
}
function heat(h){
 return '<section class="heat"><h2>'+h.name+'<small>'+(h.done?'已确认':h.current?'待判读':'待定')+'</small></h2>'+
 (h.done?h.result:h.list).map((a,i)=>'<button data-ath="'+a.id+'" class="'+(chosen===a.id?'chosen':'')+'">'+bib(a)+'<b>'+a.name+'</b><small>'+a.unit+'</small>'+(h.done?(i<2&&h.name!=='大决赛'?tag('晋级'):'')+' 第 '+(i+1)+' 名':'')+'</button>').join('')+
 (h.list.length<4?note('等待半决赛结果'):'')+'</section>'
}
function bracket(){
 if(mixed)return '<section><h2>混合团体 · 计时赛</h2><div class="sub">男女两项相加，预赛前四队进入决赛。</div></section>'+teamTable(false)+(step>=3?teamTable(true):'')
 if(step<33)return '<section>'+note('资格赛晋级名单确认后，将显示 8 人对阵图')+'<div class="sub">可从下方演示菜单选择「半决赛」。</div></section>'
 const [a,b,c]=data.heats
 return '<div class="sub">点击选手追踪晋级路径，再次点击取消</div><div class="tree"><div class="semis">'+heat(a)+heat(b)+'</div><div class="final">'+heat(c)+'</div></div>'
}
function content(){
 if(tab===1)return list()
 if(mixed)return (step>=3?teamTable(true):'')+teamTable(false)
 const fin=showFinal&&data.final.length>0
 return '<section><h2>'+(fin?'最终排名':step>=33?'资格赛排名':'资格赛暂列排名')+'<small>'+(fin?'按淘汰阶段排序':'取最佳 · 秒')+'</small></h2>'+ranking(fin?data.final:data.rows,fin)+'</section>'
}
function render(){
 step=steps[group];mixed=group===2
 data=snapshot(group,step)
 $('division').selectedIndex=group
 $('stage').textContent=data.stage
 $('stamp').textContent='更新 '+updated[group].toLocaleTimeString('zh-CN',{hour12:false})
 const buttons=mixed?['确认男子','确认女子','确认入围','确认男子','确认女子']:null
 $('next').textContent=step===data.max?'再演示':mixed?buttons[step]:step<32?'确认下一人':step===32?'确认晋级':'确认名次'
 $('play').textContent=timer?'暂停演示':'自动演示'
 const jumps=mixed?[[0,'男子预赛'],[1,'女子预赛'],[2,'确认入围'],[3,'男子决赛'],[4,'女子决赛'],[5,'最终排名']]:[[0,'第一轮'],[16,'第二轮'],[28,'第二轮中段'],[32,'确认晋级'],[33,'半决赛'],[35,'大决赛'],[36,'最终排名']]
 $('jump').innerHTML='<option value="">演示进度</option>'+jumps.map(([id,t])=>'<option value="'+id+'">'+t+'</option>').join('')
 document.querySelector('nav').innerHTML=tabs.map((t,i)=>'<button data-tab="'+i+'" class="'+(tab===i?'on':'')+'" aria-current="'+(tab===i?'page':'false')+'"><svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round"><path d="'+icons[i]+'"/></svg>'+t+'</button>').join('')
 if(tab===0||tab===3){$('page').innerHTML=tab===0?field():bracket();return}
 const filter=tab===1||!mixed
 const rounds=!mixed&&tab===1&&step<33
 const toggle=(id,text,on)=>'<button id="'+id+'" class="'+(on?'on':'')+'">'+text+'</button>'
 $('page').innerHTML=(filter?'<div class="toolbar"><input id="query" type="search" aria-label="查找" placeholder="号码、姓名或队伍">'+(tab===1?toggle('follow','★ 已关注',only):'<select id="unit" aria-label="筛选队伍"><option value="">全部队伍</option>'+districts.map(d=>'<option>'+d+'队</option>').join('')+'</select>')+'</div>':'')+
 (rounds?'<div class="toolbar">'+toggle('one','第一轮',round===1)+toggle('two','第二轮',round===2)+'</div>':'')+
 (!mixed&&tab===2&&data.final.length?'<div class="toolbar">'+toggle('qual','资格赛',!showFinal)+toggle('fin','最终排名',showFinal)+'</div>':'')+'<div id="content">'+content()+'</div>'
 if(filter){
  $('query').value=query
  $('query').oninput=e=>{query=e.target.value;$('content').innerHTML=content()}
  $('query').onfocus=stop
 }
 if($('unit')){$('unit').value=unit;$('unit').onchange=e=>{unit=e.target.value;$('content').innerHTML=content()}}
}
function stop(){clearInterval(timer);timer=null;$('play').textContent='自动演示'}
function clearFilters(){unit=query='';only=false;chosen=0}
function move(n){
 updated[group]=new Date();steps[group]=n;round=n>=16?2:1
 showFinal=n===data.max
 if(showFinal)stop()
 render()
}
$('division').onchange=e=>{
 stop();clearFilters();group=e.target.selectedIndex
 round=steps[group]>=16?2:1;showFinal=steps[group]===(group===2?5:36);render();scrollTo(0,0)
}
$('jump').onchange=e=>{
 if(!e.target.value)return
 const n=Number(e.target.value)
 stop();clearFilters();tab=n===data.max?2:!mixed&&n>=33?3:0;move(n);scrollTo(0,0)
}
$('next').onclick=()=>{stop();if(step===data.max){tab=0;clearFilters();move(0)}else move(step+1)}
$('play').onclick=()=>{
 if(timer)return stop()
 if(step===data.max){tab=0;clearFilters();move(0)}
 timer=setInterval(()=>move(step+1),3000);render()
}
document.addEventListener('visibilitychange',()=>{if(document.hidden)stop()})
document.addEventListener('click',event=>{
 const el=event.target.closest('button')
 if(!el)return
 const {tab:t,star,ath}=el.dataset
 if(t!=null){tab=Number(t);clearFilters();scrollTo(0,0)}
 else if(star){
  const id=Number(star)
  if(stars.has(id))stars.delete(id);else stars.add(id)
  try{localStorage.setItem('ot-demo-stars',JSON.stringify([...stars]))}catch{}
 }else if(ath)chosen=chosen===Number(ath)?0:Number(ath)
 else if(el.id==='follow')only=!only
 else if(el.id==='one'||el.id==='two')round=el.id==='one'?1:2
 else if(el.id==='qual'||el.id==='fin')showFinal=el.id==='fin'
 else return
 render()
})
round=2
render()