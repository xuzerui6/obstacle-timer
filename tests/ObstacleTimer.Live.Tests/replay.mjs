import {handler} from '../../deploy/live/server.mjs'
import {createServer} from 'node:http'
import {randomBytes,createHash} from 'node:crypto'
import {readFileSync,mkdtempSync,utimesSync} from 'node:fs'
import {join} from 'node:path'
import {tmpdir} from 'node:os'
import assert from 'node:assert/strict'
import {chromium} from '../../web/phone/node_modules/playwright/index.mjs'

const root=process.argv[2]
const key=randomBytes(32).toString('hex')
const storage=mkdtempSync(join(tmpdir(),'ot-public-'))
const restart=()=>handler(storage,createHash('sha256').update(key).digest('hex'),'web/live')
let receive=restart()
let disconnected=false
const server=createServer((req,res)=>disconnected?res.writeHead(503).end():receive(req,res))
const browser=await chromium.launch({channel:'chrome'})
try{
 await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve))
 for(const sport of ['SBX','SX']){
  const dir=readFileSync(join(root,sport+'.txt'),'utf8').trim()
  const url='http://127.0.0.1:'+server.address().port+'/e/'+randomBytes(16).toString('hex')+'/'
  const page=await browser.newPage({viewport:{width:375,height:812}})
  const errors=[]
  page.on('pageerror',e=>errors.push(e.message))
  async function push(name){
   const body=readFileSync(join(dir,name+'.json'),'utf8')
   assert.doesNotMatch(body,/PRIVATE|deviceId|timing.sqlite|phoneId/)
   const response=await fetch(url+'snapshot',{method:'POST',headers:{authorization:'Bearer '+key,'content-type':'application/json'},body})
   assert.equal(response.status,204)
   assert.deepEqual(await (await fetch(url+'snapshot')).json(),JSON.parse(body))
   return JSON.parse(body).flights
  }
  const draw=await push('draw')
  await page.goto(url)
  const tab=i=>page.locator('nav button').nth(i).click()
  const select=name=>page.locator('#division').selectOption(name)
  const wait=text=>page.locator('#page').getByText(text,{exact:false}).first().waitFor({timeout:6500})
  await select(draw[0].name)
  await tab(1)
  await wait(sport==='SBX'?'第 2 轮':'第 1 轮')
  await tab(2)
  await push('qualifications')
  await page.locator('#stage').getByText('等待确认晋级').waitFor({timeout:6500})
  await tab(3)
  const pk=await push('pk')
  const active=pk.find(f=>f.active)
  assert.ok(active)
  await page.locator('#division').selectOption(active.name)
  await wait('已确认')
  await page.locator('.bib').first().click()
  assert.ok(await page.locator('.bib[aria-pressed=true]').count()>0)
  await page.screenshot({path:join(root,sport+'-pk.png')})
  disconnected=true
  await page.locator('#state').getByText('更新中断').waitFor({timeout:7000})
  assert.ok(await page.locator('.bib').count()>0)
  disconnected=false
  if(sport==='SBX'){
   await push('men')
   await select('丙组 · 混合团体')
   await tab(2)
   await wait('30.129000')
   await push('pre')
   await wait('61.368000')
  }
  const final=await push('final')
  await tab(2)
  await wait(sport==='SBX'?'团体总排名':'最终排名')
  if(sport==='SBX')await page.screenshot({path:join(root,'teams.png')})
  for(const f of final){
   await select(f.name)
   assert.equal(await page.locator('#stage').innerText(),'比赛结束')
   assert.equal(await page.locator('#page section').first().locator('tbody tr').count(),f.results[0].rows.length)
   assert.ok(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth))
  }
  const state=text=>page.locator('#state').getByText(text,{exact:true}).waitFor({timeout:6500})
  await state('比赛结束')
  disconnected=true
  await page.waitForResponse(r=>r.url()===url+'snapshot'&&r.status()===503)
  disconnected=false
  await page.waitForResponse(r=>r.url()===url+'snapshot'&&r.status()===304)
  assert.equal(await page.locator('#state').innerText(),'比赛结束')
  assert.equal(await page.locator('#notice').innerText(),'')
  // A saved snapshot remains available after the publisher stops and the server restarts.
  const id=new URL(url).pathname.split('/')[2]
  utimesSync(join(storage,id+'.json'),0,0)
  receive=restart()
  assert.equal((await fetch(url+'snapshot')).headers.get('x-timing-stale'),'1')
  await page.reload()
  await state('比赛结束')
  await wait('最终排名')
  await push('draw')
  await state('本机已同步')
  await push('final')
  await state('比赛结束')
  assert.deepEqual(errors,[])
  console.log('PASS',sport,final.length,'divisions, mobile view, reconnect, results')
  await page.close()
 }
}finally{await browser.close();server.close()}