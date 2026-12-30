import {chromium} from '../../web/phone/node_modules/playwright/index.mjs'
import {resolve,join} from 'node:path'
import {tmpdir} from 'node:os'
import assert from 'node:assert/strict'

const browser=await chromium.launch({channel:process.env.BROWSER_CHANNEL||'chrome'})
const page=await browser.newPage({viewport:{width:375,height:812}})
const errors=[]
page.on('pageerror',e=>errors.push(e.message))
let snapshot
await page.route('http://localhost/**',route=>{
 const file=new URL(route.request().url()).pathname.slice(1)
 if(file==='snapshot')return route.fulfill({json:snapshot})
 return route.fulfill({path:resolve('web/live',file||'board.html')})
})
function fixture(size,small=true){
 const matches=[]
 let ids=Array.from({length:size},(_,i)=>String(i+1))
 const add=(title,bibs,start=1)=>matches.push({title:title+' · 已确认',columns:['名次','号码','状态'],rows:bibs.map((id,i)=>[String(i+start),id,i<2&&title.includes('进')?'晋级':'已确认'])})
 while(ids.length>4){
   const winners=[],losers=[]
   for(let i=0;i<ids.length;i+=4){
     add(ids.length+'进'+ids.length/2+' 第'+(i/4+1)+'组',ids.slice(i,i+4))
     winners.push(...ids.slice(i,i+2))
     losers.push(...ids.slice(i+2,i+4))
   }
   if(ids.length===8&&small)add('小决赛',losers,5)
   ids=winners
 }
 add(small?'大决赛':'最终决赛',ids)
 return {sport:'单板障碍追逐',name:'雪道杯 · 模拟赛',flights:[{name:'甲组男子',done:size,total:size,stage:'比赛结束',active:false,matches,results:[],starts:[]}]}
}
const click=text=>page.getByRole('button',{name:text,exact:true}).click({timeout:2500})
try{
 for(const [n,main,groups] of [[5,4,1],[9,8,1],[11,8,2],[23,16,4]]){
  snapshot=fixture(main,false)
  const f=snapshot.flights[0],direct=main-2*groups
  f.results=[{title:'资格赛 · 晋级已确认',columns:['排名','号码','状态'],rows:Array.from({length:n},(_,i)=>[String(i+1),String(i+1),'已晋级'])}]
  f.matches=Array.from({length:groups},(_,i)=>({
    title:'QHR 资格淘汰轮 第'+(i+1)+'组 · 待出发',columns:['名次','号码','状态'],
    rows:[direct+i+1,main-i,main+i+1,main+2*groups-i].filter(x=>x<=n).map(x=>['—',String(x),'待出发'])
  }))
  await page.goto('http://localhost/')
  await click('对阵图')
  await click('轮次对阵')
  await click('全图')
  assert.equal(await page.locator('.pkColumn').count(),Math.log2(main))
  const first=page.locator('.pkColumn').first()
  assert.equal(await first.locator('.pkRunner').count(),n)
  assert.equal(await first.locator('.pkCard').first().locator('.pkRunner').count(),direct)
  console.log('PASS QHR',n,'direct',direct,'groups',groups)
 }
 for(const size of [8,16,32]){
  snapshot=fixture(size,size!==8)
  await page.goto('http://localhost/')
  assert.equal(await page.locator('.brand svg path').count(),2)
  assert.equal(await page.locator('.brand svg path').last().getAttribute('fill'),'#FFCF45')
  await click('对阵图')
  await click('轮次对阵')
  await page.locator('.champion').waitFor({timeout:3500})
  assert.equal(await page.locator('.consolation').count(),size===8?0:1)
  if(size!==8)assert.deepEqual(await page.locator('.consolation .pkRunner span').allTextContents(),['第5名','第6名','第7名','第8名'])
  await click('半决赛')
  assert.equal(await page.locator('.pkPair .pkCard').count(),2)
  if(size===16)await page.screenshot({path:join(tmpdir(),'ot-semis.png')})
  await page.locator('.pkNext').first().click()
  await page.locator('.gold').click()
  await click('关注此号码')
  await page.reload()
  await page.locator('.favorite').click({timeout:3500})
  assert.equal(await page.locator('.pkTrace div button').count(),Math.log2(size))
  await click('取消关注')
  await click('轮次对阵')
  await click('全图')
  assert.equal(await page.locator('.pkColumn').count(),Math.log2(size)-1)
  for(const width of [320,375,430,844]){
    await page.setViewportSize({width,height:812})
    assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth))
  }
  await page.setViewportSize({width:375,height:812})
  await click('决赛')
  await click('清除追踪')
  if(size===16)await page.screenshot({path:join(tmpdir(),'ot-finals.png')})
  console.log('PASS',size,'bracket, tracking, follow, round navigation, viewport')
 }
 snapshot=fixture(16)
 const f=snapshot.flights[0]
 for(const m of f.matches){
   m.rows.forEach(r=>r[1]='测试选手 '+r[1])
   f.starts.push({title:m.title.split(' · ')[0],rows:m.rows.map(([rank,id],i)=>[String(i+1),id])})
 }
 await page.goto('http://localhost/')
 await click('对阵图')
 await page.locator('.raceHeat').waitFor({timeout:3000})
 assert.equal(await page.locator('.raceLine .person').first().innerText(),'测试选手')
 assert.equal(await page.locator('.raceLine > span:not(.identity)').first().innerText(),'1 → 1 → 1')
 await page.screenshot({path:join(tmpdir(),'ot-heats.png')})
 await click('小决赛')
 assert.equal(await page.locator('.raceLine em').first().innerText(),'5')
 await click('全部轮次')
 assert.equal(await page.locator('.raceHeat').count(),8)
 await page.setViewportSize({width:320,height:812})
 assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth))
 await click('跟随现场')
 await click('轮次对阵')
 await click('全图')
 assert.equal(await page.locator('.pkColumn').count(),3)
 console.log('PASS FIS heat view, names, ranks, small final, all rounds, bracket')
 assert.deepEqual(errors,[])
}finally{await browser.close()}