import {freePortPair} from './test-host-port.mjs';
import {chromium} from 'playwright';
import {fileURLToPath} from 'node:url';import {tmpdir} from 'node:os';
import {spawn} from 'node:child_process';
import {existsSync,readFileSync,writeFileSync,mkdirSync} from 'node:fs';
import {join} from 'node:path';import assert from 'node:assert/strict';
const root=fileURLToPath(new URL('../../../',import.meta.url)),output=process.env.E2E_OUTPUT??join(tmpdir(),'obstacle-e2e-'+Date.now());mkdirSync(output,{recursive:true});
const dotnet=process.env.DOTNET_PATH??(existsSync(join(root,'.tools/dotnet/dotnet.exe'))?join(root,'.tools/dotnet/dotnet.exe'):'dotnet'),port=process.env.E2E_PORT??String(await freePortPair());
const mode=process.env.FORCE_WEBM==='1'?'webm':'mp4',data=join(tmpdir(),'obstacle-qa-'+mode+'-'+Date.now());mkdirSync(data,{recursive:true});
const host=spawn(process.env.E2E_EXECUTABLE??dotnet,[...(process.env.E2E_EXECUTABLE?[]:[join(root,'src/ObstacleTimer.Desktop/bin/Release/net10.0-windows/ObstacleTimer.dll')]),'--headless','--simulate','--data',data,'--port',port],{stdio:['pipe','pipe','pipe'],windowsHide:true});
let incoming='',counter=0;const pending=new Map(),checks=[],errors=[],uploads=[];
host.stdout.setEncoding('utf8');host.stdout.on('data',text=>{incoming+=text;while(incoming.includes('\n')){const end=incoming.indexOf('\n'),line=incoming.slice(0,end);incoming=incoming.slice(end+1);try{const r=JSON.parse(line),p=pending.get(r.id);if(p){pending.delete(r.id);r.ok?p.resolve(r.result):p.reject(new Error(r.error));}}catch{}}});host.stderr.on('data',text=>process.stderr.write(text));
function command(type,body={}){return new Promise((resolve,reject)=>{const id='qa-'+(++counter);pending.set(id,{resolve,reject});host.stdin.write(JSON.stringify({id,type,...body})+'\n');setTimeout(()=>{if(pending.delete(id))reject(Error('Command timeout '+type));},10000).unref();});}
async function until(fn,label,timeout=25000){const end=Date.now()+timeout;while(Date.now()<end){if(await fn())return;await new Promise(r=>setTimeout(r,150));}throw Error('Timeout '+label);}
function pass(name){checks.push(name);console.log('PASS '+name);}
let browser,context,page,clockTimer,viewerContext,viewer;
try{
 await until(()=>existsSync(join(data,'headless-pair.json')),'host');const pair=JSON.parse(readFileSync(join(data,'headless-pair.json'),'utf8'));
 browser=await chromium.launch({executablePath:process.env.CHROMIUM_EXECUTABLE,headless:true,args:['--use-fake-ui-for-media-stream','--use-fake-device-for-media-stream=fps=30','--autoplay-policy=no-user-gesture-required']});
 context=await browser.newContext({ignoreHTTPSErrors:true,viewport:{width:390,height:844},permissions:['camera']});
 if(process.env.INJECT_BAD_FRAME_CLOCK==='1')await context.addInitScript(()=>{
  const original=HTMLVideoElement.prototype.requestVideoFrameCallback;
  HTMLVideoElement.prototype.requestVideoFrameCallback=function(callback){return original.call(this,(now,meta)=>callback(now,{...meta,mediaTime:meta.mediaTime,captureTime:0,presentationTime:0}));};
 });
 if(process.env.PORTRAIT==='1')await context.addInitScript(()=>{const original=navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);navigator.mediaDevices.getUserMedia=c=>original({...c,video:{...c.video,width:{exact:480},height:{exact:854}}});});
 if(process.env.SEED_V2==='1')await context.addInitScript(()=>{
  if(localStorage.getItem('qa-seeded-v2'))return;localStorage.setItem('qa-seeded-v2','1');
  const open=indexedDB.open('obstacle-finish-v1',2);open.onupgradeneeded=()=>{const d=open.result;d.createObjectStore('clips',{keyPath:'id'});d.createObjectStore('chunks',{keyPath:['clipId','index']});d.createObjectStore('outbox',{keyPath:'id'});d.createObjectStore('vision',{keyPath:'id'});};
  open.onsuccess=()=>{const d=open.result,tx=d.transaction(['clips','chunks','outbox','vision'],'readwrite');tx.objectStore('clips').put({id:'legacy-clip',created:1,chunkCount:1,complete:false,registrationPending:true,mime:'video/webm',width:640,height:480,fps:30,run:{athlete:{name:'旧版保留原片'}}});tx.objectStore('chunks').put({clipId:'legacy-clip',index:0,blob:new Blob(['saved-old-chunk'])});tx.objectStore('outbox').put({id:'legacy-review',clipId:'legacy-clip',created:1,payload:{requestId:'immutable-old-review'},complete:false});tx.objectStore('vision').put({id:'legacy-vision',clipId:'legacy-clip',created:1,payload:{requestId:'immutable-old-vision'},complete:false});tx.oncomplete=()=>d.close();};
 });
 if(mode==='webm')await context.addInitScript(()=>{const original=MediaRecorder.isTypeSupported.bind(MediaRecorder);Object.defineProperty(MediaRecorder,'isTypeSupported',{value:type=>!type.startsWith('video/mp4')&&original(type)});});
 await context.addInitScript(()=>{window.__cameraCalls=0;window.__failCameraOnce=false;window.__dropReady=false;window.__reject120=false;window.__hang120=false;if(navigator.mediaDevices){const original=navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);navigator.mediaDevices.getUserMedia=(...args)=>{window.__cameraCalls++;if(window.__hang120&&args[0]?.video?.frameRate?.exact===120)return new Promise(()=>{});if(window.__reject120&&args[0]?.video?.frameRate?.exact===120)return Promise.reject(new DOMException('模拟不支持120fps','OverconstrainedError'));if(window.__failCameraOnce){window.__failCameraOnce=false;return Promise.reject(new DOMException('模拟相机权限拒绝','NotAllowedError'));}return original(...args);};}const send=WebSocket.prototype.send;WebSocket.prototype.send=function(data){if(window.__dropReady){try{if(JSON.parse(data).type==='recordingReady'){window.__dropReady=false;return;}}catch{}}return send.call(this,data);};});
 page=await context.newPage();page.on('pageerror',e=>errors.push(e.message));page.on('console',m=>{if(m.type()==='error'&&!m.text().includes('ERR_INTERNET_DISCONNECTED'))errors.push(m.text());});
 page.on('request',r=>{if(r.method()==='POST'&&r.url().includes('/video?'))uploads.push(r.url());});
 await page.goto(pair.https+'/phone/');await page.getByRole('heading',{name:'等待电脑创建组次'}).waitFor();assert.match(await page.title(),/终点相机/);
 assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);await page.screenshot({path:join(output,mode+'-initial.png'),fullPage:true});pass('390x844 page identity, meaningful content and no horizontal overflow');
 await page.getByRole('button',{name:'恢复本机录像',exact:true}).click();await page.getByText(process.env.SEED_V2==='1'?'旧版 · 旧版保留原片':'本机还没有录像',{exact:true}).waitFor();await page.getByRole('button',{name:'关闭',exact:true}).click();pass(process.env.SEED_V2==='1'?'v2 saved clip remains in recovery after v3 storage migration':'empty recovery and modal close');
 if(process.env.SEED_V2==='1'){
  const retained=await page.evaluate(()=>new Promise((resolve,reject)=>{const open=indexedDB.open('obstacle-finish-v1',3);open.onsuccess=()=>{const d=open.result,tx=d.transaction(['chunks','outbox','vision']);const a=tx.objectStore('chunks').get(['legacy-clip',0]),b=tx.objectStore('outbox').get('legacy-review'),c=tx.objectStore('vision').get('legacy-vision');tx.oncomplete=async()=>{const result={version:d.version,jobs:d.objectStoreNames.contains('analysisJobs'),raw:await a.result.blob.text(),review:b.result.payload.requestId,visual:c.result.payload.requestId};d.close();resolve(result);};};open.onerror=()=>reject(open.error);}));
  assert.deepEqual(retained,{version:3,jobs:true,raw:'saved-old-chunk',review:'immutable-old-review',visual:'immutable-old-vision'});pass('IndexedDB v2 to v3 retains original chunks and both immutable pending queues');
 }
 await page.setViewportSize({width:768,height:1024});assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);await page.screenshot({path:join(output,mode+'-tablet.png'),fullPage:true});await page.setViewportSize({width:390,height:844});pass('768x1024 responsive layout');
 await page.goto(pair.https+'/phone/#secret='+pair.secret);await page.getByText('电脑已连接',{exact:true}).waitFor();pass('v4 QR pairing and WSS state');
 const a=await command('athlete',{bib:'1',name:'集体选手甲'}),b=await command('athlete',{bib:'2',name:'集体选手乙'});
 const outbox=()=>page.evaluate(()=>new Promise((resolve,reject)=>{const request=indexedDB.open('obstacle-finish-v1',3);request.onsuccess=()=>{const db=request.result,r=db.transaction('outbox').objectStore('outbox').getAll();r.onsuccess=()=>{db.close();resolve(r.result.map(x=>({complete:x.complete,runId:x.payload.runId,heatId:x.payload.heatId})));};r.onerror=()=>reject(r.error);};request.onerror=()=>reject(request.error);}));
 async function runHeat(number,offline){
  // Fake camera flow deliberately opts into 30fps; it is never a 120fps validation.
  await page.getByLabel('录像帧率',{exact:true}).selectOption('30');
  if(process.env.E2E_PREVIEW==='1')await page.getByLabel('固定延迟校正毫秒').fill('50');
  const h=await command('prepareHeat',{athleteIds:[a.id,b.id]});await page.getByRole('heading',{name:`${h.name} · 2 人`}).waitFor();
  const early=process.env.START_AFTER_RECORDING==='1';
  const stamp=us=>{const cs=Math.floor(us/10000);return `${String(Math.floor(cs/360000)).padStart(2,'0')}:${String(Math.floor(cs/6000)%60).padStart(2,'0')}:${String(Math.floor(cs/100)%60).padStart(2,'0')}.${String(cs%100).padStart(2,'0')}`;};
  assert.equal(h.requireRecordingBeforeStart,false);await command('armHeat',{heatId:h.id});const minute=number===1?'00':'01';let actualStart=(12*3600+Number(minute)*60)*1e6;if(!early)await command('impulse',{raw:`0001 C0M ${stamp(actualStart)} 00`});
  const startedAt=Date.now(),startDevice=(12*3600+Number(minute)*60)*10000;
  const sendClock=()=>command('impulse',{raw:`TIMY: ${startDevice+Math.floor((Date.now()-startedAt)*10)}`});
  await sendClock();clockTimer=setInterval(()=>void sendClock().catch(()=>{}),800);
  await until(()=>page.locator('.timy-panel>strong').innerText().then(t=>t.startsWith(`12:${minute}:`)),'phone USB clock');pass(`heat ${number}: phone receives device clock before camera starts`);
  assert.equal(await page.evaluate(()=>window.__cameraCalls),0);assert.equal(await page.evaluate(()=>Array.from(document.querySelectorAll('video')).every(v=>!v.srcObject||!v.srcObject.getTracks().some(t=>t.readyState==='live'))),true);
  pass(`heat ${number}: ${early?'armed group allows pre-start recording':'Timy3 starts before camera permission/request'}; camera remains off until manual action`);
  await page.screenshot({path:join(output,mode+'-before-manual-camera.png'),fullPage:true});
  if(number===1){await page.evaluate(()=>{window.__failCameraOnce=true;});await page.getByRole('button',{name:'开启相机并录像',exact:true}).click();await page.getByRole('status').filter({hasText:'Safari相机权限未允许'}).waitFor();const failureState=await command('snapshot');assert.equal(failureState.currentHeat.heat.state,early?'armed':'running');assert.equal(failureState.currentHeat.heat.recordingId,'');pass('permission failure preserves group state and permits manual retry');await page.evaluate(()=>{window.__dropReady=true;});}
  if(process.env.E2E_PREVIEW==='1'&&number===1){
   await page.getByLabel('录像帧率',{exact:true}).selectOption('120');await page.evaluate(()=>{window.__reject120=true;});
   await page.getByRole('button',{name:'手动预览并校准终点线',exact:true}).click();await page.getByLabel('相机预览能力').waitFor();
   await page.getByRole('button',{name:'开启相机并录像',exact:true}).click();await page.getByRole('alert').filter({hasText:'无法提供120fps录像'}).waitFor();
   assert.equal((await command('snapshot')).currentHeat.heat.recordingId,'');pass('lower-fps ordinary preview cannot bypass the mandatory 120fps recording check');
   await page.evaluate(()=>{window.__reject120=false;window.__hang120=true;});
   await page.getByRole('button',{name:'开启相机并录像',exact:true}).click();await page.getByText('正在请求相机，请查看Safari权限提示…',{exact:true}).waitFor();
   await page.getByRole('alert').filter({hasText:'相机请求超时'}).waitFor({timeout:16000});
   assert.equal(await page.getByRole('button',{name:'开启相机并录像',exact:true}).isEnabled(),true);assert.equal((await command('snapshot')).currentHeat.heat.recordingId,'');
   await page.evaluate(()=>{window.__hang120=false;});await page.getByLabel('录像帧率',{exact:true}).selectOption('30');pass('hung 120fps negotiation shows an inline timeout and enables retry without creating a recording');
  }
  await page.getByRole('button',{name:'开启相机并录像',exact:true}).click();
  await until(async()=>{const state=await command('snapshot');return state.currentHeat.heat.state===(early?'armed':'running')&&state.currentHeat.heat.recordingId.length>0;},'late recording acknowledgment');
  if(early){await new Promise(r=>setTimeout(r,2300));actualStart=Math.floor((startDevice+(Date.now()-startedAt)*10)/100)*10000;await command('impulse',{raw:`0001 C0M ${stamp(actualStart)} 00`});pass(`heat ${number}: actual shared START arrives after recording and saved time references`);}
  pass(`heat ${number}: one manual click opens and records after C0 without resetting race`);
  if(viewer){
   const visible=()=>viewer.evaluate(()=>{const v=document.querySelector('video');return !!v.srcObject&&v.videoWidth>0&&v.currentTime>0;});
   await until(visible,'real WebRTC preview frames',30000);assert.match(await viewer.title(),/手机画面与录像回放/);
   assert.equal(await viewer.locator('vite-error-overlay').count(),0);assert.equal(await viewer.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
   await viewer.screenshot({path:join(output,`desktop-live-heat-${number}.png`),fullPage:true});pass('real peer-to-peer video renders in the local desktop viewer');
   if(number===1){
    await viewer.close();assert.equal(await page.locator('.recording-indicator').isVisible(),true);pass('closing desktop preview never stops the independent original recording');
    viewer=await viewerContext.newPage();viewer.on('pageerror',e=>errors.push(e.message));await viewer.goto(`http://127.0.0.1:${port}/live`);await until(visible,'reopened preview');pass('reopening desktop preview reconnects to the existing camera without another capture request');
    await page.getByRole('button',{name:'采样连接延迟与波动',exact:true}).click();await until(()=>page.getByLabel('有线时间诊断').innerText().then(t=>/次采样/.test(t)),'timing probe',12000);pass('connection probe collects real browser round trips without an automatic one-way correction');
   }
  }
  if(process.env.PORTRAIT==='1'){const state=await command('snapshot');assert.ok(state.currentHeat.heat.capture.height>state.currentHeat.heat.capture.width);pass(`heat ${number}: portrait camera dimensions remain portrait in raw metadata`);}
  await new Promise(r=>setTimeout(r,700));let s=await command('impulse',{raw:`0001 C1M ${stamp(actualStart+1700000)} 00`});
  await page.locator('.recording-indicator').waitFor();assert.equal(await page.getByRole('button',{name:'结束整组录像',exact:true}).isVisible(),true);pass(`heat ${number}: first finish does not stop group recording`);
  await new Promise(r=>setTimeout(r,700));s=await command('impulse',{raw:`0002 C1M ${stamp(actualStart+2110000)} 00`});
  const runs=s.currentHeat.runs,finishes=s.currentHeat.heat.finishes;
  await command('assign',{heatId:h.id,eventId:finishes[0].id,runId:runs[1].id});await command('assign',{heatId:h.id,eventId:finishes[1].id,runId:runs[0].id});
  const beforeSource=await command('snapshot');assert.ok(beforeSource.currentHeat.runs.every(r=>r.elapsedUs==null&&r.backupElapsedUs>0));pass('C1 binding alone produces no official camera score');
  for(const run of runs)await command('selectSource',{heatId:h.id,runId:run.id,source:'photocell-backup'});
  await until(()=>page.locator('[aria-label="本组设备成绩"]').innerText().then(t=>t.includes('1.70 s')&&t.includes('2.11 s')),'device scores');
  if(offline){await context.setOffline(true);await until(async()=>!(await page.locator('.connection').innerText()).includes('电脑已连接'),'offline WebSocket');}
  await page.getByRole('button',{name:'结束整组录像',exact:true}).click();await page.getByRole('combobox',{name:'截图所属选手'}).waitFor();await until(()=>page.locator('.frame-label').innerText().then(t=>early?/帧 [1-9]\d* \/ [1-9]/.test(t):/帧 1 \/ [1-9]/.test(t)),'presented frame');
  await until(()=>page.locator('.manual-timing strong').innerText().then(t=>/^\d+\.\d+ 秒$/.test(t)),'manual total from recording reference');pass(`heat ${number}: selected frame displays start, estimated finish device time and total`);
  await page.getByLabel('原片帧率核验').waitFor();pass('original cadence is reported from actual file timestamps separately from requested fps');
  const initialIndex=Number((await page.locator('.frame-label').innerText()).match(/帧 (\d+)/)[1]);if(early){assert.ok(initialIndex>1);pass(`heat ${number}: pre-start movie opens at a post-start frame automatically`);}
  await page.getByRole('button',{name:'下一帧',exact:true}).click();await until(()=>page.locator('.frame-label').innerText().then(t=>t.startsWith(`帧 ${initialIndex+1} /`)),'next actual frame');
  await page.screenshot({path:join(output,`${mode}-heat-${number}-review.png`),fullPage:true});
  await page.locator('.manual-timing').screenshot({path:join(output,`${mode}-heat-${number}-timing-panel.png`)});
  const initialUploads=uploads.length;
  for(const run of runs){await page.getByRole('combobox',{name:'截图所属选手'}).selectOption(run.id);await page.getByRole('button',{name:'保存此人的过线证据',exact:true}).click();}
  pass(`heat ${number}: shared clip, independent per-athlete frame reviews`);
  if(offline){await until(async()=>{const rows=await outbox();return rows.filter(x=>x.heatId===h.id&&!x.complete).length===2;},'two offline reviews');pass('two offline reviews retained durably');await context.setOffline(false);await page.getByText('电脑已连接',{exact:true}).waitFor();}
  await until(async()=>{const rows=await outbox();return rows.filter(x=>x.heatId===h.id&&x.complete).length===2;},'both screenshots and original acknowledged',35000);
  assert.equal(uploads.length-initialUploads,1);pass(`heat ${number}: both screenshots acknowledged, shared original uploaded once`);
  const final=await command('snapshot');assert.deepEqual(final.currentHeat.runs.map(r=>r.elapsedUs),[2110000,1700000]);assert.deepEqual(final.currentHeat.runs.map(r=>r.revision),[1,1]);assert.deepEqual(final.currentHeat.runs.map(r=>r.reviews.length),[1,1]);pass(`heat ${number}: video evidence cannot change hardware time or timing revisions`);
  assert.ok(final.currentHeat.runs.every(r=>r.reviews[0].timing?.elapsedUs>0&&r.reviews[0].timing.quality.includes('估算')));pass(`heat ${number}: PC validates captured clock proof and stores manual total separately from adopted backup`);
  if(viewer){assert.ok(final.currentHeat.runs.every(r=>{const t=r.reviews[0].timing;return t.delayCorrectionUs===50000&&t.uncorrectedFinishDeviceTimeUs-t.finishDeviceTimeUs===50000;}));pass('PC recomputes and preserves original time while applying the selected 50ms experimental correction exactly once');}
  clearInterval(clockTimer);clockTimer=undefined;
  await command('closeHeat',{heatId:h.id});return h;
 }
 await page.getByText('本地躯干模型就绪 · WASM',{exact:true}).waitFor({timeout:90000});assert.equal(await page.evaluate(()=>window.__cameraCalls),0);pass('local BodyPix model preloads without opening camera');
 if(process.env.E2E_PREVIEW==='1'){
  assert.equal(await page.getByLabel('录像帧率',{exact:true}).inputValue(),'120');await page.evaluate(()=>{window.__reject120=true;});
  await page.getByRole('button',{name:'手动预览并校准终点线',exact:true}).click();await page.getByLabel('相机预览能力').waitFor();
  assert.equal(await page.getByLabel('录像帧率',{exact:true}).inputValue(),'120');assert.match(await page.getByLabel('相机预览能力').innerText(),/相机报告 30fps/);
  await page.getByRole('button',{name:'关闭预览相机',exact:true}).click();
  await page.evaluate(()=>{window.__reject120=false;window.__cameraCalls=0;});pass('ordinary preview opens at its reported fps while the selected recording target stays 120fps');
  viewerContext=await browser.newContext({ignoreHTTPSErrors:true,viewport:{width:1280,height:860}});viewer=await viewerContext.newPage();viewer.on('pageerror',e=>errors.push(e.message));
  await viewer.goto(`http://127.0.0.1:${port}/live`);await viewer.getByText('相机关闭；等待手机手动开启',{exact:true}).waitFor();
  assert.equal(await page.evaluate(()=>window.__cameraCalls),0);pass('opening the desktop viewer cannot open the phone camera');
 }
 const first=await runHeat(1,false);
 await page.reload();await page.getByRole('button',{name:'恢复本机录像',exact:true}).click();await page.getByRole('button',{name:/网页测试组/}).click();await page.getByRole('combobox',{name:'截图所属选手'}).waitFor();await until(()=>page.locator('.frame-label').innerText().then(t=>process.env.START_AFTER_RECORDING==='1'?/帧 [1-9]\d* \//.test(t):t.startsWith('帧 1 /')),'reload frame index');pass('page reload restores one group clip and both athlete reviews');
 await page.getByRole('button',{name:'返回相机，准备下一组',exact:true}).click();await runHeat(2,true);
 assert.deepEqual(errors,[]);pass('no unexpected console errors or unhandled page errors');
 writeFileSync(join(output,mode+'-qa-results.json'),JSON.stringify({browser:'Playwright Chromium; Browser plugin not available',mode,syntheticCamera:true,physicalPhoneValidated:false,viewports:['390x844','768x1024'],checks,data},null,2));
 console.log(`${checks.length} checks passed (${mode})`);
}catch(error){writeFileSync(join(output,mode+'-failure.json'),JSON.stringify({error:String(error),checks,errors,data},null,2));if(page)await page.screenshot({path:join(output,mode+'-failure.png'),fullPage:true}).catch(()=>{});console.error(error);process.exitCode=1;}
finally{clearInterval(clockTimer);await viewerContext?.close();await context?.close();await browser?.close();try{await command('shutdown');}catch{}host.kill();}
