import {freePortPair} from './test-host-port.mjs';
// A 10-minute, 72,000-sample MP4 made by repeating a real encoded 120-frame GOP.
// Synthetic pixels/timestamps: positioning and performance only, never timing accuracy.
import {chromium} from 'playwright';
import {createFile} from 'mp4box';
import {spawn} from 'node:child_process';
import {mkdtempSync,existsSync,readFileSync,mkdirSync,writeFileSync} from 'node:fs';
import {tmpdir} from 'node:os';import {join} from 'node:path';import {fileURLToPath} from 'node:url';
import {createHash} from 'node:crypto';import assert from 'node:assert/strict';
const root=fileURLToPath(new URL('../../../',import.meta.url)),data=mkdtempSync(join(tmpdir(),'long-original-')),port=await freePortPair();
const output=process.env.E2E_OUTPUT??join(root,'artifacts/long-original');mkdirSync(output,{recursive:true});
const dotnet=process.env.DOTNET_PATH??(existsSync(join(root,'.tools/dotnet/dotnet.exe'))?join(root,'.tools/dotnet/dotnet.exe'):'dotnet');
const host=spawn(dotnet,[join(root,'src/ObstacleTimer.Desktop/bin/Release/net10.0-windows/ObstacleTimer.dll'),'--headless','--simulate','--data',data,'--port',String(port)],{stdio:['pipe','ignore','pipe'],windowsHide:true});
host.stderr.on('data',x=>process.stderr.write(x));let browser;
async function until(fn,label,ms=30000){const end=Date.now()+ms;while(Date.now()<end){if(await fn())return;await new Promise(r=>setTimeout(r,50));}throw Error('Timeout '+label);}
try{
 await until(()=>existsSync(join(data,'headless-pair.json')),'host');const pair=JSON.parse(readFileSync(join(data,'headless-pair.json'))),base=`http://127.0.0.1:${port}`;
 const paired=await fetch(base+'/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({secret:pair.secret,deviceId:'long-fixture'})});assert.ok(paired.ok);const {token}=await paired.json();
 const api=async(path,init={})=>{const r=await fetch(base+path,{...init,headers:{Authorization:`Bearer ${token}`,...init.headers}});assert.ok(r.ok,await r.clone().text());return r.json();};
 browser=await chromium.launch({executablePath:process.env.CHROMIUM_EXECUTABLE,headless:true});const page=await browser.newPage();await page.goto(base+'/phone/desktop.html');
 const encoded=await page.evaluate(async()=>{
  const c=document.createElement('canvas');c.width=160;c.height=90;const ctx=c.getContext('2d'),samples=[];let description;
  const encoder=new VideoEncoder({error:e=>{throw e;},output:(chunk,meta)=>{if(meta.decoderConfig?.description)description=Array.from(new Uint8Array(meta.decoderConfig.description));const b=new Uint8Array(chunk.byteLength);chunk.copyTo(b);samples.push({bytes:Array.from(b),key:chunk.type==='key'});}});
  encoder.configure({codec:'avc1.42E01F',width:160,height:90,bitrate:100000,framerate:120,latencyMode:'realtime',avc:{format:'avc'}});
  for(let i=0;i<120;i++){ctx.fillStyle=`hsl(${i*3} 70% 50%)`;ctx.fillRect(0,0,160,90);ctx.fillStyle='white';ctx.fillText(String(i),50,45);const f=new VideoFrame(c,{timestamp:Math.round(i*1e6/120)});encoder.encode(f,{keyFrame:i===0});f.close();}await encoder.flush();encoder.close();return {description,samples};
 });assert.equal(encoded.samples.length,120);
 const file=createFile(),id=file.addTrack({type:'avc1',width:160,height:90,timescale:120,duration:72000,media_duration:72000,avcDecoderConfigRecord:Uint8Array.from(encoded.description).buffer});
 const pts=Array.from({length:72000},(_,i)=>Math.round(i*1e6/120));
 for(let i=0;i<72000;i++){const sample=encoded.samples[i%120];file.addSample(id,Uint8Array.from(sample.bytes),{duration:1,dts:i,cts:i,is_sync:sample.key});}
 const video=Buffer.from(file.getBuffer().buffer);assert.ok(video.length>100000);writeFileSync(join(output,'ten-minute-120fps-synthetic.mp4'),video);
 await api('/api/native/recordings',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({recordingId:'long-original',deviceId:'long-fixture',sessionId:pair.sessionId,heatId:null,createdUtc:new Date().toISOString()})});
 for(const [kind,value] of [['video',video],['frames',Buffer.from(JSON.stringify({cameraMappingVerified:true,framePtsUs:pts,frameClientUs:pts.map(p=>1e6+p)}))],['alignment',Buffer.from('{}')]]){
  const sha=createHash('sha256').update(value).digest('hex');for(let offset=0;offset<value.length;offset+=1048576)await api(`/api/native/recordings/long-original/${kind}?offset=${offset}&length=${value.length}&sha256=${sha}`,{method:'POST',body:value.subarray(offset,offset+1048576)});
 }
 await page.getByRole('button',{name:'回放录像'}).click();await until(()=>page.locator('#original').evaluate(e=>e.readyState>=2),'MP4 ready');
 await page.locator('#one-key-toggle').click(); // exercise manual basis on a long recording
 await until(()=>page.locator('#set-video-zero').isEnabled(),'72k index ready');await page.locator('#set-video-zero').click();await until(()=>page.locator('#video-zero-status').innerText().then(t=>t.includes('第1次')),'pending zero saved');
 const durations=[];
 for(let i=0;i<30;i++){
  const target=((i*227)%599)+.125,begin=performance.now();
  await page.locator('#original-position').evaluate((e,value)=>{e.value=String(value);e.dispatchEvent(new Event('input'));},target);
  await until(()=>page.locator('#original').evaluate((e,t)=>!e.seeking&&Math.abs(e.currentTime-t)<.02,target),'random position');
  await until(()=>page.locator('#original-clock-quality').textContent().then(t=>!t.includes('正在定位')),'position clock');durations.push(performance.now()-begin);
 }
 const sorted=[...durations].sort((a,b)=>a-b),report={samples:72000,durationSeconds:600,fps:120,originalBytes:video.length,seeks:durations.length,p50Ms:sorted[15],p95Ms:sorted[28],maxMs:sorted.at(-1),syntheticFixture:true,physicalPhoneValidated:false};
 assert.ok(report.p95Ms<2000,'P95 random seek must stay below 2 seconds on this test host');
 writeFileSync(join(output,'long-original-results.json'),JSON.stringify(report,null,2));await page.screenshot({path:join(output,'long-original.png'),fullPage:true});console.log(JSON.stringify(report));
}finally{await browser?.close();host.stdin.write('{"id":"stop","type":"shutdown"}\n');host.kill();}
