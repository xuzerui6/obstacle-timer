import {freePortPair} from './test-host-port.mjs';
import {chromium} from 'playwright';
import {spawn} from 'node:child_process';
import {mkdtempSync,existsSync,readFileSync,mkdirSync,writeFileSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {fileURLToPath} from 'node:url';
import assert from 'node:assert/strict';
const root=fileURLToPath(new URL('../../../',import.meta.url)),data=mkdtempSync(join(tmpdir(),'native-monitor-')),port=await freePortPair();
const dotnet=process.env.DOTNET_PATH??(existsSync(join(root,'.tools/dotnet/dotnet.exe'))?join(root,'.tools/dotnet/dotnet.exe'):'dotnet');
const host=spawn(dotnet,[join(root,'src/ObstacleTimer.Desktop/bin/Release/net10.0-windows/ObstacleTimer.dll'),'--headless','--simulate','--data',data,'--port',String(port)],{stdio:['pipe','pipe','pipe'],windowsHide:true});host.stderr.on('data',x=>process.stderr.write(x));
host.stdout.resume()
let browser
try {
 const base='http://127.0.0.1:'+port
 for(let n=0;n<200&&!existsSync(join(data,'headless-pair.json'));n++){
  if(host.exitCode!==null)throw Error('host exited')
  await new Promise(r=>setTimeout(r,100))
 }
 const pair=JSON.parse(readFileSync(join(data,'headless-pair.json'),'utf8'))
 const response=await fetch(base+'/api/pair',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({secret:pair.secret,deviceId:'rtc-fixture'})})
 assert.ok(response.ok)
 const {token}=await response.json()
 browser=await chromium.launch({channel:process.env.BROWSER_CHANNEL||'chrome',headless:true})
 const ctx=await browser.newContext({ignoreHTTPSErrors:true})
 const page=await ctx.newPage(),sender=await ctx.newPage(),errors=[]
 for(const p of [page,sender])p.on('pageerror',e=>errors.push(e.message))
 await page.goto(base+'/phone/desktop.html')
 await sender.goto(base+'/api/health')
 await sender.evaluate(({port,token})=>{
  const canvas=document.createElement('canvas')
  canvas.width=1280;canvas.height=720
  const c=canvas.getContext('2d')
  let n=0
  setInterval(()=>{c.fillStyle='hsl('+(n++%360)+' 80% 50%)';c.fillRect(0,0,1280,720)},34)
  const stream=canvas.captureStream(30)
  if(stream.getVideoTracks()[0].getSettings().width!==1280)throw Error("expected 720p source")
  window.calls=0
  window.dial=()=>{
   const ws=window.signal=new WebSocket('wss://127.0.0.1:'+(port+1)+'/api/ws?access_token='+token)
   let pc,viewerId,generation,early=[]
   ws.onclose=()=>pc?.close()
   ws.onmessage=async e=>{
    const {type,data}=JSON.parse(e.data)
    if(type!=='previewSignal')return
    const send=msg=>ws.send(JSON.stringify({type, data:{viewerId,generation,...msg}}))
    if(data.kind==='watch'){
     pc?.close()
     viewerId=data.viewerId;generation=String(++window.calls);early=[]
     const current=window.pc=pc=new RTCPeerConnection({iceServers:[]})
     pc.addTrack(stream.getVideoTracks()[0],stream)
     pc.onicecandidate=e=>{if(e.candidate&&pc===current)send({kind:'candidate',candidate:e.candidate.toJSON()})}
     const offer=await pc.createOffer()
     await pc.setLocalDescription(offer)
     send({kind:'offer',description:offer})
    }else if(data.viewerId===viewerId){
     if(data.kind==='stop'){pc?.close();return}
     if(generation!==data.generation)return
     if(data.kind==='answer'){
      await pc.setRemoteDescription(data.description)
      for(const c of early)await pc.addIceCandidate(c)
      send({kind:'capture',transport:'webrtc',target:30,finishLine:0.63})
     }else if(data.kind==='candidate'){
      if(pc.remoteDescription)await pc.addIceCandidate(data.candidate)
      else early.push(data.candidate)
     }
    }
   }
  }
  window.dial()
 },{port,token})
 async function frames(label){
  await page.waitForFunction(()=>{
   const v=document.querySelector('#preview')
   return v.srcObject?.active&&v.videoWidth>0&&Math.abs(v.videoWidth/v.videoHeight-16/9)<0.03&&!v.hidden&&v.currentTime>0.3&&document.querySelector('#status').textContent==='实时画面已连接'
  },null,{timeout:20000})
  console.log('PASS '+label)
 }
 await frames('camera after viewer, 720p source WebRTC before recording')
 const side=await page.evaluate(()=>{
  const desk=window.obstacleMonitor
  desk.setDesk(true)
  desk.setRoster({heat:'demo',members:[{Identity:'#1 测试',Detail:'待判',Ink:'#dc3741'}],totals:[]})
  return document.querySelector('#desk-list').getBoundingClientRect().left
 })
 assert.ok(side>0)
 assert.equal(await page.locator('#desk-list strong').last().textContent(),'#1 测试')
 await page.evaluate(()=>window.obstacleMonitor.setPreviewPaused(true))
 await page.waitForFunction(()=>!document.querySelector('#preview').srcObject)
 await page.evaluate(()=>window.obstacleMonitor.setPreviewPaused(false))
 await frames('resume after paused monitoring')
 await page.evaluate(()=>window.obstacleMonitor.setMode('review'))
 await page.waitForFunction(()=>!document.querySelector('#preview').srcObject)
 const review=await page.evaluate(()=>({
  left:document.querySelector('.judging-roster').getBoundingClientRect().left,
  top:window.scrollY, frame:window.obstacleMonitor.frame('different')
 }))
 assert.ok(Math.abs(side-review.left)<3,JSON.stringify({side,review}))
 assert.equal(review.top,0)
 assert.equal(review.frame,null)
 console.log('PASS same roster column, stable viewport and guarded screenshot')
 await page.evaluate(()=>window.obstacleMonitor.setMode('live'))
 await frames('resume after review')
 await sender.evaluate(()=>window.signal.close())
 await page.waitForFunction(()=>!document.querySelector('#preview').srcObject,null,{timeout:20000})
 await sender.evaluate(()=>window.dial())
 await frames('automatic recovery after phone reconnect')
 assert.equal((await (await fetch(base+'/api/native-view/capture-states')).json()).length,0)
 assert.deepEqual(errors,[])
 console.log('PASS no recordings created')
}finally{await browser?.close();host.stdin.write(JSON.stringify({id:'stop',type:'shutdown'})+'\n');host.kill()}
