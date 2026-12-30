'use strict'
const remote=location.protocol==='https:'
const $ = id => document.getElementById(id)
const tabs = ['现场','出发名单','成绩','对阵图']
const icons = ['M4 4v16h16 M8 15l4-6 4 3 5-9','M8 5h13M8 12h13M8 19h13M8 5h13M3 5h1M3 12h1M3 19h1','M3 20h18V10h-6V4H9v10H3zM9 14v6','M2 4h6v7h8V4h6M2 20h6v-9m8 0v9h6']
const node = (tag, text, cls) => {
  const e = document.createElement(tag)
  if (cls) e.className = cls
  if (text != null) e.textContent = text
  return e
}
let heatView=true,heatChoice,roundChoice, etag, board, selected, tab=0, highlighted, busy=false, pinned=false
const followKey=()=>location.pathname+'|'+selected
function followed(){
  try{return localStorage.getItem(followKey())||''}catch{return ''}
}
const current = () => board?.flights.find(f=>f.name===selected)
const query = () => $('query').value.trim()
const number = (panel,row) => panel.columns.flatMap((key,i)=>key.includes('号')?row[i].split(' / '):[])
function identity(value,withBib=true){
  const block=node('span',null,'identity')
  for(const person of value.split(' / ')){
    const split=person.lastIndexOf(' ')
    const bib=person.slice(split+1)
    const details=split<0?'':person.slice(0,split)
    const match=details.match(/^(.*)（([^（）]+)）$/u)
    const name=match?match[1]:details
    const line=node('span',withBib?[bib,name].filter(Boolean).join('  '):name||'—','person')
    if(match)line.append(node('small',match[2]))
    block.append(line)
  }
  return block
}
function table(panel, tracing=false){
  const section=node('section')
  section.append(node('h2',panel.title))
  const wrap=node('div',null,'scroll')
  if(panel.columns.includes('总用时')&&panel.columns.includes('男子'))wrap.classList.add('times')
  const t=node('table')
  const header=t.createTHead().insertRow()
  panel.columns.forEach(c=>header.append(node('th',c==='号码'?'号码 / 运动员':c)))
  const body=t.createTBody()
  for (const row of panel.rows){
    const ids=number(panel,row)
    if(query() && !ids.some(id=>id.includes(query())))continue
    const tr=body.insertRow()
    if (ids.includes(highlighted)||row.includes('已出发'))tr.className='now'
    row.forEach((value,i)=>{
      const cell=tr.insertCell()
      cell.dataset.label=panel.columns[i]
      if(panel.columns[i]==='号码' && (tracing || current()?.matches.some(p=>p.rows.some(r=>r[1]===value)))){
        const b=node('button',null,'bib')
        b.append(identity(value))
        b.setAttribute('aria-pressed',String(highlighted===value))
        b.onclick=()=>{highlighted=value;roundChoice=undefined;tab=3;$('query').value='';render();window.scrollTo(0,0)}
        cell.append(b)
      }else if(panel.columns[i].includes('号'))cell.append(identity(value))
      else if(['已晋级','晋级','已入围','已确认'].includes(value))cell.append(node('span',value,'tag'))
      else cell.textContent=value
    })
  }
  wrap.append(t)
  if(body.rows.length)section.append(wrap)
  else section.append(node('p',query()?'没有匹配的选手':'暂无确认记录','sub'))
  return section
}
function openTab(index){
  roundChoice=heatChoice=undefined
  tab=index
  highlighted=undefined
  $('query').value=''
  render()
  window.scrollTo(0,0)
}
tabs.forEach((label,i)=>{
  const button=node('button')
  button.innerHTML='<svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round"><path d="'+icons[i]+'"/></svg>'
  button.append(label)
  button.onclick=()=>openTab(i)
  document.querySelector('nav').append(button)
})
function bracket(f,page){
  const mixed=f.name.includes('混合团体')
  const teams=f.results.find(p=>p.title.startsWith('预赛 ·'))
  if(mixed && teams){
    const final=f.results.find(p=>p.title.startsWith('决赛 ·'))
    const draw=node('section',null,'relay')
    draw.append(node('h2','混合团体 · 晋级路线'))
    const stage=(title,rows)=>{
      const head=node('div',null,'relayHead')
      for(const text of [title,'男 / 女号码','总用时','状态'])head.append(node('span',text))
      draw.append(head)
      for(const [rank,pair,,,time,status] of rows){
        if(query()&&!pair.split(' / ').some(b=>b.includes(query())))continue
        const row=node('div',null,'relayRow')
        row.append(node('b',rank),identity(pair),node('span',time),node('small',status))
        draw.append(row)
      }
    }
    stage('预赛',teams.rows)
    draw.append(node('div',final?'↓　'+final.rows.length+' 队入围决赛':'↓　按两人总用时取前 4 队，等待确认','relayPass'))
    if(final)stage('决赛',final.rows)
    page.append(draw)
    return
  }
  const panels=f.matches
  if(!panels.length){page.append(node('section','确认晋级名单后显示对阵图','empty'));return}
  const qualifiers=panels.filter(p=>p.title.startsWith('QHR'))
  const qhr=qualifiers.length>0
  const rounds=[]
  let size=Number(panels.find(p=>/^(32|16|8)进/.test(p.title))?.title.match(/^(32|16|8)进/)?.[1])||0
  if(qhr){
    const competing=new Set(qualifiers.flatMap(p=>p.rows.map(row=>row[1])))
    const direct=f.results.find(p=>p.title.startsWith('资格赛'))?.rows
      .filter(r=>r.at(-1)==='已晋级'&&!competing.has(r[1]))
      .map(r=>['—',r[1],'直通'])||[]
    size ||= direct.length+2*qualifiers.length
    rounds.push({title:'资格淘汰轮',cards:[{title:'资格赛直通',rows:direct},...qualifiers]})
  }
  for(let n=size;n>=8;n/=2){
    const cards=panels.filter(p=>p.title.startsWith(n+'进'))
    rounds.push({title:({32:'1/8 决赛',16:'1/4 决赛',8:'半决赛'})[n],cards:Array.from({length:n/4},(_,i)=>cards[i])})
  }
  const small=panels.find(p=>p.title.startsWith('小决赛'))
  const big=panels.find(p=>/^(最终决赛|大决赛)/.test(p.title))
  rounds.push({title:'决赛',cards:[big||(!size&&!qhr?panels[0]:null)]})
  const pending=panels.find(p=>!p.title.endsWith('已确认'))
  const last=rounds.length-1
  const live=pending===small||!pending?last:Math.max(0,rounds.findIndex(r=>r.cards.includes(pending)))
  const track=query()||highlighted
  const matches=b=>query()?b.includes(query()):b===highlighted
  const includes=p=>!!track&&p?.rows.some(row=>matches(row[1]))
  const focus=rounds.findIndex(r=>r.cards.some(includes))
  const chosen=roundChoice==='all'||rounds[roundChoice]?roundChoice:focus>=0?focus:live
  const full=chosen==='all'
  const modes=node('div',null,'raceModes')
  function toggle(text,on,action){
    const b=node('button',text)
    b.setAttribute('aria-label',text)
    b.setAttribute('aria-pressed',String(on))
    b.onclick=()=>{action();render()}
    modes.append(b)
  }
  toggle('跟随现场',heatChoice==null&&roundChoice==null&&!track,()=>{
    roundChoice=heatChoice=highlighted=undefined
    $('query').value=''
  })
  toggle('轮次对阵',!heatView,()=>{heatView=false;roundChoice=undefined})
  toggle('分组成绩',heatView,()=>{heatView=true;heatChoice=undefined})
  page.append(modes)
  const controls=node('div',null,'pkSteps')
  function step(title,index){
    const b=node('button',title)
    b.setAttribute('aria-label',title)
    b.setAttribute('aria-pressed',String(chosen===index))
    if(index===live&&pending)b.className='liveStep'
    b.onclick=()=>{roundChoice=index;render()}
    controls.append(b)
  }
  const heats=rounds.flatMap(({title,cards},r)=>{
    if(r!==last)return [{title,items:cards.filter(Boolean)}]
    return [...(small?[{title:'小决赛',items:[small]}]:[]),{title:small?'大决赛':'决赛',items:cards.filter(Boolean)}]
  })
  const currentHeat=heats.find(h=>h.items.includes(pending))||heats.at(-1)
  const showing=heats.some(h=>h.title===heatChoice)||heatChoice==='全部轮次'?heatChoice:currentHeat.title
  if(heatView){
    for(const h of [...heats,{title:'全部轮次'}]){
      const button=node('button',h.title)
      button.setAttribute('aria-label',h.title)
      button.setAttribute('aria-pressed',String(h.title===showing))
      if(h===currentHeat&&pending)button.className='liveStep'
      button.onclick=()=>{heatChoice=h.title;roundChoice=undefined;render()}
      controls.append(button)
    }
    page.append(controls)
    const selectedTab=controls.querySelector('[aria-pressed=true]')
    if(selectedTab)controls.scrollLeft=selectedTab.offsetLeft-controls.offsetLeft-controls.clientWidth/2+selectedTab.offsetWidth/2
  }else if(last){
    rounds.forEach((r,i)=>step(r.title,i))
    step('全图','all')
    page.append(controls)
  }
  const paths=new Map()
  const nameOf=(p,i,r)=>p&&p===small?'小决赛':p?.title==='资格赛直通'?'资格赛直通':
    p?.title.startsWith('QHR')?'QHR 第 '+i+' 组':r===last?(small?'大决赛':'决赛'):'第 '+(i+1)+' 组'
  function locate(p,i,r){
    if(!p)return
    for(const [place,bib,status] of p.rows){
      if(!track||!matches(bib))continue
      if(!paths.has(bib))paths.set(bib,[])
      const name=nameOf(p,i,r)
      paths.get(bib).push({r,text:(r===last||qhr&&r===0?name:rounds[r].title+' '+name)+(place!=='—'?' · 第'+place+'名':status==='直通'?'':' · '+status)})
    }
  }
  rounds.forEach(({cards},r)=>cards.forEach((p,i)=>locate(p,i,r)))
  locate(small,0,last)
  if(track){
    const trace=node('section',null,'pkTrace')
    if(!paths.size)trace.append(node('div','未找到该选手','sub'))
    for(const [bib,items] of paths){
      const row=node('div')
      row.append(node('strong',bib+' 号'))
      const follow=node('button',followed()===bib?'取消关注':'关注此号码')
      follow.onclick=()=>{
        try{
          if(followed()===bib)localStorage.removeItem(followKey())
          else localStorage.setItem(followKey(),bib)
          highlighted=bib;$('query').value='';render()
        }catch{follow.textContent='当前浏览器无法保存'}
      }
      row.append(follow)
      items.forEach(({r,text})=>{
        const b=node('button',text+' ›')
        b.onclick=()=>{highlighted=bib;$('query').value='';roundChoice=r;heatChoice=heats.find(h=>h.items.some(p=>p.rows.some(row=>row[1]===bib))&&h.items.some(p=>rounds[r].cards.includes(p)||r===last&&p===small))?.title;render()}
        row.append(b)
      })
      trace.append(row)
    }
    const clear=node('button','清除追踪')
    clear.onclick=()=>{highlighted=roundChoice=undefined;$('query').value='';render()}
    trace.append(clear)
    page.append(trace)
  }else{
    page.append(node('div',small?'半决赛前两名进大决赛，后两名进小决赛':qhr?'QHR 各组前两名按种子顺序回填':size?'每组前两名晋级 · 点选手追踪':'直接决赛 · 点选手追踪','pkHint'))
  }
  if(heatView){
    const starts=new Map(f.starts.map(p=>[p.title,p.rows]))
    const history=new Map()
    let count=0
    for(const h of heats){
      const items=!heatChoice&&!track&&h.items.includes(pending)?[pending,...h.items.filter(p=>p!==pending)]:h.items
      for(const p of items){
        const done=p.title.endsWith('已确认')
        const title=p.title.split(' · ')[0]
        const section=node('section',null,'raceHeat'+(p===pending?' upcoming':''))
        const header=node('h2',title)
        header.append(node('small',p.title.includes(' · ')?p.title.split(' · ').at(-1):'直通'))
        section.append(header)
        const columns=node('div',null,'raceLine raceHead')
        for(const c of ['名次','号码','运动员','各轮名次','状态'])columns.append(node('b',c))
        section.append(columns)
        for(const [rank,id,status] of p.rows){
          if(!history.has(id))history.set(id,[])
          const path=history.get(id)
          if(done&&rank!=='—')path.push(rank)
          const split=id.lastIndexOf(' ')
          const lane=starts.get(title)?.find(row=>row[1]===id)?.[0]
          const row=node('button',null,'raceLine')
          const label=status==='晋级'&&h.title==='半决赛'?'大决赛':
            done&&status==='已确认'&&h.title==='半决赛'&&small?'小决赛':
            done&&status==='已确认'&&title.includes('进')?'止步':
            done&&rank==='1'&&p===big?'冠军':status
          row.setAttribute('aria-pressed',String(!!track&&matches(id)))
          row.append(node('em',rank),node('b',id.slice(split+1),'lane lane'+(lane||0)),
            identity(id,false),node('span',path.join(' → ')||'—'),
            node('small',label,['冠军','晋级','直通','大决赛'].includes(label)?'qualified':''))
          row.onclick=()=>{highlighted=highlighted===id?undefined:id;$('query').value='';render()}
          section.append(row)
        }
        if((showing===h.title||showing==='全部轮次'||(track&&!heatChoice&&includes(p)))&&(!query()||includes(p))){
          page.append(section)
          count++
        }
      }
    }
    if(count)page.append(node('div','号码底色表示本组出发位 · 箭头表示各轮已确认名次','pkHint'))
    if(!count)page.append(node('section',query()?'本轮没有匹配选手':'等待上一轮确认晋级','empty'))
    return
  }
  function card(p,i,r){
    const final=r===last,consolation=!!p&&p===small
    const box=node('div',null,'pkCard'+(consolation?' consolation':final?' champion':''))
    const done=p?.title.endsWith('已确认')
    const direct=p?.title==='资格赛直通'
    const active=p&&p===pending
    if(active)box.classList.add('racing')
    const header=node('div',nameOf(p,i,r),'pkTitle')
    header.append(node('span',direct?p.rows.length+' 人':done?'已确认':p?.title.split(' · ').at(-1)||'待晋级'))
    box.append(header)
    if(!p){
      for(let k=0;k<2;k++)box.append(node('div',qhr&&r===1?(k?'按原种子回填':'等待 QHR 确认'):'上轮第 '+(2*i+k+1)+' 组前两名','pkWaiting'))
      return box
    }
    for(const [place,bib,status] of p.rows){
      const won=final&&!consolation&&done&&place==='1'
      const through=status==='晋级'||direct
      const isHit=!!track&&matches(bib)
      const b=node('button',null,'bib pkRunner'+(won?' gold':through?' through':''))
      b.setAttribute('aria-pressed',String(isHit))
      const label=won?'冠军':through?(direct?'直通':'晋级'):done&&status==='已确认'?(final?'第'+place+'名':small&&p.title.startsWith('8进')?'小决赛':'止步'):done?status:''
      b.setAttribute('aria-label',bib+' 号 '+(label||status))
      b.append(node('small',place),node('b',bib+' 号'),node('span',label))
      b.onclick=()=>{highlighted=highlighted===bib?undefined:bib;$('query').value='';render()}
      if(isHit)box.classList.add('tracked')
      box.append(b)
    }
    return box
  }
  if(!full){
    const cards=rounds[chosen].cards
    const pairs=[]
    for(let i=0;i<cards.length;i+=2){
      const group=node('div',null,'pkPair')
      const pair=cards.slice(i,i+2)
      pair.forEach((p,k)=>group.append(card(p,i+k,chosen)))
      if(chosen===last){
        if(small)group.append(card(small,0,last))
        else group.classList.add('single')
      }else{
        const target=rounds[chosen+1]
        const title=qhr&&chosen===0?target.title+' · 种子回填':chosen+1===last?(small?'大决赛':'决赛'):target.title+' 第 '+(i/2+1)+' 组'
        const next=node('button',null,'pkNext')
        const ids=pair.flatMap(p=>p?.rows.filter(x=>['晋级','直通'].includes(x[2])).map(x=>x[1]+' 号')||[])
        next.append(node('strong','↓  '+title+'  ›'),node('span',ids.length?ids.join(' · '):qhr&&chosen===0?'等待 QHR 确认':'等待两组晋级选手'))
        next.onclick=()=>{roundChoice=chosen+1;render()}
        group.append(next)
        if(chosen+1===last&&small){
          const lower=node('button',null,'pkNext lower')
          lower.append(node('strong','↓  小决赛  ›'),node('span',small.rows.map(x=>x[1]+' 号').join(' · ')))
          lower.onclick=next.onclick
          group.append(lower)
        }
      }
      pairs.push({group,priority:pair.some(includes)?2:pending&&pair.includes(pending)?1:0})
    }
    for(const item of pairs.sort((a,b)=>b.priority-a.priority))page.append(item.group)
    return
  }
  const viewport=node('div',null,'pkView'),tree=node('div',null,'pkGrid')
  rounds.forEach(({title,cards},r)=>{
    const col=node('div',null,'pkColumn')
    col.append(node('strong',title,'pkHeading'))
    cards.forEach((p,i)=>{
      const slot=node('div',null,'pkSlot')
      slot.append(card(p,i,r))
      if(r===last&&small)slot.append(card(small,0,r))
      col.append(slot)
    })
    tree.append(col)
  })
  viewport.append(tree)
  page.append(viewport)
}
function render(){
  const scroll=$('page').querySelector('.pkView')?.scrollLeft||0
  const f=current(), page=$('page')
  page.replaceChildren()
  document.querySelectorAll('nav button').forEach((b,i)=>{
    b.classList.toggle('on',i===tab)
    b.setAttribute('aria-current',i===tab?'page':'false')
  })
  $('query').hidden=!tab||!f
  $('stage').textContent=f?.stage||''
  if(f && (tab===3||tab===2)){
    const choices=board.flights.filter(item=>item.matches.length||item.name.includes('混合团体'))
    if(choices.length && (tab===2||choices.length>1||choices[0]!==f)){
      const links=node('div',null,'pkChoices')
      for(const item of choices){
        const b=node('button',item.matches.length?item.name+' · PK 对阵图':item.name)
        b.classList.toggle('chosen',item===f&&tab===3)
        b.onclick=()=>{pinned=true;selected=item.name;$('division').value=selected;openTab(3)}
        links.append(b)
      }
      page.append(links)
      const chosen=links.querySelector('.chosen')
      if(chosen)links.scrollLeft=chosen.offsetLeft-links.offsetLeft-(links.clientWidth-chosen.clientWidth)/2
    }
  }
  if(!f){
    page.append(node('section','等待计时台确认出发名单或团体分组','empty'))
    return
  }
  const favorite=followed()
  if(favorite&&!f.matches.some(p=>p.rows.some(r=>r[1]===favorite))&&f.matches.length){
    try{localStorage.removeItem(followKey())}catch{}
  }
  if(favorite&&f.matches.length&&followed()===favorite){
    const record=f.matches.filter(p=>p.rows.some(row=>row[1]===favorite)).at(-1)
    const info=node('button','★ '+favorite+' 号　'+(record?.title||'查看晋级路线')+' ›','favorite')
    info.onclick=()=>{tab=3;highlighted=favorite;roundChoice=undefined;$('query').value='';render()}
    page.append(info)
  }
  if(!tab){
    const summary=node('section')
    const head=node('h2',f.matches.length?'资格赛完成进度':f.name.includes('混合团体')?'分项完成进度':'出发完成进度')
    head.append(node('span',f.done+' / '+f.total))
    const bar=node('progress')
    bar.max=f.total||1;bar.value=f.done
    summary.append(head,bar)
    if(f.matches.length){
      const [match,next]=f.matches.filter(m=>!m.title.endsWith('已确认'))
      summary.append(node('div',match?'当前对阵　'+match.title:'全部对阵已确认','line now'))
      if(next)summary.append(node('div','下一组　'+next.title.split(' · ').slice(0,-1).join(' · ')+'　'+next.rows.map(x=>x[1]+'号').join(' '),'line'))
      const jump=node('button','查看 PK 对阵图 ›','more')
      jump.onclick=()=>openTab(3)
      summary.append(jump)
    }else if(f.starts[0]?.title.startsWith('资格赛')){
      const queue=f.starts.flatMap(s=>s.rows.filter(r=>['待出发','已出发','待判读'].includes(r[2])).map(r=>[s.title,r]))
      queue.slice(0,2).forEach(([title,r],i)=>{
        const line=node('div',null,'line'+(i?'':' now'))
        line.append(node('small',i?'下一位':'当前位'),identity(r[1]),node('small',title),node('strong',r[2]))
        summary.append(line)
      })
    }else summary.append(node('div',f.stage,'line now'))
    page.append(summary)
    if(f.matches.length){
      const h=f.matches.find(m=>!m.title.endsWith('已确认'))||f.matches.at(-1)
      page.append(table(h,true))
    }
    if(f.results.length) page.append(table({...f.results[0],rows:f.results[0].rows.slice(0,8)}))
    const more=node('button','查看完整成绩 ›','more')
    more.onclick=()=>openTab(2)
    page.append(more)
  }else if(tab===3){
    bracket(f,page)
    const view=page.querySelector('.pkView')
    if(view)view.scrollLeft=scroll
  }else{
    const panels=[null,f.starts,f.results][tab]
    if(!panels.length){
      page.append(node('section',f.name.includes('混合团体')?'团体计时赛请在成绩页查看入围及总排名':'确认晋级名单后显示对阵图','empty'))
      return
    }
    const grid=node('div')
    for (const panel of panels) grid.append(table(panel))
    page.append(grid)
  }
}
$('division').onchange=()=>{
  roundChoice=heatChoice=undefined;pinned=true;selected=$('division').value;highlighted=undefined
  $('query').value='';render()
}
$('query').oninput=()=>{roundChoice=heatChoice=highlighted=undefined;render()}
// A closed standalone heat has a different stage from a completed draw.
function finished(data){
  return !!data?.flights.length && data.flights.every(f=>
    !f.active && (f.stage==='比赛结束' || (f.stage==='已结束' && f.total>0 && f.done===f.total)))
}
function showFinal(){
  $('state').textContent='比赛结束'
  $('state').className='finished'
  $('notice').textContent=''
  $('stamp').textContent='最终成绩'
}
function update(data){
  if(!board && finished(data))tab=2
  board=data
  $('title').textContent=board.name
  $('sport').textContent=board.sport+(remote?' · 在线观赛':' · 本机观赛')
  const available=board.flights
  if(!current())pinned=false
  const previous=selected
  if(!pinned)selected=(available.find(f=>f.active)||current()||available[0])?.name
  if(selected!==previous){roundChoice=heatChoice=highlighted=undefined;$('query').value=''}
  const select=$('division')
  if(JSON.stringify([...select.options].map(o=>o.value))!==JSON.stringify(available.map(f=>f.name)))
    select.replaceChildren(...available.map(f=>new Option(f.name,f.name)))
  select.value=selected||''
  select.hidden=!available.length
  render()
}
let timer,request
async function sync(){
  clearTimeout(timer)
  if(busy||document.hidden)return
  busy=true
  let delay=1500
  const controller=request=new AbortController()
  const limit=setTimeout(()=>controller.abort(),remote&&etag?21000:4500)
  try{
    const response=await fetch(remote?'snapshot':'snapshot?local=1',{cache:'no-store',signal:controller.signal,headers:{...(etag?{'If-None-Match':etag}:{}),...(remote?{'X-Live-Wait':'1'}:{})}})
    if(response.status!==304){
      if(!response.ok)throw Error()
      update(await response.json())
      etag=response.headers.get('ETag')
    }
    if(remote && etag && response.headers.get('X-Live-Wait')==='1')delay=0
    if(finished(board))return showFinal()
    if(response.headers.get('X-Timing-Stale')==='1')throw Error()
    $('notice').textContent=''
    $('state').textContent=remote?'已同步':'本机已同步'
    $('state').className=''
    $('stamp').textContent='核对 '+new Date().toLocaleTimeString('zh-CN',{hour12:false})
  }catch{
    if(document.hidden)return
    delay=1500
    if(finished(board))return showFinal()
    $('state').textContent='更新中断'
    $('state').className='offline'
    $('notice').textContent=board?'正在重连，以下为上次同步的成绩':'暂时无法读取计时台，正在自动重试'
  }finally{
    clearTimeout(limit)
    busy=false
    request=undefined
    if(!document.hidden)timer=setTimeout(sync,delay)
  }
}
document.addEventListener('visibilitychange',()=>{
  if(document.hidden){clearTimeout(timer);request?.abort()}
  else sync()
})
sync()
