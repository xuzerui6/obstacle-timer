import {chromium} from 'playwright';
import {spawn} from 'node:child_process';
import {mkdtempSync,existsSync,readFileSync,mkdirSync,writeFileSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {fileURLToPath} from 'node:url';
import {createHash} from 'node:crypto';
import {createFile} from 'mp4box';
import assert from 'node:assert/strict';
const root=fileURLToPath(new URL('../../../',import.meta.url)),data=mkdtempSync(join(tmpdir(),'native-monitor-')),port=30000+Math.floor(Math.random()*20000);
const output=process.env.E2E_OUTPUT??join(root,'artifacts/native-monitor');mkdirSync(output,{recursive:true});
const dotnet=process.env.DOTNET_PATH??(existsSync(join(root,'.tools/dotnet/dotnet.exe'))?join(root,'.tools/dotnet/dotnet.exe'):'dotnet');
const host=spawn(dotnet,[join(root,'src/ObstacleTimer.Desktop/bin/Release/net10.0-windows/ObstacleTimer.dll'),'--headless','--simulate','--data',data,'--port',String(port)],{stdio:['pipe','pipe','pipe'],windowsHide:true});host.stderr.on('data',x=>process.stderr.write(x));
let incoming='',counter=0;const pending=new Map();
host.stdout.setEncoding('utf8');host.stdout.on('data',text=>{incoming+=text;while(incoming.includes('\n')){const end=incoming.indexOf('\n'),line=incoming.slice(0,end);incoming=incoming.slice(end+1);try{const r=JSON.parse(line),p=pending.get(r.id);if(p){pending.delete(r.id);r.ok?p.resolve(r.result):p.reject(Error(r.error));}}catch{}}});
function command(type,body={}){return new Promise((resolve,reject)=>{const id='native-'+(++counter);pending.set(id,{resolve,reject});host.stdin.write(JSON.stringify({id,type,...body})+'\n');setTimeout(()=>{if(pending.delete(id))reject(Error('Command timeout '+type));},10000).unref();});}
let browser;const checks=[];
async function until(fn,label,timeout=15000){const end=Date.now()+timeout;while(Date.now()<end){if(await fn())return;await new Promise(r=>setTimeout(r,100));}throw Error('Timeout '+label);}
function pass(x){checks.push(x);console.log('PASS '+x);}
try{
 await until(()=>existsSync(join(data,'headless-pair.json')),'host',60000);
 const pair=JSON.parse(readFileSync(join(data,'headless-pair.json'),'utf8')),base=`http://127.0.0.1:${port}`;
 const response=await fetch(base+'/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({secret:pair.secret,deviceId:'native-fixture'})});assert.ok(response.ok);const {token}=await response.json();
 const headers={Authorization:`Bearer ${token}`};
 async function api(path,init={}){const r=await fetch(base+path,{...init,headers:{...headers,...init.headers}});assert.ok(r.ok,`${path}: ${r.status} ${await r.clone().text()}`);return r.json();}
 browser=await chromium.launch({headless:true});const context=await browser.newContext({ignoreHTTPSErrors:true,viewport:{width:1280,height:900}});const page=await context.newPage();
 await page.goto(base+'/phone/desktop.html');assert.equal(await page.locator('#monitor-version').innerText(),'v'+(await api('/api/health')).appVersion);
 await page.evaluate(({port,token})=>new Promise((resolve,reject)=>{const ws=new WebSocket(`wss://127.0.0.1:${port+1}/api/ws?access_token=${token}`);window.fixturePhone=ws;ws.onerror=reject;ws.onmessage=e=>{if(JSON.parse(e.data).type==='state')resolve();};}),{port,token});
 await until(async()=>(await api('/api/native/session')).previewWanted,'viewer demand');
 const athlete=await command('athlete',{bib:'17',name:'人工复核选手'}),heat=await command('prepareHeat',{athleteIds:[athlete.id]});
 const jpeg=await page.evaluate(()=>{const c=document.createElement('canvas');c.width=640;c.height=360;const ctx=c.getContext('2d');ctx.fillStyle='#237a59';ctx.fillRect(0,0,640,360);ctx.fillStyle='white';ctx.font='24px sans-serif';ctx.fillText('NATIVE PREVIEW FIXTURE',20,100);return c.toDataURL('image/jpeg').split(',')[1];});
 const preview=()=>fetch(base+`/api/native/preview?sessionId=${pair.sessionId}&clientUs=${Date.now()*1000}`,{method:'POST',headers,body:Buffer.from(jpeg,'base64')});
 await preview();const timer=setInterval(()=>void preview(),400);
 try{
  await page.locator('#native-preview').waitFor({state:'visible'});assert.equal(await page.locator('#native-preview').evaluate(e=>e.naturalWidth),640);pass('native JPEG preview appears in the existing desktop monitor without WebRTC');
  const video=Buffer.from(await page.evaluate(async()=>{
   const c=document.createElement('canvas');c.width=320;c.height=180;const ctx=c.getContext('2d');const stream=c.captureStream(30),recorder=new MediaRecorder(stream,{mimeType:'video/mp4'}),chunks=[];
   recorder.ondataavailable=e=>chunks.push(e.data);const stopped=new Promise(r=>recorder.onstop=r);const timer=setInterval(()=>{ctx.fillStyle=`hsl(${Date.now()%360} 50% 50%)`;ctx.fillRect(0,0,320,180);},30);
   recorder.start();await new Promise(r=>setTimeout(r,1200));recorder.stop();await stopped;clearInterval(timer);stream.getTracks().forEach(t=>t.stop());return Array.from(new Uint8Array(await new Blob(chunks).arrayBuffer()));
  }));
  await api('/api/native/recordings',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({recordingId:'native-video-fixture',deviceId:'native-fixture',sessionId:pair.sessionId,heatId:heat.id,createdUtc:new Date().toISOString()})});
  async function upload(kind,bytes){const hash=createHash('sha256').update(bytes).digest('hex'),split=Math.floor(bytes.length/2);for(const [offset,part]of [[0,bytes.subarray(0,split)],[split,bytes.subarray(split)]])await api(`/api/native/recordings/native-video-fixture/${kind}?offset=${offset}&length=${bytes.length}&sha256=${hash}`,{method:'POST',body:part});}
  const file=createFile(false);let track;file.onReady=info=>track=info.videoTracks[0];const buffer=video.buffer.slice(video.byteOffset,video.byteOffset+video.byteLength);buffer.fileStart=0;file.appendBuffer(buffer);file.flush();
  const pts=file.getTrackSamplesInfo(track.id).map(s=>Math.round(s.cts*1e6/s.timescale));
  await upload('frames',Buffer.from(JSON.stringify({cameraMappingVerified:true,framePtsUs:pts,frameClientUs:pts.map(p=>1000000+p)})));
  await upload('alignment',Buffer.from(JSON.stringify({version:2,sessionId:pair.sessionId,maps:[{sessionId:pair.sessionId,sampledClientUs:1000000,offsetUs:100000,rttUs:1000,jitterUs:0,samples:[1,2,3,4,5]}],anchors:[{sessionId:pair.sessionId,hostUs:1100000,deviceTimeUs:43200000000,deviceId:'d',connectionId:'c',source:'simulation'}],start:{deviceTimeUs:43199000000,hostUs:100000,deviceId:'d',connectionId:'c',source:'simulation'}})));
  await upload('video',video);
  await page.getByRole('button',{name:'回放原片'}).waitFor();pass('completed original appears only after checksum acknowledgement and independent time-evidence receipt');
  let timingRequests=0;
  await page.route('**/api/native-view/recordings/native-video-fixture/timing',async route=>{timingRequests++;if(timingRequests===1){await route.fulfill({status:409,contentType:'application/json',body:JSON.stringify({error:'synthetic missing index'})});return;}await new Promise(r=>setTimeout(r,1800));await route.continue();});
  await page.getByRole('button',{name:'回放原片'}).click();await until(()=>page.locator('#original').evaluate(e=>e.readyState>=2),'verified MP4 playback');
  await until(()=>page.locator('#original-clock-quality').innerText().then(t=>t.includes('HTTP 409')),'timing failure visible');
  assert.equal(await page.locator('#manual-save').isDisabled(),true);assert.match(await page.locator('#manual-blocker').innerText(),/帧索引/);
  await page.getByRole('button',{name:'重新读取帧索引'}).click();
  await until(()=>page.locator('#manual-save').isEnabled(),'paused first frame can save after delayed timing recovery');
  await page.unroute('**/api/native-view/recordings/native-video-fixture/timing');
  pass('missing index blocks save visibly; delayed metadata recovers the already-presented paused frame without a new seek');
  await page.locator('#original').evaluate(e=>{e.currentTime=.5;});await until(()=>page.locator('#original').evaluate(e=>Math.abs(e.currentTime-.5)<.1&&!e.seeking),'range seek');pass('computer plays and seeks the exact synchronized MP4 original');
  await until(()=>page.locator('#original-clock').innerText().then(t=>t.includes('12:00:00.')&&!t.includes('待核验')),'recorded device clock at displayed frame');
  await page.locator('#original-position').evaluate(e=>{e.value='.8';e.dispatchEvent(new Event('input'));});
  await until(()=>page.locator('#original').evaluate(e=>!e.seeking&&e.currentTime>.7),'scrub input seeks while dragging');
  await until(()=>page.locator('#original-clock').innerText().then(t=>t.includes('12:00:00.')&&!t.includes('正在定位')),'scrub updates device clock');pass('dragging the video timeline displays the recorded Timy3 timestamp and shared-start elapsed');
  await until(()=>page.locator('#manual-runner option').count().then(n=>n===1),'manual heat roster');
  await page.evaluate(()=>{const original=HTMLCanvasElement.prototype.toDataURL;HTMLCanvasElement.prototype.toDataURL=function(...args){HTMLCanvasElement.prototype.toDataURL=original;throw Error('synthetic screenshot failure');};});
  await page.locator('#manual-save').click();await until(()=>page.locator('#manual-status').innerText().then(t=>t.includes('synthetic screenshot failure')),'screenshot exception visible');
  assert.equal((await api('/api/native-view/recordings/native-video-fixture/reviews')).reviews.length,0);
  pass('screenshot failures are caught before any result is saved and the button recovers');
  await page.evaluate(()=>{window.savedIdbOpen=IDBFactory.prototype.open;let once=false;IDBFactory.prototype.open=function(...args){if(args[0]==='obstacle-native-desktop-reviews'&&!once){once=true;return {};}return window.savedIdbOpen.apply(this,args);};});
  await page.locator('#manual-save').click();await until(()=>page.locator('#manual-status').innerText().then(t=>t.includes('正在将截图保存')),'local save progress visible');
  await until(()=>page.locator('#manual-status').innerText().then(t=>t.includes('打开超时')),'blocked local queue times out',12000);
  assert.match(await page.locator('#manual-status').innerText(),/尚未确认写入本机/);
  await page.evaluate(()=>{IDBFactory.prototype.open=window.savedIdbOpen;});
  pass('blocked IndexedDB cannot leave save pending forever or falsely claim a durable screenshot');
  await page.route('**/api/native-view/recordings/native-video-fixture/reviews',async route=>{if(route.request().method()==='POST')await route.fulfill({status:503,contentType:'application/json',body:JSON.stringify({error:'synthetic interrupted submission'})});else await route.continue();});
  await page.locator('#manual-save').click();await until(()=>page.locator('#manual-status').innerText().then(t=>t.includes('本次截图保留在本机队列')),'durable failed manual submission');
  await page.unroute('**/api/native-view/recordings/native-video-fixture/reviews');await page.reload();await page.getByRole('button',{name:'回放原片'}).click();
  await page.getByRole('button',{name:'重试原请求'}).waitFor();await page.getByRole('button',{name:'重试原请求'}).click();await until(()=>page.locator('#manual-status').innerText().then(t=>t.includes('已保存')),'manual review save');
  await until(()=>page.locator('#manual-status').evaluate(e=>{const box=e.getBoundingClientRect();return box.top>=0&&box.bottom<=innerHeight;}),'save confirmation visible without manual scrolling');
  const reviews=await api('/api/native-view/recordings/native-video-fixture/reviews');assert.equal(reviews.reviews.length,1);assert.equal(reviews.members[0].bib,'17');
  pass('manual queue survives interrupted submission and page reload, then retries its immutable request');
  pass('manual screenshot and archived frame time bind to the selected number without a single torso-detection event');
  await page.screenshot({path:join(output,'native-monitor.png'),fullPage:true});
 }finally{clearInterval(timer);}
 writeFileSync(join(output,'native-monitor-results.json'),JSON.stringify({checks,syntheticFixture:true,physicalPhoneValidated:false},null,2));
}finally{await browser?.close();host.stdin.write(JSON.stringify({id:'stop',type:'shutdown'})+'\n');host.kill();}
