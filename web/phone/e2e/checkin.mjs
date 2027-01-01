import {chromium} from 'playwright'
import {createServer} from 'node:http'
import {mkdtempSync,readFileSync,existsSync,writeFileSync} from 'node:fs'
import {join} from 'node:path'
import {tmpdir} from 'node:os'
import {fileURLToPath} from 'node:url'
import {randomBytes,createHash} from 'node:crypto'
import assert from 'node:assert/strict'
import {handler} from '../../../deploy/live/server.mjs'
const live=process.env.CHECKIN_QA_FILE?JSON.parse(readFileSync(process.env.CHECKIN_QA_FILE,'utf8').replace(/^\uFEFF/,'')):null
const dir=mkdtempSync(join(tmpdir(),'obstacle-checkin-'))
const key=randomBytes(32).toString('hex')
const server=createServer(handler(dir,createHash('sha256').update(key).digest('hex'),fileURLToPath(new URL('../../live/',import.meta.url))))
await new Promise(r=>server.listen(0,'127.0.0.1',r))
const url=live?.url||'http://127.0.0.1:'+server.address().port+'/checkin/'+randomBytes(16).toString('hex')+'/'
if(live)assert.match(url,/^https:\/\/live\.snowbaby-sports\.online:8443\/checkin\/[0-9a-f]{32}\/$/)
const admin='Bearer '+key
const request=(op,authorization=admin,method='GET',body,extra)=>fetch(url+op,{method,headers:{Authorization:authorization,...extra},body})
const rows=['020','002','001','003'].map((bib,i)=>({id:randomBytes(16).toString('hex'),bib,name:i<2?'测试同名':'测试员'+i,team:'测试队',group:'甲组',sex:i<3?'男':'女',division:i<3?'甲组男子':'甲组女子'}))
const payload=JSON.stringify({title:'检录联调 · 虚构赛事',rows})
let browser
try{
 if(!live){
  assert.equal((await request('open','invalid','POST',payload)).status,401)
  assert.equal((await request('open',admin,'POST',JSON.stringify({title:'x',rows:[rows[0],rows[0]]}))).status,400)
 }
 const board=live||await (await request('open',admin,'POST',payload)).json()
 const link=url+'#'+board.access
 const staff='Staff '+board.access+'.'+board.pin
 assert.equal((await request('status','')).status,401)
 assert.equal((await request('status','Staff '+board.access+'.9999999')).status,401)
 const roster=await (await request('status',staff)).json()
 assert.equal(roster.pin,undefined);assert.equal(roster.access,undefined)
 assert.deepEqual(roster.rows.map(x=>x.bib),['020','002','001','003'])
 const first='photo/'+roster.rows[0].id
 assert.equal((await request(first,staff,'POST','invalid',{'Content-Type':'image/jpeg','If-Match':'0'})).status,415)
 browser=await chromium.launch({headless:true,...(!process.env.CI&&existsSync('C:/Program Files/Google/Chrome/Application/chrome.exe')?{channel:'chrome'}:{})})
 const errors=[]
 async function phone(){
   const page=await browser.newPage({viewport:{width:375,height:812},isMobile:true,hasTouch:true,userAgent:'Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148 MicroMessenger/8.0'})
   page.setDefaultTimeout(12000)
   page.on('pageerror',e=>errors.push(e.message))
   await page.goto(link)
   await page.fill('#pin',board.pin);await page.click('#enter');await page.waitForSelector('#desk')
   assert.equal(await page.locator('#bib').textContent(),'020')
   assert.equal(await page.locator('#camera').getAttribute('capture'),'environment')
   assert(await page.evaluate(()=>document.body.scrollWidth<=innerWidth))
   return page
 }
 const a=await phone(), b=await phone()
 const waitBib=(p,bib)=>p.waitForFunction(v=>document.getElementById('bib').textContent===v,bib)
 const photo=async(p,color)=>{
   const b64=await p.evaluate(c=>{const e=document.createElement('canvas');e.width=240;e.height=320;const ctx=e.getContext('2d');ctx.fillStyle=c;ctx.fillRect(0,0,240,320);ctx.fillStyle='#fff';ctx.font='bold 32px sans-serif';ctx.fillText('TEST',60,150);return e.toDataURL('image/jpeg').split(',')[1]},color)
   await p.setInputFiles('#camera',{name:'fixture.jpg',mimeType:'image/jpeg',buffer:Buffer.from(b64,'base64')})
   await p.waitForSelector('#upload')
 }
 await photo(a,'#164999');await photo(b,'#008868')
 await a.context().setOffline(true);await a.click('#upload');await a.waitForSelector('#notice:not(:empty)')
 assert.equal(await a.locator('#bib').textContent(),'020');await a.context().setOffline(false)
 await a.click('#upload');await waitBib(a,'002')
 await b.click('#upload');await b.waitForSelector('#notice:not(:empty)')
 assert.match(await b.locator('#notice').textContent(),/变更/);await b.click('#cancel')
 assert.equal((await request(first,'')).status,401)
 const before=await (await request(first,staff)).arrayBuffer()
 await a.click('#previous');await a.waitForSelector('#picture')
 await photo(a,'#bb3300');await a.click('#upload');await waitBib(a,'002')
 assert.notDeepEqual(Buffer.from(await (await request(first,staff)).arrayBuffer()),Buffer.from(before))
 await a.reload();await waitBib(a,'002')
 await a.click('#next');await waitBib(a,'001');await a.click('#absent');await waitBib(a,'002')
 await photo(a,'#004488');await a.click('#upload');await a.waitForSelector('#status[data-state=done]')
 await a.selectOption('#division','甲组女子');await waitBib(a,'003')
 await photo(a,'#078888');await a.click('#upload');await a.waitForSelector('#status[data-state=done]')
 if(process.env.CHECKIN_SCREEN)await a.screenshot({path:process.env.CHECKIN_SCREEN,fullPage:true})
 const pending=a.waitForEvent('download');await a.click('#export');const file=await pending
 await file.saveAs(join(dir,'photos.zip'))
 const status=await (await request('status',staff)).json()
 assert.deepEqual(status.rows.map(x=>x.status),['done','done','absent','done'])
 assert.deepEqual(errors,[])
 if(!live){
  const reopen=await (await request('open',admin,'POST',payload)).json()
  assert.equal(reopen.rows[0].status,'done')
  assert.equal((await request('clear',admin,'DELETE')).status,409)
  assert.equal((await request('close',admin,'POST')).status,200)
  assert.equal((await request(first,staff)).status,410)
  assert.equal((await request('export',admin)).status,200)
  const fresh=await (await request('open',admin,'POST',payload)).json()
  assert.notEqual(fresh.access,board.access)
  assert.equal((await request('status',staff)).status,401)
  await request('close',admin,'POST')
  assert.equal((await request('clear',admin,'DELETE')).status,204)
  assert.equal((await request('status',staff)).status,404)
 }
 console.log('PASS checkin',live?'public':'loopback',join(dir,'photos.zip'))
}finally{await browser?.close();server.closeAllConnections();server.close()}
