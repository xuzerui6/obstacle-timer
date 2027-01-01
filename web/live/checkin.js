'use strict'
const $=id=>document.getElementById(id)
const storageKey='checkin:'+location.pathname
const access=location.hash.slice(1)
const labels={done:'已拍摄',pending:'待拍',absent:'缺席'}
let auth='', board, group=[], active, staged, imageURL, serial=0, busy=false
const note=message=>{$('notice').textContent=message}
function stash(name,value){
  try{if(value===undefined)return sessionStorage.getItem(storageKey+name)
    if(value)sessionStorage.setItem(storageKey+name,value)
    else sessionStorage.removeItem(storageKey+name)
  }catch{}
}
function preview(blob){
  if(imageURL)URL.revokeObjectURL(imageURL)
  imageURL=blob?URL.createObjectURL(blob):null
  if(imageURL)$('picture').src=imageURL
  else $('picture').removeAttribute('src')
  $('picture').hidden=!blob
  $('shoot').hidden=!!blob
}
function logout(){
  serial++;auth='';stash('auth','');staged=null;active=null;board=null;group=[]
  $('desk').hidden=true;$('login').hidden=false;$('pin').value='';preview()
  for(const id of ['title','name','team','bib','rows','division'])$(id).textContent=''
}
async function request(path,options={}){
  const ctl=new AbortController(),timer=setTimeout(()=>ctl.abort(),30000)
  try{
    const response=await fetch(path,{...options,signal:ctl.signal,cache:'no-store',headers:{Authorization:auth,...options.headers}})
    if(!response.ok){
      if(([401,404,410].includes(response.status)&&path==='status')||response.status===410)logout()
      throw Error(({401:'请核对二维码和检录口令',404:'记录不存在，请刷新名单',409:'记录已变更，请取消后刷新核对',410:'检录已结束',413:'照片过大，请重拍',415:'请使用有效照片',429:'请稍后再试'})[response.status]||'请求失败，请重试')
    }
    return path.startsWith('photo/')&&!options.method?await response.blob():await response.json()
  }finally{clearTimeout(timer)}
}
function lock(){
  for(const el of document.querySelectorAll('button,select,input'))el.disabled=busy
  if(!board)return
  for(const id of ['previous','next','absent','division','refresh','search'])$(id).disabled=busy||!!staged
  $('previous').disabled||=active===group[0]
  $('absent').disabled||=active.status==='done'
  $('export').disabled=busy||!board.rows.some(x=>x.status==='done')
}
async function run(work){
  if(busy)return
  busy=true;lock();note('')
  try{await work()}catch(e){note(e.name==='AbortError'||e instanceof TypeError?'网络异常，请重试':e.message)}
  finally{busy=false;lock()}
}
function roster(){
  const q=$('search').value.trim().toLowerCase()
  $('rows').replaceChildren()
  for(const x of group){
    if(![x.name,x.bib].some(v=>v.toLowerCase().includes(q)))continue
    const b=document.createElement('button'),status=document.createElement('span')
    b.textContent=x.order+'   ·   '+x.bib+'   '+x.name
    status.textContent=labels[x.status];b.append(status)
    b.disabled=busy||!!staged
    b.onclick=()=>{if(!busy&&!staged){note('');$('list').open=false;show(x);scrollTo(0,0)}}
    $('rows').append(b)
  }
}
function actions(){
  $('retake').hidden=!staged&&active.status!=='done'
  $('upload').hidden=$('cancel').hidden=!staged
  $('choose').hidden=!!staged
  $('next').textContent=active.status==='pending'?'跳过':'下一位'
  $('absent').textContent=active.status==='absent'?'撤销缺席':'缺席'
  lock()
}
function show(x){
  const turn=++serial
  active=x;staged=null;preview()
  stash('current',x.id)
  $('order').textContent='出发顺序  '+x.order+' / '+group.length
  $('status').textContent=labels[x.status];$('status').dataset.state=x.status
  $('bib').textContent=x.bib;$('name').textContent=x.name;$('team').textContent=x.team
  actions()
  if(x.status==='done')request('photo/'+x.id).then(b=>{if(turn===serial)preview(b)}).catch(e=>{if(turn===serial)note(e.message)})
}
function render(data,division,selected,after){
  board=data
  $('title').textContent=data.title||'赛前检录'
  $('login').hidden=true;$('desk').hidden=false
  const divisions=[...new Set(data.rows.map(x=>x.division))]
  $('division').replaceChildren(...divisions.map(x=>new Option(x,x)))
  $('division').value=divisions.includes(division)?division:divisions[0]
  group=data.rows.filter(x=>x.division===$('division').value)
  const done=group.filter(x=>x.status==='done').length,absent=group.filter(x=>x.status==='absent').length
  $('total').textContent='已拍 '+done+' / '+group.length
  $('progress').max=group.length;$('progress').value=done+absent
  $('summary').textContent='检录名单　待拍 '+(group.length-done-absent)+' · 缺席 '+absent
  const index=group.findIndex(x=>x.id===selected)
  const pending=x=>x.status==='pending'
  const next=after?group.slice(index+1).find(pending):group[index]
  show(next||group.find(pending)||group[index]||group[0])
  if(!group.some(pending))note('本组检录完成 · 已拍 '+done+' 人，缺席 '+absent+' 人')
  $('search').value='';roster()
}
async function enter(){
  const data=await request('status')
  stash('auth',auth)
  const saved=data.rows.find(x=>x.id===stash('current'))
  render(data,saved?.division,saved?.id)
}
$('enter').onclick=()=>run(async()=>{
  if(!/^[a-f0-9]{32}$/.test(access))throw Error('请重新扫描检录二维码')
  if(!/^\d{6}$/.test($('pin').value))throw Error('请输入 6 位检录口令')
  auth='Staff '+access+'.'+$('pin').value
  await enter()
})
$('pin').onkeydown=e=>{if(e.key==='Enter')$('enter').click()}
$('logout').onclick=()=>{logout();note('')}
$('refresh').onclick=()=>run(async()=>render(await request('status'),active.division,active.id))
$('division').onchange=()=>render(board,$('division').value)
$('search').oninput=roster
$('previous').onclick=()=>{note('');show(group[group.indexOf(active)-1])}
$('next').onclick=()=>{note('');show(group[(group.indexOf(active)+1)%group.length])}
$('shoot').onclick=$('retake').onclick=()=>$('camera').click()
$('choose').onclick=()=>$('album').click()
$('cancel').onclick=()=>{note('');show(active)}
async function resize(file){
  const src=URL.createObjectURL(file),img=new Image()
  try{
    await new Promise((ok,fail)=>{img.onload=ok;img.onerror=()=>fail(Error('无法读取照片，请重拍'));img.src=src})
    const canvas=document.createElement('canvas')
    for(const size of [1440,1080,800]){
      const scale=Math.min(1,size/Math.max(img.naturalWidth,img.naturalHeight))
      canvas.width=Math.max(1,Math.round(img.naturalWidth*scale));canvas.height=Math.max(1,Math.round(img.naturalHeight*scale))
      const ctx=canvas.getContext('2d');ctx.fillStyle='white';ctx.fillRect(0,0,canvas.width,canvas.height)
      ctx.drawImage(img,0,0,canvas.width,canvas.height)
      const result=await new Promise(resolve=>canvas.toBlob(resolve,'image/jpeg',.87))
      if(result&&result.size<=1048576)return result
    }
    throw Error('照片处理失败，请重拍')
  }finally{URL.revokeObjectURL(src)}
}
for(const input of [$('camera'),$('album')])input.onchange=()=>{
  const file=input.files[0];input.value=''
  if(file)run(async()=>{serial++;staged=await resize(file);preview(staged);actions()})
}
async function save(op){
  const x=active
  const data=await request(op+'/'+x.id,{method:'POST',body:op==='photo'?staged:null,headers:{'If-Match':x.rev}})
  render(data,x.division,x.id,op!=='reset')
  scrollTo(0,0)
}
$('upload').onclick=()=>run(()=>save('photo'))
$('absent').onclick=()=>run(()=>save(active.status==='absent'?'reset':'absent'))
$('export').onclick=()=>run(async()=>{
  const {token}=await request('ticket',{method:'POST'})
  note('如微信未开始下载，请在电脑设备管理中导出。')
  location.assign('download/'+token)
})
auth=stash('auth')||''
if(auth&&auth.startsWith('Staff '+access+'.'))run(enter)


// Keep other stations in sync without changing the subject of a pending shot.
setInterval(async()=>{
  if(!board||busy||staged||document.hidden)return
  const before=board,turn=serial
  try{
    const data=await request('status')
    if(before!==board||busy||staged||turn!==serial)return
    if(JSON.stringify(data.rows)!==JSON.stringify(board.rows))render(data,active.division,active.id)
  }catch(e){if(!board)note(e.message)}
},12000)
