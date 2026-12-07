import {APP_VERSION} from './protocol';
import {manualBlockReason,selectedNativePts,saveManual} from './manual-save.mjs';
import {keepManual,acknowledgeManual,pendingManualFor} from './manual-review-outbox.mjs';
import {startHighFrameRate} from './high-frame-rate.mjs';
import './desktop-preview.css';
import {deviceTimeText} from './native-playback-time.mjs';
import {videoZeroTime} from './video-zero-time.mjs';
document.querySelector('#monitor-version')!.textContent='v'+APP_VERSION;
const review=document.querySelector<HTMLElement>('#original-review')!,position=document.querySelector<HTMLInputElement>('#original-position')!,originalClock=document.querySelector('#original-clock')!,clockQuality=document.querySelector('#original-clock-quality')!;
const manualRunner=document.querySelector<HTMLSelectElement>('#manual-runner')!,manualSave=document.querySelector<HTMLButtonElement>('#manual-save')!,manualNote=document.querySelector<HTMLInputElement>('#manual-note')!,manualStatus=document.querySelector('#manual-status')!,manualHistory=document.querySelector('#manual-history')!;
let timingIssue='',timing:any,originalVersion=0,frameCallback:number|undefined,recordingId='',displayedSeconds:number|undefined,manualRows:any[]=[],savingManual=false,pendingManual:any;
let manualBlocked='',retryingManual=false;
const zeroButton=document.querySelector<HTMLButtonElement>('#set-video-zero')!,zeroStatus=document.querySelector('#video-zero-status')!,zeroHistory=document.querySelector('#video-zero-history')!,relativeClock=document.querySelector('#video-relative-time')!;
let videoZero:any,zeroRows:any[]=[],zeroBusy=false,zeroLoading=false,zeroIssue='',pendingZero:any,seekZeroOnOpen=false;
function restoreZeroPosition(){if(!seekZeroOnOpen||!videoZero||original.readyState<1)return;seekZeroOnOpen=false;if(original.currentTime===0&&videoZero.framePtsUs>0)original.currentTime=videoZero.framePtsUs/1e6;}
function frameBlock(saving=false){return manualBlockReason({recordingId,runner:'zero',seconds:displayedSeconds,seeking:original.seeking,paused:original.paused,ready:original.readyState>=2,width:original.videoWidth,height:original.videoHeight,pts:timing?.frames?.framePtsUs,saving});}
function updateManualButton(){
 manualBlocked=manualBlockReason({recordingId,runner:manualRunner.value,seconds:displayedSeconds,seeking:original.seeking,paused:original.paused,ready:original.readyState>=2,width:original.videoWidth,height:original.videoHeight,pts:timing?.frames?.framePtsUs,saving:savingManual});
 if(!manualBlocked){if(zeroBusy||zeroLoading)manualBlocked='正在读取或保存片段基准，请稍候';else if(!videoZero)manualBlocked='请先暂停选定画面，设为片段0秒并载入电计时间';else if(selectedNativePts(timing?.frames?.framePtsUs,displayedSeconds!)<videoZero.framePtsUs)manualBlocked='所选帧在片段0秒之前，请重新选择片段基准';}
 manualSave.disabled=savingManual||zeroBusy||!retryingManual&&!!manualBlocked;document.querySelector('#manual-blocker')!.textContent=manualBlocked;manualSave.title=manualBlocked;manualSave.textContent=savingManual?"保存中…":pendingManual?"重试上次判读":"保存人工判读";
 const blocked=frameBlock(zeroBusy||savingManual);zeroButton.disabled=zeroLoading||!!blocked;zeroButton.title=blocked||zeroIssue;
}
function showZero(){
 zeroStatus.textContent=zeroBusy?'正在保存当前帧的历史电计基准…':zeroLoading?'正在读取片段基准…':zeroIssue||(!videoZero?'尚未设置片段0秒。请暂停选择基准帧，再点击下方按钮。':`基准 v${videoZero.version} · 原片 PTS ${videoZero.framePtsUs}μs → 片段 0.000秒 · T₀ ${deviceTimeText(videoZero.deviceUs)}${videoZero.deviceUs==null?' · 电计基准待核验：'+videoZero.reason:' · 历史基准已固定，非回放时当前电计时间'}`);
 zeroHistory.textContent=zeroRows.length>1?`保留 ${zeroRows.length} 个基准版本；更改基准仅用于之后的新判读，旧判读保留原基准。`:'';
}
async function loadZeros(id:string,version:number){
 zeroLoading=true;showZero();updateManualButton();
 try{const rows=await responseJson(await fetch(`/api/native-view/recordings/${id}/zeros`,{cache:'no-store',signal:AbortSignal.timeout(10000)}));if(version!==originalVersion)return;
  zeroRows=rows;videoZero=rows.at(-1);zeroIssue='';restoreZeroPosition();
 }catch(error){if(version===originalVersion)zeroIssue=`片段基准读取失败：${(error as Error).message}；请重新读取时间记录`;}
 finally{if(version===originalVersion){zeroLoading=false;showZero();showOriginalTime(displayedSeconds??0);updateManualButton();}}
}
zeroButton.addEventListener('click',async()=>{
 if(frameBlock(zeroBusy||savingManual)||zeroLoading)return;
 const id=recordingId,version=originalVersion,pts=selectedNativePts(timing?.frames?.framePtsUs,displayedSeconds!);
 if(!pendingZero||pendingZero.framePtsUs!==pts)pendingZero={requestId:crypto.randomUUID().replaceAll('-',''),framePtsUs:pts,expectedVersion:videoZero?.version??0};
 zeroBusy=true;zeroIssue='';showZero();updateManualButton();
 try{const zero=await responseJson(await fetch(`/api/native-view/recordings/${id}/zeros`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(pendingZero),signal:AbortSignal.timeout(15000)}));if(version!==originalVersion)return;
  if(!zeroRows.some(z=>z.requestId===zero.requestId))zeroRows.push(zero);videoZero=zero;pendingZero=undefined;
 }catch(error){if(version===originalVersion)zeroIssue=`片段基准保存未完成：${(error as Error).message}；可重试同一帧，原有基准与判读保留`;}
 finally{if(version===originalVersion){zeroBusy=false;showZero();showOriginalTime(displayedSeconds??0);updateManualButton();}}
});
async function responseJson(response:Response){const text=await response.text();let data:any;try{data=JSON.parse(text);}catch{}if(!response.ok)throw Error(data?.error??`保存请求失败（HTTP ${response.status}）`);if(!data)throw Error('电脑没有返回有效保存确认');return data;}

async function loadManual(id:string,preserveStatus=false){
 try{const response=await fetch(`/api/native-view/recordings/${id}/reviews`,{cache:'no-store',signal:AbortSignal.timeout(10000)});if(!response.ok)throw Error('读取人工判读失败');const data=await response.json();if(recordingId!==id)return;
  const selected=manualRunner.value;manualRunner.replaceChildren();for(const m of data.members){const option=document.createElement('option');option.value=m.runId;option.textContent=`${m.bib} · ${m.name} · ${m.status}`;manualRunner.append(option);}if([...manualRunner.options].some(o=>o.value===selected))manualRunner.value=selected;
  manualRows=data.reviews;manualHistory.replaceChildren();updateManualButton();
  const pending=await pendingManualFor(id);if(recordingId!==id)return;
  for(const row of pending){const holder=document.createElement('p'),retry=document.createElement('button'),resolve=document.createElement('button');holder.textContent=`本机待提交 · ${data.members.find((m:any)=>m.runId===row.runId)?.bib??row.runId} · PTS ${row.framePtsUs}μs `;retry.textContent='重试原请求';retry.onclick=()=>{pendingManual=row;retryingManual=true;manualSave.disabled=false;manualSave.click();};resolve.textContent='核对后按最新版本另存';resolve.onclick=()=>{const expectedVersion=Math.max(0,...manualRows.filter(r=>r.runId===row.runId).map(r=>r.version));pendingManual={...row,replacesRequestId:row.requestId,requestId:crypto.randomUUID().replaceAll('-',''),expectedVersion};retryingManual=true;manualSave.disabled=false;manualSave.click();};holder.append(retry,resolve);manualHistory.append(holder);}for(const row of [...manualRows].reverse()){const line=document.createElement('p'),member=data.members.find((m:any)=>m.runId===row.runId);line.textContent=`${member?.bib??row.runId} · 判读 v${row.version} · PTS ${row.framePtsUs}μs · Timy3 ${deviceTimeText(row.deviceUs)} · 用时 ${row.elapsedUs==null?'待核验':(row.elapsedUs/1e6).toFixed(3)+'秒'} · ${row.zeroVersion==null?'旧版逐帧映射':`固定基准 v${row.zeroVersion} · T₀ ${deviceTimeText(row.zeroDeviceUs)} · 片段 ${((row.relativeUs??0)/1e6).toFixed(6)}秒`} · ${row.reason}`;manualHistory.append(line);}
  if(!data.members.length)manualStatus.textContent='此原片未关联组次选手，保留原片供核对';updateManualButton();
 }catch(error){if(recordingId===id&&!preserveStatus)manualStatus.textContent=`${(error as Error).message}，可重新打开原片重试`;}finally{if(recordingId===id)updateManualButton();}
}
manualRunner.addEventListener('change',updateManualButton);
manualSave.addEventListener('click',async()=>{
 if(savingManual)return;
 updateManualButton();if(manualBlocked&&!retryingManual){manualStatus.textContent=manualBlocked;return;}
 const id=recordingId;savingManual=true;updateManualButton();
 try{
  const result=await saveManual({request:pendingManual,
   capture:()=>{
    const pts=selectedNativePts(timing?.frames?.framePtsUs,displayedSeconds!);
    const canvas=document.createElement('canvas');canvas.width=original.videoWidth;canvas.height=original.videoHeight;
    const context=canvas.getContext('2d');if(!context)throw Error('无法创建截图，请重新打开原片后重试');context.drawImage(original,0,0);
    const image=canvas.toDataURL('image/jpeg',.85);if(!image.startsWith('data:image/jpeg;base64,'))throw Error('当前画面未能生成有效截图');
    return {requestId:crypto.randomUUID().replaceAll('-',''),runId:manualRunner.value,framePtsUs:pts,expectedVersion:Math.max(0,...manualRows.filter(r=>r.runId===manualRunner.value).map(r=>r.version)),note:manualNote.value,imageBase64:image.split(',')[1],zeroId:videoZero.requestId,zeroVersion:videoZero.version};
   },keep:(request:any)=>keepManual(id,request),
   submit:async(request:any)=>responseJson(await fetch(`/api/native-view/recordings/${id}/reviews`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(request),signal:AbortSignal.timeout(15000)})),
   acknowledge:async(request:any)=>{await acknowledgeManual(request.requestId);if(request.replacesRequestId)await acknowledgeManual(request.replacesRequestId);},
   onStage:(text:string)=>{manualStatus.textContent=text;}
  });
  if(result.saved){pendingManual=undefined;manualStatus.textContent=`人工判读 v${result.receipt.version} 已保存 · 正式成绩未自动改变`+(result.cleanupError?'；本机队列清理未完成，重复提交不会新增版本':'');await loadManual(id,true);}
  else{pendingManual=result.request;manualStatus.textContent=`保存失败：${result.error}；${result.queued?'本次截图保留在本机队列，可重试原请求':result.request?'截图仍保留在此页面，尚未确认写入本机队列，请勿关闭页面':'未生成截图，请按提示重新选帧或重试'}`;if(result.queued)await loadManual(id,true);}
 }catch(error){manualStatus.textContent=`保存未完成：${(error as Error).message}；原片与已有判读保留`;}
 finally{savingManual=false;retryingManual=false;updateManualButton();manualStatus.scrollIntoView({block:"nearest",behavior:"smooth"});}
});
async function loadTiming(id:string,version:number){
 timingIssue='';clockQuality.textContent='正在读取原片帧索引…';
 try{const response=await fetch(`/api/native-view/recordings/${id}/timing`,{cache:'no-store',signal:AbortSignal.timeout(10000)});if(version!==originalVersion)return;
  if(!response.ok)throw Error(`帧索引读取失败（HTTP ${response.status}），可点“重新读取帧索引”`);const loaded=await response.json();
  if(version!==originalVersion)return;timing=loaded;showOriginalTime(displayedSeconds??0);updateManualButton();
 }catch(error){if(version===originalVersion){timingIssue=(error as Error).message;clockQuality.textContent=timingIssue;updateManualButton();}}
}
document.querySelector('#reload-timing')!.addEventListener('click',()=>{void loadTiming(recordingId,originalVersion);void loadZeros(recordingId,originalVersion);});
function showOriginalTime(seconds:number){
 const time=videoZeroTime(timing,videoZero,seconds);
 originalClock.textContent=`Timy3时间（估算）：${deviceTimeText(time.deviceUs)} · 本组用时：${time.elapsedUs==null?'待核验':(time.elapsedUs/1e6).toFixed(3)+'秒'}`;
 clockQuality.textContent=timingIssue||`${time.index==null?'':`帧 ${time.index+1} · PTS ${time.ptsUs}μs · `}${time.reason}`;
 const base=(videoZero?.framePtsUs??0)/1e6;position.max=String(Math.max(0,(timing?.frames?.framePtsUs?.at(-1)/1e6||original.duration||1)-base));position.value=String(Math.max(0,seconds-base));
 relativeClock.textContent=`片段时间：${time.relativeUs==null?'尚未设零':(time.relativeUs/1e6).toFixed(6)+'秒'} · 原片位置：${seconds.toFixed(6)}秒`;
}
async function openOriginal(row:any){
 if(savingManual||zeroBusy)return;const version=++originalVersion;seekZeroOnOpen=true;videoZero=undefined;zeroRows=[];zeroIssue='';pendingZero=undefined;zeroBusy=false;showZero();timing=undefined;timingIssue='';recordingId=row.recordingId;displayedSeconds=undefined;pendingManual=undefined;manualStatus.textContent='';manualRows=[];manualRunner.replaceChildren();updateManualButton();void loadManual(recordingId);void loadZeros(recordingId,version);
 if(frameCallback!=null)original.cancelVideoFrameCallback(frameCallback);
 const next=(_:number,frame:VideoFrameCallbackMetadata)=>{if(version!==originalVersion)return;displayedSeconds=frame.mediaTime;showOriginalTime(frame.mediaTime);updateManualButton();frameCallback=original.requestVideoFrameCallback(next);};
 // Register before assigning src: a paused first frame may be presented while
 // its timing JSON is still loading, with no second callback until the next seek.
 if(original.requestVideoFrameCallback)frameCallback=original.requestVideoFrameCallback(next);
 original.src=row.url;original.hidden=false;review.hidden=false;originalClock.textContent='正在读取该原片的时间记录…';
 void loadTiming(recordingId,version);original.scrollIntoView({behavior:'smooth',block:'center'});
}
const video=document.querySelector<HTMLVideoElement>('#preview')!,status=document.querySelector('#status')!,cadence=document.querySelector('#cadence')!,capture=document.querySelector('#capture')!;
const nativeImage=document.querySelector<HTMLImageElement>('#native-preview')!,original=document.querySelector<HTMLVideoElement>('#original')!,recordings=document.querySelector('#recordings')!,recordingStatus=document.querySelector('#recording-status')!;
let highFrameActive=false;
const closeHighFrameRate=startHighFrameRate({latency:document.querySelector('#live-latency'),canvas:document.querySelector('#hfr-preview'),status,cadence,onActive:(active:boolean)=>{highFrameActive=active;if(active){nativeImage.hidden=true;video.hidden=true;}}});
let nativeURL='',nativeBusy=false,nativeActive=false,lastNative=0,archiveSignature='';
async function nativeFrame(){
 if(nativeBusy||document.hidden||highFrameActive)return;nativeBusy=true;
 try{const response=await fetch('/api/native-view/preview',{cache:'no-store',signal:AbortSignal.timeout(2000)});
  if(response.status===200&&!highFrameActive){const blob=await response.blob();const url=URL.createObjectURL(blob);if(nativeURL)URL.revokeObjectURL(nativeURL);nativeURL=url;nativeImage.src=url;nativeImage.hidden=false;video.hidden=true;nativeActive=true;lastNative=performance.now();status.textContent='原生手机实时画面已连接 · 预览不参与计时';cadence.textContent='原生监看最高5fps · 优先保留120fps原片';capture.textContent='停录后完整原片自动校验同步';}
  else if(nativeActive&&performance.now()-lastNative>2000){nativeImage.hidden=true;video.hidden=false;nativeActive=false;status.textContent='原生相机已停止或画面中断；原片同步见下方';}
 }catch{/* Existing browser WebRTC preview remains usable on older hosts. */}finally{nativeBusy=false;}
}
async function refreshRecordings(){
 try{const response=await fetch('/api/native-view/recordings',{cache:'no-store',signal:AbortSignal.timeout(3000)});if(!response.ok)return;const rows=await response.json();const signature=JSON.stringify(rows);if(signature===archiveSignature)return;archiveSignature=signature;
  recordingStatus.textContent=rows.length?`已登记 ${rows.length} 段；原片与时间记录分别核验`:'尚无原生原片同步；在手机结束录像后自动上传';recordings.replaceChildren();
  for(const row of rows){const item=document.createElement('div');item.className='recording-row';const label=document.createElement('span');label.textContent=`${row.name} · ${new Date(row.createdUtc).toLocaleString()} · ${row.videoComplete?'原片已校验':'原片待补传'} · ${row.timeEvidenceComplete?'时间记录已收':'时间记录待补传'}`;item.append(label);
   if(row.videoComplete&&row.url){const button=document.createElement('button');button.textContent='回放原片';button.onclick=()=>void openOriginal(row);item.append(button);}recordings.append(item);}
 }catch{recordingStatus.textContent='原片列表暂时无法更新，正在重试';}
}
let ws:WebSocket|undefined,peer:RTCPeerConnection|undefined,viewerId='',generation='',queued:{generation:string;candidate:RTCIceCandidateInit}[]=[],last={frames:0,time:0},retry:ReturnType<typeof setTimeout>|undefined,revision=0;
function send(data:any){if(ws?.readyState===WebSocket.OPEN)ws.send(JSON.stringify(data));}
function clearPeer(){revision++;peer?.close();peer=undefined;video.srcObject=null;generation='';queued=[];last={frames:0,time:0};cadence.textContent='接收帧率：等待画面';capture.textContent='手机采集：等待相机';}
async function receive(data:any){
 if(data.kind==='hello'){viewerId=data.viewerId;send({kind:'watch'});return;}
 if(data.kind==='status'){if(!nativeActive){status.textContent=data.status;if(data.closed)clearPeer();}return;}
 if(data.viewerId!==viewerId)return;
 if(data.kind==='offer'){
  // Keep candidates that arrived before the offer, but never from another generation.
  const early=queued.filter(c=>c.generation===data.generation);clearPeer();generation=data.generation;queued=early;
  const current=new RTCPeerConnection({iceServers:[]});peer=current;const ticket=revision;
  current.onicecandidate=e=>{if(peer===current&&e.candidate)send({kind:'candidate',generation,candidate:e.candidate.toJSON()});};
  current.ontrack=e=>{if(peer!==current)return;video.srcObject=e.streams[0]??new MediaStream([e.track]);void video.play().catch(()=>{status.textContent='点画面开始播放';});};
  current.onconnectionstatechange=()=>{if(peer!==current)return;status.textContent=current.connectionState==='connected'?'实时画面已连接 · 预览不参与计时':`画面连接：${current.connectionState}`;};
  await current.setRemoteDescription(data.description);if(peer!==current||revision!==ticket)return;
  for(const c of queued){if(peer!==current)return;await current.addIceCandidate(c.candidate);}queued=[];
  await current.setLocalDescription(await current.createAnswer());if(peer!==current)return;
  send({kind:'answer',generation,description:current.localDescription?.toJSON()});
 }else if(data.kind==='candidate'){
  if(peer?.remoteDescription&&generation===data.generation)await peer.addIceCandidate(data.candidate);
  else if(queued.length<64)queued.push({generation:data.generation,candidate:data.candidate});
 }else if(data.kind==='capture')capture.textContent=`手机相机报告 ${data.fps??'未知'} fps · 目标 ${data.target??120} fps · 原片帧率录完核验`;
}
function connect(){
 clearTimeout(retry);const old=ws;ws=undefined;old?.close();clearPeer();viewerId='';
 if(!['127.0.0.1','localhost','[::1]'].includes(location.hostname)){status.textContent='请在计时电脑点击“手机实时画面”打开本机监看';return;}
 const socket=new WebSocket(`${location.protocol==='https:'?'wss:':'ws:'}//${location.host}/api/live-view/ws`);ws=socket;
 socket.onmessage=e=>{if(ws!==socket)return;void receive(JSON.parse(e.data).data).catch(error=>{status.textContent=`画面协商失败：${error.message}，可重新连接`;});};
 socket.onclose=()=>{if(ws!==socket)return;clearPeer();status.textContent='电脑监看连接已断开，正在重试';retry=setTimeout(connect,3000);};
 socket.onerror=()=>{if(ws===socket)status.textContent='本机预览连接失败';};
}
document.querySelector('#reconnect')!.addEventListener('click',connect);video.addEventListener('click',()=>void video.play());
original.addEventListener('loadedmetadata',()=>{restoreZeroPosition();position.max=String(Number.isFinite(original.duration)?original.duration:1);updateManualButton();});original.addEventListener('loadeddata',updateManualButton);original.addEventListener('error',()=>{manualStatus.textContent='原片无法解码，请重开录像并检查同步是否完整';updateManualButton();});
original.addEventListener('play',updateManualButton);original.addEventListener('pause',updateManualButton);
original.addEventListener('seeking',()=>{displayedSeconds=undefined;updateManualButton();originalClock.textContent='正在定位画面与Timy3时间…';});
original.addEventListener('seeked',()=>{if(!original.requestVideoFrameCallback){displayedSeconds=original.currentTime;showOriginalTime(original.currentTime);}updateManualButton();});
original.addEventListener('timeupdate',()=>{if(!original.seeking&&!original.requestVideoFrameCallback)showOriginalTime(original.currentTime);});
position.addEventListener('input',()=>{original.pause();original.currentTime=Number(position.value)+(videoZero?.framePtsUs??0)/1e6;originalClock.textContent='正在定位画面与Timy3时间…';});
for(const [id,delta]of [['previous-frame',-1],['next-frame',1]]as const)document.querySelector('#'+id)!.addEventListener('click',()=>{const t=videoZeroTime(timing,videoZero,displayedSeconds??original.currentTime),pts=timing?.frames?.framePtsUs;if(t.index==null||!pts)return;original.pause();original.currentTime=pts[Math.max(0,Math.min(pts.length-1,t.index+delta))]/1e6;});
setInterval(()=>{if(highFrameActive)return;if(!peer||['failed','disconnected','closed'].includes(peer.connectionState)){send({kind:'watch'});return;}void peer.getStats().then(stats=>{for(const r of stats.values())if(r.type==='inbound-rtp'&&r.kind==='video'){
 const frames=r.framesDecoded??0,time=r.timestamp;const fps=last.time>0?(frames-last.frames)*1000/(time-last.time):undefined;last={frames,time};
 cadence.textContent=`接收解码 ${fps==null?'采样中':fps.toFixed(1)+' fps'} · 丢帧 ${r.framesDropped??0}`;
 }}).catch(()=>{});},2000);
setInterval(()=>void nativeFrame(),200);setInterval(()=>void refreshRecordings(),2000);
window.addEventListener('pagehide',()=>{closeHighFrameRate();clearTimeout(retry);if(nativeURL)URL.revokeObjectURL(nativeURL);const old=ws;ws=undefined;old?.close();clearPeer();});connect();void refreshRecordings();
