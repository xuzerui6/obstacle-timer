import {freePortPair} from './test-host-port.mjs';
import {chromium} from 'playwright';
import {spawn} from 'node:child_process';
import {mkdtempSync,existsSync,readFileSync,mkdirSync,writeFileSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {fileURLToPath} from 'node:url';
import {createHash,createHmac} from 'node:crypto';
import {createFile} from 'mp4box';
import assert from 'node:assert/strict';
const root=fileURLToPath(new URL('../../../',import.meta.url)),data=mkdtempSync(join(tmpdir(),'native-monitor-')),port=await freePortPair();
const output=process.env.E2E_OUTPUT??join(root,'artifacts/native-monitor');mkdirSync(output,{recursive:true});
const dotnet=process.env.DOTNET_PATH??(existsSync(join(root,'.tools/dotnet/dotnet.exe'))?join(root,'.tools/dotnet/dotnet.exe'):'dotnet');
const host=spawn(dotnet,[join(root,'src/ObstacleTimer.Desktop/bin/Release/net10.0-windows/ObstacleTimer.dll'),'--headless','--simulate','--data',data,'--port',String(port)],{stdio:['pipe','pipe','pipe'],windowsHide:true});host.stderr.on('data',x=>process.stderr.write(x));
let incoming='',counter=0;const pending=new Map();
host.stdout.setEncoding('utf8');host.stdout.on('data',text=>{incoming+=text;while(incoming.includes('\n')){const end=incoming.indexOf('\n'),line=incoming.slice(0,end);incoming=incoming.slice(end+1);try{const r=JSON.parse(line),p=pending.get(r.id);if(p){pending.delete(r.id);r.ok?p.resolve(r.result):p.reject(Error(r.error));}}catch{}}});
function command(type,body={}){return new Promise((resolve,reject)=>{const id='native-'+(++counter);pending.set(id,{resolve,reject});host.stdin.write(JSON.stringify({id,type,...body})+'\n');setTimeout(()=>{if(pending.delete(id))reject(Error('Command timeout '+type));},30000).unref();});}
let hostError;host.on('error',error=>{hostError=error;});
let browser;const checks=[],pageErrors=[],unexpectedConsole=[];
// Slow CI runners decode/seek the fixture video far slower than a dev
// machine; these waits assert eventual state, not product latency.
async function until(fn,label,timeout=60000){const end=Date.now()+timeout;while(Date.now()<end){if(await fn())return;await new Promise(r=>setTimeout(r,100));}throw Error('Timeout '+label);}
function pass(x){checks.push(x);console.log('PASS '+x);}
try{
 console.log('Native monitor test host ports:',port,port+1);
 await until(()=>{if(hostError)throw hostError;if(host.exitCode!=null)throw Error('Test host exited before ready: '+host.exitCode+' on '+port);return existsSync(join(data,'headless-pair.json'));},'host on '+port,60000);
 const pair=JSON.parse(readFileSync(join(data,'headless-pair.json'),'utf8')),base=`http://127.0.0.1:${port}`;
 const response=await fetch(base+'/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({secret:pair.secret,deviceId:'native-fixture'})});assert.ok(response.ok);const {token}=await response.json();
 const headers={Authorization:`Bearer ${token}`};
 async function api(path,init={}){const r=await fetch(base+path,{...init,headers:{...headers,...init.headers}});assert.ok(r.ok,`${path}: ${r.status} ${await r.clone().text()}`);return r.json();}
 browser=await chromium.launch({executablePath:process.env.CHROMIUM_EXECUTABLE,headless:true});const context=await browser.newContext({ignoreHTTPSErrors:true,viewport:{width:1280,height:900}});const page=await context.newPage();
 page.on('pageerror',error=>pageErrors.push(error.message));
 page.on('console',message=>{if(message.type()==='error'&&!/Failed to load resource.*(?:409|410|503)/.test(message.text()))unexpectedConsole.push(message.text());});
 await page.goto(base+'/phone/desktop.html');assert.equal(await page.locator('#monitor-version').innerText(),'v'+(await api('/api/health')).appVersion);
 assert.equal(new URL(page.url()).pathname,'/phone/desktop.html');assert.match(await page.title(),/手机画面与录像回放/);assert.equal(await page.locator('h1').innerText(),'手机实时画面');
 await page.evaluate(({port,token})=>new Promise((resolve,reject)=>{const ws=new WebSocket(`wss://127.0.0.1:${port+1}/api/ws?access_token=${token}`);window.fixturePhone=ws;ws.onerror=reject;ws.onmessage=e=>{if(JSON.parse(e.data).type==='state')resolve();};}),{port,token});
 await until(async()=>(await api('/api/native/session')).previewWanted,'viewer demand');
 const athlete=await command('athlete',{bib:'17',name:'人工复核选手'}),nextAthlete=await command('athlete',{bib:'017',name:'下一位选手'}),heat=process.env.SCHEDULE_TEST?await command('scheduledFixture',{}):await command('prepareHeat',{orderOnly:process.env.PK_ORDER_TEST==='1',athleteIds:[athlete.id,nextAthlete.id]});
 const jpeg=await page.evaluate(()=>{const c=document.createElement('canvas');c.width=640;c.height=360;const ctx=c.getContext('2d');ctx.fillStyle='#237a59';ctx.fillRect(0,0,640,360);ctx.fillStyle='white';ctx.font='24px sans-serif';ctx.fillText('NATIVE PREVIEW FIXTURE',20,100);return c.toDataURL('image/jpeg').split(',')[1];});
 const preview=()=>fetch(base+`/api/native/preview?sessionId=${pair.sessionId}&clientUs=${Date.now()*1000}`,{method:'POST',headers,body:Buffer.from(jpeg,'base64')});
 await preview();const timer=setInterval(()=>void preview(),400);
 fixture: try{
  await page.locator('#native-preview').waitFor({state:'visible'});assert.equal(await page.locator('#native-preview').evaluate(e=>e.naturalWidth),640);pass('native JPEG preview appears in the existing desktop monitor without WebRTC');
  const video=Buffer.from(await page.evaluate(async()=>{
   const c=document.createElement('canvas');c.width=320;c.height=180;const ctx=c.getContext('2d');const stream=c.captureStream(30),recorder=new MediaRecorder(stream,{mimeType:'video/mp4'}),chunks=[];
   recorder.ondataavailable=e=>chunks.push(e.data);const stopped=new Promise(r=>recorder.onstop=r);const timer=setInterval(()=>{ctx.fillStyle=`hsl(212 40% ${34+Date.now()%12}%)`;ctx.fillRect(0,0,320,180);},30);
   recorder.start();await new Promise(r=>setTimeout(r,1200));recorder.stop();await stopped;clearInterval(timer);stream.getTracks().forEach(t=>t.stop());return Array.from(new Uint8Array(await new Blob(chunks).arrayBuffer()));
  }));
  await api('/api/native/recordings',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({recordingId:'native-video-fixture',deviceId:'native-fixture',sessionId:pair.sessionId,heatId:heat.id,createdUtc:new Date().toISOString()})});
  async function upload(kind,bytes,recordingId='native-video-fixture'){const hash=createHash('sha256').update(bytes).digest('hex'),split=Math.floor(bytes.length/2);for(const [offset,part]of [[0,bytes.subarray(0,split)],[split,bytes.subarray(split)]])await api(`/api/native/recordings/${recordingId}/${kind}?offset=${offset}&length=${bytes.length}&sha256=${hash}`,{method:'POST',body:part});}
  const file=createFile(false);let track;file.onReady=info=>track=info.videoTracks[0];const buffer=video.buffer.slice(video.byteOffset,video.byteOffset+video.byteLength);buffer.fileStart=0;file.appendBuffer(buffer);file.flush();
  const pts=file.getTrackSamplesInfo(track.id).map(s=>Math.round(s.cts*1e6/s.timescale));
  await upload('frames',Buffer.from(JSON.stringify({cameraMappingVerified:true,framePtsUs:pts,frameClientUs:pts.map(p=>1000000+p),frameRotationDegrees:pts.map(p=>p<200000?0:p<500000?90:p<800000?180:270),frameFinishLinePositions:pts.map(()=>.4)})));
  if(process.env.PK_ORDER_TEST!=='1')await upload('alignment',Buffer.from(JSON.stringify({version:2,sessionId:pair.sessionId,maps:[{sessionId:pair.sessionId,sampledClientUs:1000000,offsetUs:100000,rttUs:1000,jitterUs:0,samples:[1,2,3,4,5]}],anchors:[{sessionId:pair.sessionId,hostUs:1100000,deviceTimeUs:43200000000,deviceId:'d',connectionId:'c',source:'simulation'}],start:{deviceTimeUs:43199000000,hostUs:100000,deviceId:'d',connectionId:'c',source:'simulation'}})));
  await upload('video',video);
  if(process.env.SCHEDULE_TEST){
   await api('/api/native/capture-state',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({
    captureId:'native-video-fixture',deviceId:'native-fixture',sessionId:pair.sessionId,heatId:heat.id,state:'saved',revision:1,note:'',appVersion:'0.5.6'})});
   await page.getByRole('button',{name:'回放录像'}).click({timeout:12000});
   const buttons=page.locator('#judging-roster button');
   await buttons.nth(6).waitFor({timeout:12000});
   if(process.env.PK_LAYOUT){
    await page.evaluate(()=>window.obstacleMonitor.setDesk(true));
    await page.waitForFunction(()=>document.querySelector('#original').readyState>=2);
    for (const [width,height,rotation,name] of [[980,560,'0','wide'],[980,560,'90','portrait'],[1280,720,'0','large'],[720,412,'0','compact']]){
     await page.setViewportSize({width,height});
     await page.locator('#original-rotation').selectOption(rotation,{force:true});
     await page.waitForFunction(rotation=>document.querySelector('#original').dataset.rotation===rotation,rotation);
     await page.evaluate(()=>new Promise(done=>requestAnimationFrame(()=>requestAnimationFrame(done))));
     const metrics=await page.evaluate(()=>{
      const rect=sel=>document.querySelector(sel).getBoundingClientRect();
      const image=rect('#original-surface'),stage=rect('#video-stage');
      return {gap:stage.width-image.width,stroke:rect('#original-finish-line .finish-line-stroke').width,
       target:rect('#original-finish-line').width,ratio:image.width/image.height,
       room:rect('.judging-roster').bottom-rect('#judging-roster .primary').bottom};
     });
     assert.ok(Math.abs(metrics.gap)<2 && metrics.room>=0,JSON.stringify(metrics));
     assert.ok(Math.abs(metrics.ratio-(rotation==='90'?9/16:16/9))<.01);
     assert.ok(metrics.stroke===1 && metrics.target>=24);
     await page.screenshot({path:join(output,name+'.png')});
    }
    await page.locator('#original-fullscreen').click();
    await page.locator('#replay-player.is-fullscreen').waitFor({timeout:5000});
    await page.locator('#original-fullscreen').click();
    await page.locator('#next-frame').click();
    await page.locator('#previous-frame').click();
    pass('PK replay proportional video, one-pixel finish line, accessible grip and compact controls');
   }
   await buttons.nth(1).click();await buttons.nth(4).click();
   assert.equal(await buttons.nth(1).isDisabled(),false);
   for(const i of [3,1,0,2])await buttons.nth(i).click();
   if(process.env.PK_LAYOUT){
    assert.equal(await page.locator('#heat-evidence').innerText(),'已选 4 / 4 人');
    await page.screenshot({path:join(output,'ranked.png')});
    assert.ok(await page.evaluate(()=>document.querySelector('#judging-roster .primary').getBoundingClientRect().bottom<=document.querySelector('.judging-roster').getBoundingClientRect().bottom));
   }
   assert.equal(await page.locator('#manual-save').isVisible(),false);
   await buttons.nth(6).click();
   await until(async()=>!(await api('/api/native-view/recordings/native-video-fixture/reviews')).scheduled,'saved scheduled PK');
   const result=await api('/api/native-view/recordings/native-video-fixture/reviews');
   assert.deepEqual(result.results.map(r=>r.rank),[3,2,4,1]);
   assert.ok(result.results.every(r=>r.elapsedUs==null));
   assert.deepEqual(pageErrors,[]);
   pass('scheduled PK ordered clicks, undo and confirmation without elapsed time');
   break fixture;
  }
  if(process.env.PK_ORDER_TEST==='1'){
   await page.getByRole('button',{name:'回放录像'}).click({timeout:12000});
   await page.locator('#judging-roster button').first().click({timeout:12000});
   await page.locator('#manual-save').click({timeout:12000});
   await page.getByText('第 1 名',{exact:true}).first().waitFor({timeout:9000});
   assert.equal(await page.locator('#set-video-zero').isVisible(),false);
   await page.locator('#next-frame').click();
   await page.locator('#judging-roster button').filter({hasText:'下一位选手'}).click();
   await page.locator('#manual-save').click({timeout:12000});
   await page.getByText('第 2 名',{exact:true}).first().waitFor({timeout:9000});
   const data=await api('/api/native-view/recordings/native-video-fixture/reviews');
   assert.equal(data.reviews.length,2);
   const closing=await api('/api/native-view/recordings/native-video-fixture/closing-check');
   assert.deepEqual(closing.reviewList,[]);
   assert.ok(!closing.evidenceGaps.some(gap=>/起跑|开始画面|固定基准|alignment/.test(gap)));
   assert.ok(data.results.every(row=>row.rank && row.elapsedUs==null));
   assert.ok(data.reviews.every(row=>row.timingMethod==='video-order' && row.elapsedUs==null && row.deviceUs==null));
   assert.deepEqual(pageErrors,[]);
   pass('PK saves two finish places with no START, time or zero');
   break fixture;
  }
  await page.getByRole('button',{name:'回放录像'}).waitFor();pass('completed original appears only after checksum acknowledgement and independent time-evidence receipt');
  let timingRequests=0;
  await page.route('**/api/native-view/recordings/native-video-fixture/timing',async route=>{timingRequests++;if(timingRequests===1){await route.fulfill({status:409,contentType:'application/json',body:JSON.stringify({error:'synthetic missing index'})});return;}await new Promise(r=>setTimeout(r,1800));await route.continue();});
  await page.getByRole('button',{name:'回放录像'}).click();await until(()=>page.locator('#original').evaluate(e=>e.readyState>=2),'verified MP4 playback');
  await until(()=>page.locator('#original-clock-quality').textContent().then(t=>t.includes('HTTP 409')),'timing failure visible');
  assert.equal(await page.locator('#manual-save').isDisabled(),true);assert.match(await page.locator('#manual-blocker').innerText(),/逐帧时间/);
  await page.locator('#reload-timing').click();
  await until(()=>page.locator('#set-video-zero').isEnabled(),'paused first frame can set zero after delayed timing recovery');
  assert.equal(await page.locator('#manual-save').isDisabled(),true);
  await until(()=>page.locator('#original-clock').innerText().then(t=>t.includes('12:00:00.')&&!t.includes('待核验')),'archived time displays before selecting zero');
  assert.match(await page.locator('#replay-time-hud').innerText(),/本组用时：1\./);
  assert.equal(await page.locator('#original-line-position').inputValue(),'400');
  pass('before zero, both archived Timy3 and common-start elapsed appear in the replay HUD while saving still requires zero');
  await until(()=>page.locator('#judging-roster button').count().then(n=>n===2),'pending roster');
  assert.equal(await page.locator('#manual-runner').inputValue(),'');
  const bib=page.getByRole('textbox',{name:'号码快选'});
  await bib.fill('01');await bib.press('Enter');assert.equal(await page.locator('#manual-runner').inputValue(),'');
  await bib.fill('017');await bib.press('Enter');
  assert.match(await page.locator('#manual-runner option:checked').textContent(),/^017 /);
  await bib.fill('17');await bib.press('Enter');
  assert.match(await page.locator('#manual-runner option:checked').textContent(),/^17 /);
  assert.equal(await page.locator('#closing-dialog').isVisible(),false);
  await page.locator('#closing-check').click();
  await until(()=>page.locator('#closing-content').innerText().then(t=>t.includes('待判 · 2')&&t.includes('证据不完整')),'one-action closing check');
  await page.getByRole('button',{name:'关闭',exact:true}).click();
  pass('persistent roster keeps leading-zero bibs distinct and one action opens a read-only heat check');
  await page.locator('#set-video-zero').click();
  await until(()=>page.locator('#manual-save').isEnabled(),'saving historical zero enables manual review');
  const initialZero=(await api('/api/native-view/recordings/native-video-fixture/zeros'))[0];
  assert.ok(initialZero.deviceUs>=43200000000);assert.ok(initialZero.proof);
  await page.unroute('**/api/native-view/recordings/native-video-fixture/timing');
  pass('missing index blocks save visibly; delayed metadata recovers the already-presented paused frame without a new seek');
  const clockPts=async()=>Number((await page.locator('#original-clock-quality').textContent()).match(/PTS (\d+)μs/)?.[1]);
  const startIndex=pts.indexOf(initialZero.framePtsUs);
  await page.keyboard.press('Shift+ArrowRight');
  await until(async()=>await clockPts()===pts[startIndex+10],'ten-frame key moves across ten indexed frames');
  await page.keyboard.press('j');
  await until(async()=>await clockPts()===pts[0],'one second back uses PTS and clamps at the first frame');
  pass('indexed frame steps and PTS-based second steps update the presented frame');
  await page.locator('#original').evaluate(e=>{e.currentTime=.5;});await until(()=>page.locator('#original').evaluate(e=>Math.abs(e.currentTime-.5)<.1&&!e.seeking),'range seek');pass('computer plays and seeks the exact synchronized MP4 original');
  await until(()=>page.locator('#original-clock').innerText().then(t=>t.includes('12:00:00.')&&!t.includes('待核验')),'recorded device clock at displayed frame');
  const zeroRoute='**/api/native-view/recordings/native-video-fixture/zeros';
  const zeroEndpoint='/api/native-view/recordings/native-video-fixture/zeros';
  const otherJudge=await browser.newContext({ignoreHTTPSErrors:true});
  const otherZero=async request=>{
   const response=await otherJudge.request.post(base+zeroEndpoint,{data:request});
   assert.equal(response.ok(),true,await response.text());
  };
  let sameFrameWrites=0;
  await page.route(zeroRoute,async route=>{
   if(route.request().method()==='POST'&&sameFrameWrites++===0){
    const request=route.request().postDataJSON();
    await otherZero({...request,requestId:'other-window-same'});
   }
   await route.continue();
  });
  await page.locator('#set-video-zero').click();
  await until(()=>page.locator('#video-zero-status').innerText().then(t=>t.includes('第2次')),'same-frame competing zero version');
  assert.equal(await page.locator('#accept-other-zero').isVisible(),false);
  assert.equal(sameFrameWrites,1);
  await page.unroute(zeroRoute);
  pass('same frame and timing basis accepts the competing version without a choice or another POST');
  const chosenZero=(await api('/api/native-view/recordings/native-video-fixture/zeros'))[1];
  assert.ok(chosenZero.framePtsUs>300000);assert.ok(Number(await page.locator('#original-position').inputValue())<.001);
  const seekingHud=await page.locator('#original-position').evaluate(e=>new Promise(resolve=>{document.querySelector('#original').addEventListener('seeking',()=>resolve(document.querySelector('#replay-time-hud').textContent),{once:true});e.value='.3';e.dispatchEvent(new Event('input'));}));
  assert.equal(seekingHud,'正在定位画面与Timy3时间…');
  await until(()=>page.locator('#original').evaluate(e=>!e.seeking&&e.currentTime>.7),'scrub input seeks while dragging');
  await until(()=>page.locator('#original-clock').innerText().then(t=>t.includes('12:00:00.')&&!t.includes('正在定位')),'scrub updates device clock');pass('dragging the video timeline displays the recorded Timy3 timestamp and shared-start elapsed');
  assert.match(await page.locator('#video-relative-time').innerText(),/距开始画面：0\./);
  pass('selected replay frame becomes segment zero; later scrub uses frozen T0 plus actual PTS difference');
  const originalSource=await page.locator('#original').getAttribute('src');
  await page.locator('#original-fullscreen').click();
  await until(()=>page.evaluate(()=>document.fullscreenElement?.id==='replay-player'),'entire replay player enters fullscreen');
  for(const id of ['original-position','original-fullscreen','previous-frame','next-frame','original-clock','manual-runner','manual-save','set-video-zero','adopt-review']){
   assert.ok(await page.locator('#'+id).isVisible(),id+' remains visible in fullscreen');
   assert.ok(await page.locator('#'+id).evaluate(e=>!!e.closest('#replay-player')),id+' is inside the fullscreen player');
   assert.ok(await page.locator('#'+id).evaluate(e=>{const r=e.getBoundingClientRect();return r.top>=0&&r.bottom<=innerHeight+1;}),id+' stays within the fullscreen window');
  }
  assert.equal(await page.locator('#original-fullscreen').innerText(),'退出全屏');
  const beforeFullscreenStep=await page.locator('#original').evaluate(e=>e.currentTime);
  await page.locator('#next-frame').click();
  await until(()=>page.locator('#original').evaluate((e,t)=>!e.seeking&&e.currentTime>t,beforeFullscreenStep),'fullscreen next frame changes actual video');
  const timelineBox=await page.locator('#original-position').boundingBox();
  const zeroFraction=await page.locator('#original-position').evaluate(e=>(-Number(e.min))/(Number(e.max)-Number(e.min)));
  await page.mouse.move(timelineBox.x+timelineBox.width*(zeroFraction+(1-zeroFraction)*.8),timelineBox.y+timelineBox.height/2);await page.mouse.down();await page.mouse.move(timelineBox.x+timelineBox.width*(zeroFraction+(1-zeroFraction)*.3),timelineBox.y+timelineBox.height/2,{steps:6});await page.mouse.up();
  await until(()=>page.locator('#original-clock').innerText().then(t=>t.includes('12:00:00.')&&!t.includes('正在定位')),'fullscreen timeline updates Timy3 and elapsed');
  assert.match(await page.locator('#original-clock').innerText(),/本组用时：\d/);
  assert.ok(await page.locator('#video-stage').evaluate(e=>e.clientHeight/innerHeight>=.7),'fullscreen reserves at least 70% height for video');
  const fullClock=await page.locator('#original-clock').innerText();await page.locator('#player-settings-toggle').click();await page.locator('#original-zoom').selectOption('2');
  assert.equal(await page.locator('#original-clock').innerText(),fullClock);await page.locator('#original-zoom').selectOption('1');
  await page.locator('#player-settings-toggle').click();
  await page.screenshot({path:join(output,'replay-fullscreen.png')});
  await page.locator('#original-fullscreen').click();
  await until(()=>page.evaluate(()=>!document.fullscreenElement),'visible button exits fullscreen');
  assert.equal(await page.locator('#original').getAttribute('src'),originalSource);
  await page.evaluate(()=>{window.savedFullscreenRequest=HTMLElement.prototype.requestFullscreen;HTMLElement.prototype.requestFullscreen=()=>Promise.reject(Error('embedded fullscreen unavailable'));});
  await page.locator('#original-fullscreen').click();
  await until(()=>page.locator('#replay-player').evaluate(e=>e.classList.contains('is-fullscreen')),'embedded fallback enlarges complete player');
  assert.equal(await page.locator('#original-fullscreen').innerText(),'退出全屏');
  await page.keyboard.press('Escape');
  await until(()=>page.locator('#replay-player').evaluate(e=>!e.classList.contains('is-fullscreen')),'Escape exits embedded fallback');
  await page.evaluate(()=>{HTMLElement.prototype.requestFullscreen=window.savedFullscreenRequest;});
  pass('fullscreen retains timeline, frame steps, timing and judgment controls; exit button and embedded Escape fallback restore the same video');
  await until(()=>page.locator('#original').evaluate(e=>['180','270'].includes(e.dataset.rotation)),'replay follows recorded frame direction');
  const clockBeforeRotate=await page.locator('#original-clock').innerText();
  await page.locator('#player-settings-toggle').click();
  await page.locator('#original-rotation').selectOption('90');
  await until(()=>page.locator('#original').evaluate(e=>e.dataset.rotation==='90'),'old original manual direction override');
  assert.equal(await page.locator('#original-clock').innerText(),clockBeforeRotate);
  await page.locator('#original-finish-line').scrollIntoViewIfNeeded();
  await page.locator('#playback-rate').selectOption('0.5');
  assert.equal(await page.locator('#original').evaluate(e=>e.playbackRate),.5);
  await page.locator('#playback-rate').selectOption('1');
  const positionBeforeG=await page.locator('#original').evaluate(e=>e.currentTime);
  await page.locator('#photocell-frame').click();
  await until(()=>page.locator('#runner-status').textContent().then(t=>t.includes('匹配')||t.includes('同组起跑')),'missing photocell keeps playback position');
  assert.equal(await page.locator('#original').evaluate(e=>e.currentTime),positionBeforeG);
  const lineBox=await page.locator('#original-finish-line').boundingBox(),surfaceBox=await page.locator('#original-surface').boundingBox();
  await page.mouse.move(lineBox.x+lineBox.width/2,lineBox.y+lineBox.height/2);await page.mouse.down();await page.mouse.move(surfaceBox.x+surfaceBox.width*.6,lineBox.y+lineBox.height/2,{steps:6});await page.mouse.up();
  assert.equal(await page.locator('#original-finish-line').getAttribute('aria-valuenow'),'600');
  await page.keyboard.press('ArrowLeft');assert.equal(await page.locator('#original-finish-line').getAttribute('aria-valuenow'),'590');
  assert.equal(await page.locator('#original-clock').innerText(),clockBeforeRotate);
  await page.locator('#original-line-position').evaluate(e=>{e.value='700';e.dispatchEvent(new Event('input'));});
  await page.locator('#line-preset-name').fill('A场地');
  await page.locator('#save-line-preset').click();
  await page.locator('#original-line-center').click();
  await page.locator('#line-presets').selectOption('A场地');
  assert.equal(await page.locator('#original-finish-line').getAttribute('aria-valuenow'),'700');
  assert.ok(await page.locator('#original').evaluate(e=>{const b=e.getBoundingClientRect(),s=document.querySelector('#video-stage').getBoundingClientRect();return b.width<=s.width+2&&b.height<=s.height+2;}));
  pass('replay follows per-frame direction; manual correction fits the entire rotated picture and leaves clock unchanged');
  await until(()=>page.locator('#manual-runner option').count().then(n=>n===2),'manual heat roster');
  await page.evaluate(()=>{const original=HTMLCanvasElement.prototype.toDataURL;HTMLCanvasElement.prototype.toDataURL=function(...args){HTMLCanvasElement.prototype.toDataURL=original;throw Error('synthetic screenshot failure');};});
  await page.locator('#manual-save').click();await until(()=>page.locator('#manual-status').innerText().then(t=>t.includes('synthetic screenshot failure')),'screenshot exception visible');
  assert.equal((await api('/api/native-view/recordings/native-video-fixture/reviews')).reviews.length,0);
  pass('screenshot failures are caught before any result is saved and the button recovers');
  await page.evaluate(()=>{window.savedIdbOpen=IDBFactory.prototype.open;let once=false;IDBFactory.prototype.open=function(...args){if(args[0]==='obstacle-native-desktop-reviews'&&!once){once=true;return {};}return window.savedIdbOpen.apply(this,args);};});
  await page.locator('#manual-save').click();await until(()=>page.locator('#manual-status').innerText().then(t=>t.includes('正在将截图保存')),'local save progress visible');
  await until(()=>page.locator('#manual-status').innerText().then(t=>t.includes('打开超时')),'blocked local queue times out',30000);
  assert.match(await page.locator('#manual-status').innerText(),/尚未确认写入待发送记录/);
  await page.evaluate(()=>{IDBFactory.prototype.open=window.savedIdbOpen;});
  pass('blocked IndexedDB cannot leave save pending forever or falsely claim a durable screenshot');
  await page.route('**/api/native-view/recordings/native-video-fixture/reviews',async route=>{if(route.request().method()==='POST')await route.fulfill({status:503,contentType:'application/json',body:JSON.stringify({error:'synthetic interrupted submission'})});else await route.continue();});
  await page.locator('#original-fullscreen').click();await until(()=>page.evaluate(()=>document.fullscreenElement?.id==='replay-player'),'fullscreen judgment submission');
  await page.locator('#manual-save').click();await until(()=>page.locator('#manual-status').innerText().then(t=>t.includes('本次截图保留在待发送记录')),'durable failed manual submission');
  await page.unroute('**/api/native-view/recordings/native-video-fixture/reviews');await page.reload();
  await page.locator('#recordings button').first().waitFor({state:'attached'});
  if(await page.locator('#clip-menu').isVisible())await page.locator('#clip-menu').click();
  await page.getByRole('button',{name:'回放录像'}).click();
  await page.getByRole('button',{name:'重试保存'}).waitFor();await page.getByRole('button',{name:'重试保存'}).click();await until(()=>page.locator('#manual-status').innerText().then(t=>t.includes('已保存')),'manual review save');
  await until(()=>page.locator('#manual-status').evaluate(e=>{const box=e.getBoundingClientRect();return box.top>=0&&box.bottom<=innerHeight;}),'save confirmation visible without manual scrolling');
  const reviews=await api('/api/native-view/recordings/native-video-fixture/reviews');assert.equal(reviews.reviews.length,1);assert.equal(reviews.members[0].bib,'17');
  assert.match(await page.locator('#judging-roster button[data-state="待采用"]').textContent(),/^17 /);
  const savedReview=reviews.reviews[0];assert.equal(savedReview.zeroId,chosenZero.requestId);assert.equal(savedReview.zeroVersion,2);
  assert.equal(savedReview.displayRotation,90);
  assert.equal(savedReview.finishLine,.7);
  const savedImage=readFileSync(join(data,'native-recordings/native-video-fixture/desktop-reviews',savedReview.requestId+'.jpg'));
  const screenshot=await page.evaluate(async bytes=>{const image=await createImageBitmap(new Blob([new Uint8Array(bytes)],{type:'image/jpeg'}));const c=document.createElement('canvas');c.width=image.width;c.height=image.height;const x=c.getContext('2d');x.drawImage(image,0,0);const pixel=a=>Array.from(x.getImageData(a,Math.round(c.height*.25),1,1).data).slice(0,3);const result={size:[image.width,image.height],line:pixel(Math.round(c.width*.7)),background:pixel(Math.round(c.width*.7)-20)};image.close();return result;},Array.from(savedImage));
  assert.deepEqual(screenshot.size,[180,320]);assert.ok(screenshot.line[1]>150&&screenshot.line.reduce((sum,v,i)=>sum+Math.abs(v-screenshot.background[i]),0)>35);
  pass('saved JPEG uses the same corrected orientation and original PTS as the displayed judgment');
  assert.equal(savedReview.deviceUs,chosenZero.deviceUs+savedReview.framePtsUs-chosenZero.framePtsUs);
  assert.match(await page.locator('#video-zero-status').innerText(),/第2次/);
  pass('manual queue survives interrupted submission and page reload, then retries its immutable request');
  pass('manual screenshot and archived frame time bind to the selected number without a single torso-detection event');
  pass('reload restores zero history and queued judgment keeps its selected origin version');
  await until(()=>page.locator('#original').evaluate(e=>e.readyState>=2&&!e.seeking),'restored original ready');
  await page.locator('#manual-note').fill('draft retained across tabs and reload');
  await page.locator('#original-position').evaluate(e=>{e.value='.2';e.dispatchEvent(new Event('input'));});
  await until(()=>page.locator('#original').evaluate(e=>!e.seeking),'draft selected frame');
  const draftSeconds=await page.locator('#original').evaluate(e=>e.currentTime);
  await page.evaluate(()=>window.obstacleMonitor.saveDraft());
  await page.evaluate(()=>window.obstacleMonitor.pause());
  await until(async()=>!(await api('/api/native/session')).previewWanted,'tab pause releases preview demand');
  await page.evaluate(()=>window.obstacleMonitor.resume());
  assert.equal(await page.locator('#manual-note').inputValue(),'draft retained across tabs and reload');
  await page.reload();
  await until(()=>page.locator('#manual-note').inputValue().then(t=>t==='draft retained across tabs and reload'),'reload restores note draft');
  await until(()=>page.locator('#original').evaluate((e,t)=>!e.seeking&&Math.abs(e.currentTime-t)<.05,draftSeconds),'reload restores actual playback position');
  assert.equal(await page.locator('#manual-runner').inputValue(),savedReview.runId);assert.equal(await page.locator('#original-rotation').inputValue(),'90');assert.equal(await page.locator('#original-line-position').inputValue(),'700');
  pass('tab pause releases live demand while preserving draft; reload restores selected original, runner, note and exact position');
  assert.equal(await page.locator('#adopt-review').isDisabled(),true);
  const unsignedWorkspace=await api('/api/native-view/recordings/native-video-fixture/reviews');
  const unsignedRunner=unsignedWorkspace.results.find(result=>result.runId===savedReview.runId);
  const deniedUnsigned=await fetch(base+`/api/native-view/heats/${heat.id}/manual-results/adopt`,{
   method:'POST',headers:{...headers,'Content-Type':'application/json'},body:JSON.stringify({
    requestId:'unsigned-adoption',heatId:heat.id,runId:savedReview.runId,reviewId:savedReview.requestId,
    expectedHeatVersion:unsignedWorkspace.heatVersion,expectedRevision:unsignedRunner.revision,note:''
   })
  });
  assert.equal(deniedUnsigned.status,409);
  assert.equal(await page.locator('#manual-runner').inputValue(),savedReview.runId);
  pass('unsigned legacy estimates remain available for judging and adoption is blocked in the UI and API');
  await until(()=>page.locator('#set-video-zero').isEnabled(),'ready to test conflicting zero');
  const contested=[];
  await page.route(zeroRoute,async route=>{
   if(route.request().method()==='POST'){
    const request=route.request().postDataJSON();
    contested.push(request);
    const otherFrame=pts.filter(frame=>frame!==request.framePtsUs)[contested.length-1];
    await otherZero({...request,framePtsUs:otherFrame,requestId:'other-window-different-'+contested.length});
   }
   await route.continue();
  });
  await page.locator('#set-video-zero').click();
  await page.locator('#accept-other-zero').waitFor();
  assert.match(await page.locator('#video-zero-status').innerText(),/另一窗口.*第 .+ 帧/);
  assert.equal(contested.length,1);
  await page.getByRole('button',{name:'确认用原选帧覆盖'}).click();
  await until(async()=>contested.length===2&&await page.locator('#accept-other-zero').isEnabled(),'second conflicting version requires an explicit choice');
  assert.notEqual(contested[0].requestId,contested[1].requestId);
  assert.equal(contested[0].framePtsUs,contested[1].framePtsUs);
  await page.locator('#accept-other-zero').click();
  await page.unroute(zeroRoute);
  const retried=[];
  await page.route(zeroRoute,async route=>{
   if(route.request().method()!=='POST'){await route.continue();return;}
   retried.push(route.request().postData());
   if(retried.length===1){
    const saved=await route.fetch();assert.ok(saved.ok());
    await route.fulfill({status:503,contentType:'application/json',body:'{"error":"lost receipt"}'});
   }else await route.continue();
  });
  await page.locator('#set-video-zero').click();
  await until(()=>page.locator('#video-zero-status').innerText().then(t=>t.includes('第5次')),'immutable zero replay after a lost response');
  assert.equal(retried.length,2);
  assert.equal(retried[0],retried[1]);
  assert.equal(await page.locator('#accept-other-zero').isVisible(),false);
  assert.equal((await api(zeroEndpoint)).length,5);
  await page.unroute(zeroRoute);
  pass('only different-frame conflicts require a choice and another race never overwrites silently; a lost receipt reuses the exact POST');
  assert.equal(await page.locator('vite-error-overlay').count(),0);assert.deepEqual(pageErrors,[]);assert.deepEqual(unexpectedConsole,[]);
  await page.screenshot({path:join(output,'native-monitor.png'),fullPage:true});
  await page.locator('#video-zero-status').scrollIntoViewIfNeeded();await page.screenshot({path:join(output,'video-zero-desktop.png')});
  await page.setViewportSize({width:720,height:1000});await page.locator('#video-zero-status').scrollIntoViewIfNeeded();
  assert.equal(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth),true);
  await page.screenshot({path:join(output,'video-zero-narrow.png')});
  await page.locator('#original-fullscreen').click();await until(()=>page.evaluate(()=>document.fullscreenElement?.id==='replay-player'),'narrow fullscreen player');
  for(const id of ['original-position','original-fullscreen','original-clock','previous-frame','next-frame'])assert.ok(await page.locator('#'+id).evaluate(e=>{const r=e.getBoundingClientRect();return r.top>=0&&r.bottom<=innerHeight+1&&r.right<=innerWidth+1;}),id+' is usable in narrow fullscreen');
  await page.screenshot({path:join(output,'replay-fullscreen-narrow.png')});await page.locator('#original-fullscreen').click();
  pass('page identity, meaningful content, no framework overlay, no unexpected console errors and desktop/narrow layouts verified');
  // Exercise the real adoption path with PC-issued clock samples and an audited
  // USB clock reading, while keeping the unsigned original above for rejection.
  const signedId='native-signed-fixture',signedReviews=`/api/native-view/recordings/${signedId}/reviews`;
  const adoptEndpoint=`/api/native-view/heats/${heat.id}/manual-results/adopt`,adoptRoute='**'+adoptEndpoint;
  const phone=await otherJudge.newPage();
  await phone.goto(base+'/api/health');
  await phone.evaluate(({port,token})=>new Promise((resolve,reject)=>{
   const ws=new WebSocket(`wss://127.0.0.1:${port+1}/api/ws?access_token=${token}`);
   window.fixturePhone=ws;ws.onerror=reject;
   ws.onmessage=event=>{if(JSON.parse(event.data).type==='state')resolve();};
  }),{port,token});
  await command('armHeat',{heatId:heat.id});
  await command('impulse',{raw:'0001 C0 12:00:00.0000 00'});
  const {deviceClock:anchor,currentHeat}=await command('impulse',{raw:'TIMY: 432100000\r'});
  const start=currentHeat.heat.start;
  const clockEpoch='monitor-one-key-epoch',client=anchor.hostUs-1_000_000,offsetUs=1_000_000;
  const syncReply=await phone.evaluate(({clockEpoch,t1})=>new Promise((resolve,reject)=>{
   const ws=window.fixturePhone,timer=setTimeout(()=>reject(Error('signed clock request timed out')),30000);
   ws.onmessage=event=>{
    const message=JSON.parse(event.data);if(message.type!=='sync')return;
    clearTimeout(timer);resolve(message.data);
   };
   ws.send(JSON.stringify({type:'sync',data:{id:'monitor-live-sample',t1,clockEpoch}}));
  }),{clockEpoch,t1:client});
  const key=readFileSync(join(data,'sync-proof.key'));
  const sign=(id,t1,t2,t3)=>createHmac('sha256',key).update(`native-epoch-v1|${pair.sessionId}|native-fixture|${clockEpoch}|${id}|${t1}|${t2}|${t3}`).digest('hex');
  assert.equal(syncReply.clockEpoch,clockEpoch);
  assert.equal(syncReply.proof,sign(syncReply.id,syncReply.t1,syncReply.t2,syncReply.t3));
  // Deterministic archived samples exercise a full tracking window without
  // waiting on browser timer scheduling. Sign with this fixture host's key.
  const sampledClientUs=client+1_000_000;
  const samples=Array.from({length:101},(_,i)=>{
   const id=`monitor-sample-${i}`,t4=sampledClientUs+(i-100)*500_000,t1=t4-1_000,t2=t1+500+offsetUs,t3=t2;
   return {id,t1,t2,t3,t4,proof:sign(id,t1,t2,t3)};
  });
  await api('/api/native/recordings',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({
   recordingId:signedId,deviceId:'native-fixture',sessionId:pair.sessionId,heatId:heat.id,createdUtc:new Date().toISOString()
  })});
  await upload('frames',Buffer.from(JSON.stringify({cameraMappingVerified:true,framePtsUs:pts,frameClientUs:pts.map(p=>client+p-pts[0])})),signedId);
  await upload('alignment',Buffer.from(JSON.stringify({version:3,sessionId:pair.sessionId,clockEpoch,clockImplementation:'fixture',
   maps:[{sessionId:pair.sessionId,clockEpoch,sampledClientUs,algorithm:'auto-clock-offset-drift-v1',
    offsetUs,rttUs:1000,jitterUs:0,driftPpm:0,fitResidualUs:0,sampleSpanUs:48_500_000,driftState:'tracking',samples}],
   anchors:[anchor],start})),signedId);
  await upload('session',Buffer.from(JSON.stringify({captureFingerprint:{
   phoneModelId:'fixture-iphone',iosVersion:'26.1',appBuild:'fixture+1',formatId:'wide:0:320x180',
   encoderMode:'fixture-h264',pcAppVersion:(await api('/api/health')).appVersion,
   algorithmVersion:'native-clock-gate-initial-v1+fixed-zero-pts-v1',cameraMode:'fixture-back:30fps',
   orientation:1,cropScale:1,stabilization:'off',focusMode:'locked',lensPosition:.5,
   exposureMode:'locked',minimumExposureUs:1000,maximumExposureUs:1000
  }})),signedId);
  await upload('video',video,signedId);
  await page.setViewportSize({width:1024,height:741});
  if(await page.locator('#clip-menu').isVisible())await page.locator('#clip-menu').click();
  await page.locator(`[data-recording-id="${signedId}"]`).getByRole('button',{name:'回放录像'}).click();
  await until(()=>page.locator('#original').getAttribute('src').then(src=>src?.includes(signedId)),'signed original open');
  const mode=page.locator('#one-key-toggle'),oneKey=page.locator('#one-key-review');
  assert.equal(await mode.getAttribute('aria-pressed'),'false');
  assert.equal(await oneKey.isVisible(),false);
  await page.locator('#judging-roster button').filter({hasText:/^17 ·/}).click();
  const navigationMembers=(await api(signedReviews)).members;
  const finishSnapshot=await command('impulse',{raw:'0001 C1 12:00:10.5000 00'});
  await command('assign',{heatId:heat.id,eventId:finishSnapshot.currentHeat.heat.finishes[0].impulse.eventId,runId:navigationMembers[0].runId});
  let delayedNavigation=false;
  await page.route('**'+signedReviews,async route=>{
   if(route.request().method()==='GET'&&!delayedNavigation&&await page.locator('#photocell-frame').isDisabled()){delayedNavigation=true;await new Promise(resolve=>setTimeout(resolve,3500));}
   await route.continue();
  });
  await page.locator('#photocell-frame').click();
  await until(()=>page.locator('#runner-status').innerText().then(t=>t.includes('正在查找')),'optical navigation acknowledges immediately');
  assert.equal(await page.locator('#photocell-frame').isDisabled(),true);
  await until(()=>page.locator('#runner-status').innerText().then(t=>t.includes('按录像时钟定位')),'optical navigation works before a zero and survives heartbeat-length delay');
  await until(()=>page.locator('#original').evaluate(e=>!e.seeking&&e.currentTime>.4&&e.currentTime<.65),'optical navigation moves the actual video');
  assert.equal((await api(`/api/native-view/recordings/${signedId}/zeros`)).length,0);
  assert.equal((await api(signedReviews)).results[0].revision,0);
  assert.equal(await page.locator('#manual-save').isDisabled(),true);
  await page.unroute('**'+signedReviews);
  pass('matched photocell moves video before any origin is saved, with immediate feedback and no heartbeat cancellation or invented score');
  await page.locator('#original-position').evaluate(e=>{e.value='.8';e.dispatchEvent(new Event('input'));});
  await until(()=>page.locator('#original').evaluate(e=>!e.seeking&&e.currentTime>.75),'late zero test frame');
  await page.locator('#set-video-zero').click();
  await until(()=>page.locator('#manual-save').isEnabled(),'late origin saved');
  const lateZero=(await api(`/api/native-view/recordings/${signedId}/zeros`)).at(-1);
  await page.locator('#photocell-frame').click();
  await until(()=>page.locator('#runner-status').innerText().then(t=>t.includes('开始画面之前')),'optical navigation can go before the chosen origin');
  await until(()=>page.locator('#original-position').inputValue().then(t=>Number(t)<0),'timeline also follows pre-zero optical location');
  assert.equal(await page.locator('#manual-save').isDisabled(),true);
  assert.deepEqual((await api(`/api/native-view/recordings/${signedId}/zeros`)).at(-1),lateZero);
  await page.locator('#original-position').evaluate((e,base)=>{e.value=String(-base/1e6);e.dispatchEvent(new Event('input'));},lateZero.framePtsUs);
  await until(()=>page.locator('#original').evaluate(e=>!e.seeking&&e.currentTime<.1),'restore first frame after optical navigation');
  pass('optical location before zero moves both picture and timeline without changing zero or permitting an invalid score');
  await page.locator('#set-video-zero').click();
  await until(()=>page.locator('#manual-save').isEnabled(),'signed zero ready for judgment');
  const zero=(await api(`/api/native-view/recordings/${signedId}/zeros`)).at(-1);
  assert.ok(zero.proof.map.samples.length>=10);
  assert.equal(zero.syncBounds?.clockEpoch,clockEpoch);
  const {members:[first,second]}=await api(signedReviews);
  const seed=await otherJudge.request.post(base+signedReviews,{data:{
   requestId:'other-window-review',runId:first.runId,framePtsUs:zero.framePtsUs,expectedVersion:0,
   zeroId:zero.requestId,zeroVersion:zero.version,note:'previous judgment',imageBase64:jpeg
  }});
  assert.ok(seed.ok(),await seed.text());
  const priorReview=await seed.json();
  await until(()=>page.locator(`#adoption-review option[value="${priorReview.requestId}"]`).count(),'previous review refreshed');
  await page.locator('#original-fullscreen').click();
  await until(()=>page.evaluate(()=>document.fullscreenElement?.id==='replay-player'),'one-key fullscreen');
  await mode.click();
  await page.locator('#next-frame').click();
  try{await until(()=>oneKey.isEnabled(),'one-key target displayed for the next frame');}catch(error){
   console.log('one-key diagnostics:',JSON.stringify({title:await oneKey.getAttribute('title'),text:await oneKey.innerText(),blocker:await page.locator('#manual-blocker').innerText(),saveDisabled:await page.locator('#manual-save').isDisabled(),clock:await page.locator('#original-clock-quality').textContent(),video:await page.locator('#original').evaluate(e=>({t:e.currentTime,seeking:e.seeking,paused:e.paused,ready:e.readyState}))}));
   throw error;
  }
  const targetPts=await clockPts();
  assert.notEqual(targetPts,priorReview.framePtsUs);
  assert.match(await oneKey.innerText(),new RegExp(`17 · ${first.name} · PTS ${targetPts}μs`));
  const visibleInWindow=locator=>locator.evaluate(e=>{
   const r=e.getBoundingClientRect();
   return r.width>0&&r.height>0&&r.top>=0&&r.bottom<=innerHeight+1&&r.left>=0&&r.right<=innerWidth+1;
  });
  assert.ok(await visibleInWindow(oneKey),'one-key fits the quick-judge row at 1024×741');
  const writes=[];
  page.on('request',request=>{
   const path=new URL(request.url()).pathname;
   if(request.method()==='POST'&&[signedReviews,adoptEndpoint].includes(path))writes.push({path,...request.postDataJSON()});
  });
  const started=performance.now();
  await oneKey.click();
  await until(()=>page.locator(`#judging-roster button[data-run-id="${first.runId}"]`).getAttribute('data-state').then(s=>s==='已采用'),'signed one-key adoption');
  await until(()=>page.locator('#manual-runner').inputValue().then(value=>value===second.runId),'protected advance after both receipts');
  const elapsedMs=performance.now()-started;
  assert.ok(elapsedMs<=15000,'regular sample submits, confirms and refreshes within 15 seconds');
  assert.deepEqual(writes.map(row=>row.path),[signedReviews,adoptEndpoint]);
  assert.equal(writes[0].runId,first.runId);
  assert.equal(writes[0].framePtsUs,targetPts);
  assert.equal(writes[1].reviewId,writes[0].requestId);
  assert.notEqual(writes[1].requestId,writes[0].requestId);
  assert.match(await page.locator('#manual-status').innerText(),/v2 已保存/);
  assert.match(await page.locator('#adoption-status').innerText(),/已确认成绩.*成绩 v1/);
  for(const id of ['manual-status','adoption-status'])assert.ok(await visibleInWindow(page.locator('#'+id)),id+' is pinned');
  assert.ok(await page.locator('#video-stage').evaluate(e=>e.clientHeight/innerHeight>=.7),'fullscreen preserves 70% video height with both receipts');
  await page.screenshot({path:join(output,'one-key-adopted.png')});
  pass(`one-key saves and adopts with one judge click in ${Math.round(elapsedMs)} ms after frame selection, pins both receipts and advances after refresh`);

  await page.locator(`#judging-roster button[data-run-id="${first.runId}"]`).click();
  await page.locator('#next-frame').click();
  await until(()=>oneKey.isEnabled(),'third distinct finish-frame judgment ready');
  let competingRevision;
  await page.route(adoptRoute,async route=>{
   const original=route.request().postDataJSON();
   const response=await otherJudge.request.post(base+adoptEndpoint,{data:{...original,reviewId:priorReview.requestId,requestId:'other-window-adoption'}});
   assert.ok(response.ok(),await response.text());
   competingRevision=(await response.json()).revision;
   await route.continue();
  });
  const conflictResponse=page.waitForResponse(response=>new URL(response.url()).pathname===adoptEndpoint);
  await oneKey.click();
  assert.equal((await conflictResponse).status(),409);
  await until(()=>page.locator('#adoption-status').innerText().then(t=>t.includes('已保存，待采用')),'conflicting adoption is saved pending');
  await until(()=>page.locator('#adopt-review').isEnabled(),'two-step confirmation available after version conflict');
  assert.equal(await page.locator('#manual-runner').inputValue(),first.runId);
  assert.equal(await page.locator(`#judging-roster button[data-run-id="${first.runId}"]`).getAttribute('data-state'),'待采用');
  assert.match(await page.locator('#manual-status').innerText(),/v3 已保存/);
  for(const id of ['manual-status','adoption-status'])assert.ok(await visibleInWindow(page.locator('#'+id)),id+' is pinned after conflict');
  await page.screenshot({path:join(output,'one-key-conflict.png')});
  await page.unroute(adoptRoute);
  const conflicted=await api(signedReviews),judged=conflicted.results.find(result=>result.runId===first.runId);
  assert.equal(competingRevision,writes[3].expectedRevision+1);
  assert.equal(judged.revision,competingRevision);
  assert.equal(judged.adopted.reviewId,priorReview.requestId);
  assert.equal(conflicted.reviews.length,3);
  assert.equal(writes.length,4);
  assert.equal(judged.latestReview,writes[2].requestId);
  assert.equal(writes[3].reviewId,writes[2].requestId);
  pass('a competing adoption from a second context preserves the saved review with exactly one competing result revision and no advance');

  await page.locator('#original-fullscreen').click();
  await page.locator(`#judging-roster button[data-run-id="${second.runId}"]`).click();
  await page.evaluate(()=>window.obstacleMonitor.saveDraft());
  const saveRoute='**'+signedReviews;
  let releaseSave,interrupted;
  const holdSave=new Promise(resolve=>{releaseSave=resolve;});
  await page.route(saveRoute,async route=>{
   if(route.request().method()!=='POST'){await route.continue();return;}
   const response=await route.fetch();
   assert.ok(response.ok(),await response.text());
   interrupted=await response.json();
   await holdSave;
   await route.fulfill({response}).catch(()=>{}); // The old page has gone away.
  });
  try{
   await oneKey.click();
   await until(()=>interrupted,'server saved before the browser saw its receipt');
   await page.reload();
   await until(()=>page.locator('#adoption-status').innerText().then(t=>t.includes('已保存，待采用')),'reload recovers saved review from server');
  }finally{releaseSave();}
  assert.equal(await mode.getAttribute('aria-pressed'),'true');
  assert.match(await page.locator('#manual-status').innerText(),new RegExp(`017 .*PTS ${interrupted.framePtsUs}μs`));
  assert.equal(await page.locator('#manual-runner').inputValue(),second.runId);
  await until(()=>page.locator('#adoption-review').inputValue().then(id=>id===interrupted.requestId),'exact saved review available for manual confirmation');
  assert.equal(await page.locator(`#judging-roster button[data-run-id="${second.runId}"]`).getAttribute('data-state'),'待采用');
  assert.equal(writes.length,5);
  assert.equal((await api(signedReviews)).results.find(result=>result.runId===second.runId).revision,0);
  await page.unroute(saveRoute);await otherJudge.close();
  assert.deepEqual(pageErrors,[]);assert.deepEqual(unexpectedConsole,[]);
  pass('reload after server save recovers the exact review and mode without issuing an adopt request');
  await page.route(adoptRoute,route=>route.fulfill({status:409,json:{error:'fixture manual adoption conflict'}}));
  await page.locator('#adopt-review').click();
  await page.locator('#retry-adoption').waitFor();
  await page.unroute(adoptRoute);
  await page.reload();
  await page.locator('#retry-adoption').waitFor();
  await page.locator('#archive-adoption').click();
  await until(()=>page.locator('#adoption-status').innerText().then(text=>text.includes('原记录已保留')),'manual conflict remains durable across reload');

  await command('closeForReview',{heatId:heat.id});
  const finalized=await api(signedReviews);
  const deletion=`/api/native-view/heats/${heat.id}/delete`;
  // Soft delete stays available after closure (original workflow): the
  // adopted result is retained and restorable, so no revoke is needed first.
  const beforeRemoval=finalized;
  await api(deletion,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({expectedVersion:beforeRemoval.heatVersion})});
  await until(()=>page.locator('#runner-status').innerText().then(text=>text.includes('本组已删除')),'open judging roster becomes read-only after group deletion');
  assert.equal(await page.locator('#manual-runner option').count(),0);
  assert.equal(await page.locator('#manual-save').isEnabled(),false);
  assert.equal(await page.locator('#adopt-review').isEnabled(),false);
  assert.equal(await page.locator('#original').evaluate(video=>video.videoWidth>0),true);
  assert.equal((await api('/api/native-view/recordings')).some(row=>row.recordingId===signedId),false);
  await page.screenshot({path:join(output,'deleted-group-readonly.png')});
  const managed=(await api('/api/native-view/heat-management')).find(row=>row.id===heat.id);
  await api(`/api/native-view/heats/${heat.id}/restore`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({expectedVersion:managed.version,name:'99'})});
  await until(()=>page.locator('#manual-runner option').count().then(count=>count===2),'restoring the group restores judging choices');
  const afterRestore=await api(signedReviews);
  assert.deepEqual(afterRestore.reviews,beforeRemoval.reviews);
  assert.deepEqual(afterRestore.results.map(row=>[row.runId,row.revision,row.elapsedUs]),beforeRemoval.results.map(row=>[row.runId,row.revision,row.elapsedUs]));
  assert.deepEqual(pageErrors,[]);assert.deepEqual(unexpectedConsole,[]);
  pass('delete disables an already open judging workspace and hides its library entries; restore retains the original video, reviews and results');


 }finally{clearInterval(timer);}
 writeFileSync(join(output,'native-monitor-results.json'),JSON.stringify({checks,syntheticFixture:true,physicalPhoneValidated:false},null,2));
}finally{await browser?.close();host.stdin.write(JSON.stringify({id:'stop',type:'shutdown'})+'\n');host.kill();}
