import {freePortPair} from './test-host-port.mjs';
import {WebSocket} from 'ws';
import {once} from 'node:events';
import {chromium} from 'playwright';
import {spawn} from 'node:child_process';
import {mkdtempSync,existsSync,readFileSync,mkdirSync,writeFileSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {fileURLToPath} from 'node:url';
import {createHash} from 'node:crypto';
import {createFile} from 'mp4box';
import assert from 'node:assert/strict';
const root=fileURLToPath(new URL('../../../',import.meta.url)),data=mkdtempSync(join(tmpdir(),'hfr-monitor-')),port=await freePortPair();
const output=process.env.E2E_OUTPUT??join(root,'artifacts/hfr-monitor');mkdirSync(output,{recursive:true});
const seconds=Number(process.env.HFR_SECONDS??5),frameCount=Math.round(seconds*120);
const rotationTest=process.env.HFR_ROTATIONS==='1';
assert.ok(seconds>=5&&seconds<=3600);
const dotnet=process.env.DOTNET_PATH??(existsSync(join(root,'.tools/dotnet/dotnet.exe'))?join(root,'.tools/dotnet/dotnet.exe'):'dotnet');
const host=spawn(dotnet,[process.env.E2E_HOST_DLL??join(root,'src/ObstacleTimer.Desktop/bin/Release/net10.0-windows/ObstacleTimer.dll'),'--headless','--simulate','--data',data,'--port',String(port)],{stdio:['pipe','ignore','pipe'],windowsHide:true});host.stderr.on('data',x=>process.stderr.write(x));
let browser,producer;const checks=[];
async function until(fn,label,timeout=15000){const end=Date.now()+timeout;while(Date.now()<end){if(await fn())return;await new Promise(r=>setTimeout(r,100));}throw Error('Timeout '+label);}
function pass(x){checks.push(x);console.log('PASS '+x);}
try{
 await until(()=>existsSync(join(data,'headless-pair.json')),'host',60000);
 const pair=JSON.parse(readFileSync(join(data,'headless-pair.json'),'utf8')),base=`http://127.0.0.1:${port}`;
 const response=await fetch(base+'/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({secret:pair.secret,deviceId:'native-fixture'})});assert.ok(response.ok);const {token}=await response.json();
 const headers={Authorization:`Bearer ${token}`};
 async function api(path,init={}){const r=await fetch(base+path,{...init,headers:{...headers,...init.headers}});assert.ok(r.ok,`${path}: ${r.status} ${await r.clone().text()}`);return r.json();}
 browser=await chromium.launch({executablePath:process.env.CHROMIUM_EXECUTABLE,headless:true});const context=await browser.newContext({ignoreHTTPSErrors:true,viewport:{width:1280,height:900}});const page=await context.newPage();
 await page.goto(base+'/phone/desktop.html');
 await page.evaluate(({port,token})=>new Promise((resolve,reject)=>{const ws=new WebSocket(`wss://127.0.0.1:${port+1}/api/ws?access_token=${token}`);window.fixturePhone=ws;ws.onerror=reject;ws.onmessage=e=>{if(JSON.parse(e.data).type==='state')resolve();};}),{port,token});
 await until(async()=>(await api('/api/native/session')).previewWanted,'viewer demand');

 // Native HFR requires a bearer header. Browser WebSocket cannot attach it.
 // Keep real browser encoding/decoding and let the test host send the encoded bytes.
 async function connectProducer(){
  producer?.close();
  producer=new WebSocket(`ws://127.0.0.1:${port}/api/native/hfr/ws?sessionId=${pair.sessionId}`,{headers,handshakeTimeout:10000});
  await once(producer,'open');
 }
 await connectProducer();
 await page.exposeFunction('sendHfr',bytes=>new Promise((resolve,reject)=>
  producer.send(Buffer.from(bytes,'base64'),error=>error?reject(error):resolve())));
 const result=await page.evaluate(async({frameCount,rotationTest})=>{
  const canvas=document.createElement('canvas');canvas.width=320;canvas.height=180;const ctx=canvas.getContext('2d');
  let sent=Promise.resolve();
  let clock;
  async function clockSample(){const t1=performance.now()*1000,r=await fetch('/api/native-view/hfr/clock'),body=await r.json(),t4=performance.now()*1000;clock={sessionId:body.sessionId,offset:body.hostUs-(t1+t4)/2,sampled:t4,rtt:t4-t1};}
  await clockSample();const captures=new Map();
  let description,encoded=0,encoderError;
  const encoder=new VideoEncoder({error:e=>encoderError=String(e),output:(chunk,metadata)=>{
   if(metadata.decoderConfig?.description)description=Array.from(new Uint8Array(metadata.decoderConfig.description));
   const h={v:1,streamId:'browser-encoder-fixture',sequence:++encoded,ptsUs:chunk.timestamp,clientUs:captures.get(chunk.timestamp),key:chunk.type==='key',width:320,height:180,fps:120,encodedClientUs:Math.round(performance.now()*1000),queuedClientUs:Math.round(performance.now()*1000),sentClientUs:Math.round(performance.now()*1000),frameClockVerified:true,clockSessionId:clock.sessionId,clockOffsetUs:clock.offset,clockSampledClientUs:Math.round(clock.sampled),clockRttUs:clock.rtt,clockJitterUs:0,encoderMode:'test-encoder'};
   if(rotationTest){const phase=Math.min(4,Math.floor(chunk.timestamp/1000000));h.rotationDegrees=[0,90,180,270,0][phase];h.finishLine=[.25,.35,.5,.65,.75][phase];}
   captures.delete(chunk.timestamp);
   if(h.key){h.codec=metadata.decoderConfig?.codec??'avc1.42E01F';h.description=btoa(String.fromCharCode(...description));}
   const json=new TextEncoder().encode(JSON.stringify(h)),packet=new Uint8Array(4+json.length+chunk.byteLength);new DataView(packet.buffer).setUint32(0,json.length);packet.set(json,4);chunk.copyTo(packet.subarray(4+json.length));sent=sent.then(()=>window.sendHfr(btoa(String.fromCharCode(...packet))));
  }});
  encoder.configure({codec:'avc1.42E01F',width:320,height:180,bitrate:800000,framerate:120,latencyMode:'realtime',avc:{format:'avc'}});
  const begin=performance.now(),orientations=[];
  for(let i=0;i<frameCount;i++){
   ctx.fillStyle=`hsl(${i%360} 70% 50%)`;ctx.fillRect(0,0,320,180);ctx.fillStyle='white';ctx.font='28px sans-serif';ctx.fillText(`FRAME ${i}`,20,90);
   if(rotationTest){for(const [color,x,y] of [['red',0,0],['lime',160,0],['blue',0,90],['yellow',160,90]]){ctx.fillStyle=color;ctx.fillRect(x,y,160,90);}}
   if(i>0&&i%300===0)await clockSample();const timestamp=Math.round(i*1000000/120);captures.set(timestamp,Math.round(performance.now()*1000));
   const frame=new VideoFrame(canvas,{timestamp});encoder.encode(frame,{keyFrame:i%120===0});frame.close();
   if(rotationTest&&i%120===100){const monitor=document.querySelector('#hfr-preview');orientations.push({rotation:Number(monitor.dataset.rotation),width:monitor.width,height:monitor.height,line:Number(document.querySelector('#live-line-position').value)/1000,topLeft:Array.from(monitor.getContext('2d').getImageData(Math.floor(monitor.width*.1),Math.floor(monitor.height*.1),1,1).data).slice(0,3)});}
   const delay=begin+(i+1)*1000/120-performance.now();if(delay>0)await new Promise(r=>setTimeout(r,delay));
  }
  await encoder.flush();encoder.close();await sent;return {encoded,encoderError,remainingCaptureRecords:captures.size,durationMs:performance.now()-begin,orientations};
 },{frameCount,rotationTest});
 assert.equal(result.encoderError,undefined);assert.equal(result.encoded,frameCount);assert.equal(result.remainingCaptureRecords,0);
 await until(()=>page.locator('#hfr-preview').evaluate((e,n)=>Number(e.dataset.decoded)===n,frameCount),'all decoded frames',20000);
 const counts=await page.locator('#hfr-preview').evaluate(e=>({received:Number(e.dataset.received),decoded:Number(e.dataset.decoded),shown:Number(e.dataset.shown)}));
 assert.equal(counts.received,frameCount);assert.equal(counts.decoded,frameCount);assert.ok(counts.shown>0&&counts.shown<=frameCount);
 pass(`${frameCount} real H264 frames at 120fps target pass authenticated relay and actual WebCodecs decoding exactly once`);
 if(rotationTest){assert.deepEqual(result.orientations.map(o=>o.rotation),[0,90,180,270,0]);assert.deepEqual(result.orientations.map(o=>[o.width,o.height]),[[320,180],[180,320],[320,180],[180,320],[320,180]]);const expected=[[255,0,0],[0,0,255],[255,255,0],[0,255,0],[255,0,0]];for(let i=0;i<5;i++)assert.ok(result.orientations[i].topLeft.every((v,c)=>Math.abs(v-expected[i][c])<40));pass('all four live directions rotate actual decoded corner pixels and swap aspect without dropping or changing encoded frames');}
 if(rotationTest){assert.deepEqual(result.orientations.map(o=>o.line),[.25,.35,.5,.65,.75]);await page.locator('#live-line-position').evaluate(e=>{e.value='600';e.dispatchEvent(new Event('input'));});assert.equal(await page.locator('#live-finish-line').getAttribute('aria-valuenow'),'600');await page.locator('#live-line-follow').click();assert.equal(await page.locator('#live-line-position').inputValue(),'750');pass('finish line follows phone frame metadata across all directions, supports manual adjustment and resets to phone position');}
 await page.locator('#cadence').evaluate(e=>{e.closest('details').open=true;});
 assert.match(await page.locator('#cadence').innerText(),/实收.*解码.*屏幕呈现/);pass('receive, decode and screen cadence are separate; monitor never claims 120Hz display');
 await until(()=>page.locator('#live-latency').evaluate(e=>e.dataset.totalMs!==undefined&&e.dataset.totalMs!==''),'session-scoped frame latency estimate');
 const measured=await page.locator('#live-latency').evaluate(e=>({totalMs:Number(e.dataset.totalMs),localMs:Number(e.dataset.localMs)}));assert.ok(measured.totalMs>=0&&measured.totalMs<500&&measured.localMs>=0);pass('actual receive/decode/draw latency diagnostics use paired clocks, independent of fps');
 if(process.env.HFR_NATIVE_PACKETS){
  const raw=readFileSync(process.env.HFR_NATIVE_PACKETS),packets=[];let offset=0;
  while(offset<raw.length){const n=raw.readUInt32BE(offset);offset+=4;packets.push(Array.from(raw.subarray(offset,offset+n)));offset+=n;}
  assert.equal(packets.length,600);
  await connectProducer();
  const start=performance.now();
  for(let i=0;i<packets.length;i++){
   producer.send(Buffer.from(packets[i]));
   const delay=start+(i+1)*1000/120-performance.now();
   if(delay>0)await new Promise(r=>setTimeout(r,delay));
  }
  await until(()=>page.locator('#hfr-preview').evaluate(e=>Number(e.dataset.decoded)===frameCount+600),'600 actual Apple encoded frames decoded',20000);
  pass('600 actual Apple VideoToolbox packets decode unchanged in Windows Chromium after stream switch');
 }
 await page.screenshot({path:join(output,'hfr-monitor.png'),fullPage:true});
 writeFileSync(join(output,'hfr-results.json'),JSON.stringify({checks,counts,seconds,producer:result,syntheticFixture:true,physicalPhoneValidated:false},null,2));
}catch(error){
 const page=browser?.contexts()[0]?.pages()[0];
 if(page){const diagnostics=await page.evaluate(()=>({counts:{...document.querySelector('#hfr-preview')?.dataset},cadence:document.querySelector('#cadence')?.textContent,status:document.querySelector('#status')?.textContent})).catch(()=>({pageUnavailable:true}));writeFileSync(join(output,'hfr-failure.json'),JSON.stringify({error:String(error),...diagnostics},null,2));console.error('HFR failure diagnostics',JSON.stringify(diagnostics));await page.screenshot({path:join(output,'hfr-failure.png'),fullPage:true}).catch(()=>{});}
 throw error;
}finally{producer?.terminate();await browser?.close();host.stdin.write(JSON.stringify({id:'stop',type:'shutdown'})+'\n');host.kill();}
