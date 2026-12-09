import {APP_VERSION} from './protocol';
import {manualBlockReason,selectedNativePts,saveManual} from './manual-save.mjs';
import {keepManual,acknowledgeManual,pendingManualFor,saveDraft,readDraft,keepOperation,acknowledgeOperation,pendingOperation} from './manual-review-outbox.mjs';
import {startHighFrameRate} from './high-frame-rate.mjs';
import './desktop-preview.css';
import {displayRotation,frameRotation,rotatedSize,drawUpright} from './video-orientation.mjs';
import {deviceTimeText} from './native-playback-time.mjs';
import {submitZero,resolveZeroConflict} from './zero-save.mjs';
import {videoZeroTime} from './video-zero-time.mjs';
import {replayDisplayTime} from './replay-display.mjs';
import {linePosition,imageFitRect,recordedLine,drawFinishLine} from './finish-line.mjs';
import {setupReplayFullscreen} from './replay-fullscreen.mjs';
document.querySelector('#monitor-version')!.textContent='v'+APP_VERSION;
const stateLabels:Record<string,string>={preparing:'准备中',ready:'已就绪',armed:'待发令',running:'在赛',pending:'待核对',confirmed:'已确认',dns:'未出发',dnf:'未完成',dsq:'取消资格',cancelled:'已取消'};
const sourceLabels:Record<string,string>={'manual-video':'视频人工判读（精度待检验）','photocell-backup':'光电门备份',camera:'已检查的视频',pending:'待核对',historical:'尚未采用'};
const stateText=(s:string)=>stateLabels[s?.toLowerCase()]??s;
const review=document.querySelector<HTMLElement>('#original-review')!,position=document.querySelector<HTMLInputElement>('#original-position')!,originalClock=document.querySelector('#original-clock')!,clockQuality=document.querySelector('#original-clock-quality')!;
const manualRunner=document.querySelector<HTMLSelectElement>('#manual-runner')!,manualSave=document.querySelector<HTMLButtonElement>('#manual-save')!,manualNote=document.querySelector<HTMLInputElement>('#manual-note')!,manualStatus=document.querySelector('#manual-status')!,manualHistory=document.querySelector('#manual-history')!;
let timingIssue='',timing:any,originalVersion=0,frameCallback:number|undefined,recordingId='',displayedSeconds:number|undefined,manualRows:any[]=[],savingManual=false,pendingManual:any;
let manualBlocked='',retryingManual=false;
let workspaceData:any,workspaceSignature='',adopting=false,pendingAdoption:any,draftTimer:ReturnType<typeof setTimeout>|undefined,draftRestoring=false,draftRestore:any,desiredSeekSeconds:number|undefined;
let liveLine=.5,phoneLine=.5,liveLineOverride:number|undefined,reviewLine=.5,reviewLineOverride:number|undefined;
let liveRotation='auto',originalRotation='auto',originalZoom=1,appliedRotation=0;
let monitorMode='live',hostActive=true,libraryLimit=50,libraryHeat='';
const zeroButton=document.querySelector<HTMLButtonElement>('#set-video-zero')!,zeroStatus=document.querySelector('#video-zero-status')!,zeroHistory=document.querySelector('#video-zero-history')!,relativeClock=document.querySelector('#video-relative-time')!;
const acceptOtherZero=document.querySelector<HTMLButtonElement>('#accept-other-zero')!;
type ZeroRequest={requestId:string,framePtsUs:number,expectedVersion:number};
let videoZero:any,zeroRows:any[]=[],zeroBusy=false,zeroLoading=false,zeroIssue='',pendingZero:ZeroRequest|undefined,seekZeroOnOpen=false;
let zeroChoice:{request:ZeroRequest,current:any}|undefined;
let zeroEvidenceChanged=false, zeroRejected=false;
function rememberZero(request?:ZeroRequest){
 pendingZero=request;zeroRejected=false;
 const key='obstacle-pending-zero:'+recordingId;
 try{if(request)sessionStorage.setItem(key,JSON.stringify(request));else sessionStorage.removeItem(key);}catch{/* The open replay still retains the pending request in memory. */}
}
function showCurrentZero(zero:any){
 if(!zeroRows.some(row=>row.requestId===zero.requestId))zeroRows.push(zero);
 zeroRows.sort((a,b)=>a.version-b.version);
 videoZero=zeroRows.at(-1);
}
function restoreZeroPosition(){if(!seekZeroOnOpen||original.readyState<1||desiredSeekSeconds==null&&!videoZero)return;seekZeroOnOpen=false;const target=desiredSeekSeconds??videoZero.framePtsUs/1e6;desiredSeekSeconds=undefined;if(target>0)original.currentTime=target;}
function frameBlock(saving=false){return manualBlockReason({recordingId,runner:'zero',seconds:displayedSeconds,seeking:original.seeking,paused:original.paused,ready:original.readyState>=2,width:original.videoWidth,height:original.videoHeight,pts:timing?.frames?.framePtsUs,saving});}
function updateManualButton(){
 manualBlocked=manualBlockReason({recordingId,runner:manualRunner.value,seconds:displayedSeconds,seeking:original.seeking,paused:original.paused,ready:original.readyState>=2,width:original.videoWidth,height:original.videoHeight,pts:timing?.frames?.framePtsUs,saving:savingManual});
 if(!manualBlocked){if(zeroBusy||zeroLoading)manualBlocked='正在读取或保存开始画面，请稍候';else if(pendingZero||zeroChoice)manualBlocked='请先确认开始画面的保存结果';else if(zeroEvidenceChanged)manualBlocked='请重新读取录像时间，核对更新后的时间依据';else if(!videoZero)manualBlocked='请先暂停并选择开始画面，点击“从这一帧开始计算”';else if(selectedNativePts(timing?.frames?.framePtsUs,displayedSeconds!)<videoZero.framePtsUs)manualBlocked='当前画面在开始画面之前，请重新选择';}
 manualSave.disabled=savingManual||zeroBusy||!retryingManual&&!!manualBlocked;document.querySelector('#manual-blocker')!.textContent=manualBlocked;manualSave.title=manualBlocked;manualSave.textContent=savingManual?"保存中…":pendingManual?"重试保存":"保存撞线画面";
 const blocked=pendingZero||zeroChoice?(zeroBusy||savingManual?'正在保存，请稍候':''):frameBlock(zeroBusy||savingManual);
 zeroButton.disabled=zeroLoading||zeroEvidenceChanged||!!blocked;zeroButton.title=blocked||zeroIssue;
 zeroButton.textContent=zeroChoice?'确认用原选帧覆盖':pendingZero?'查询／重试开始画面':'从这一帧开始计算';
 acceptOtherZero.hidden=!zeroChoice;acceptOtherZero.disabled=zeroBusy;
}
function showZero(){
 zeroStatus.textContent=zeroBusy?'正在保存开始画面…':zeroLoading?'正在读取开始画面…':zeroIssue||(!videoZero?'还没选开始画面。暂停在想要的位置，点击“从这一帧开始计算”。':`已保存开始画面（第${videoZero.version}次） · Timy3时间 ${deviceTimeText(videoZero.deviceUs)}${videoZero.deviceUs==null?' · 这段录像的时间还需要检查':' · 后面的时间从这张画面接着计算'}`);
 zeroHistory.textContent=zeroRows.length>1?`已保留${zeroRows.length}次设置，更改开始画面不会改动已确认成绩。`:'';
}
async function loadZeros(id:string,version:number){
 zeroLoading=true;showZero();updateManualButton();
 try{const rows=await responseJson(await fetch(`/api/native-view/recordings/${id}/zeros`,{cache:'no-store',signal:AbortSignal.timeout(10000)}));if(version!==originalVersion)return;
  zeroRows=rows;videoZero=rows.at(-1);zeroEvidenceChanged=false;
  const queued=pendingZero;
  if(queued&&rows.some((row:any)=>row.requestId===queued.requestId&&row.framePtsUs===queued.framePtsUs&&row.version===queued.expectedVersion+1))rememberZero();
  if(!zeroChoice)zeroIssue=pendingZero?'开始画面回执待确认，可查询或重试原请求':'';
  restoreZeroPosition();
 }catch(error){if(version===originalVersion)zeroIssue=`开始画面读取失败：${(error as Error).message}；请重新读取时间记录`;}
 finally{if(version===originalVersion){zeroLoading=false;showZero();showOriginalTime(displayedSeconds??0);updateManualButton();}}
}
acceptOtherZero.addEventListener('click',()=>{
 if(!zeroChoice||zeroBusy)return;
 zeroChoice=undefined;rememberZero();zeroIssue='';showZero();showOriginalTime(displayedSeconds??0);updateManualButton();
});
zeroButton.addEventListener('click',async()=>{
 if(zeroBusy||savingManual||zeroLoading||zeroEvidenceChanged||!pendingZero&&!zeroChoice&&frameBlock())return;
 const id=recordingId,version=originalVersion;
 const choice=zeroChoice;
 const presented=frameBlock()?undefined:selectedNativePts(timing?.frames?.framePtsUs,displayedSeconds!);
 const retry=pendingZero&&!(zeroRejected&&presented!==undefined&&presented!==pendingZero.framePtsUs)?pendingZero:undefined;
 const request=choice
  ? {...choice.request,requestId:crypto.randomUUID().replaceAll('-',''),expectedVersion:choice.current.version}
  : retry??{requestId:crypto.randomUUID().replaceAll('-',''),framePtsUs:presented!,expectedVersion:videoZero?.version??0};
 zeroBusy=true;zeroIssue='';showZero();updateManualButton();
 try{
  rememberZero(request);zeroChoice=undefined;
  const zero=await submitZero(request,async(body:ZeroRequest)=>responseJson(await fetch(`/api/native-view/recordings/${id}/zeros`,{
   method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(body),signal:AbortSignal.timeout(15000)
  })));
  if(version!==originalVersion)return;
  showCurrentZero(zero);rememberZero();
 }catch(error){
  if(version!==originalVersion)return;
  const conflict=resolveZeroConflict(error,request);
  if(conflict){
   rememberZero();
   if(conflict.kind!=='check-evidence')showCurrentZero(conflict.current);
   if(conflict.kind==='choose'){
    zeroChoice={request,current:conflict.current};
    const index=timing?.frames?.framePtsUs?.indexOf(conflict.current.framePtsUs)??-1;
    zeroIssue=`另一窗口已将开始画面改到${index>=0?`第 ${index+1} 帧`:`PTS ${conflict.current.framePtsUs} μs`}，请确认保留哪一帧。`;
   }else if(conflict.kind==='check-evidence'){
    zeroEvidenceChanged=true;
    zeroIssue='另一窗口采用了同一帧，但时间依据已改变，请重新读取原片时间记录后核对。';
   }
  }else{
   const failure=error as Error & {status?:number,body?:{reason?:string}};
   if(failure.body?.reason==='request-content-conflict')rememberZero();
   zeroRejected=failure.status===412&&failure.body?.reason==='evidence-precondition';
   zeroIssue=`开始画面保存确认：${failure.message}${pendingZero?'；可查询或重试原请求':''}`;
  }
 }finally{
  if(version===originalVersion){zeroBusy=false;showZero();scheduleDraft();showOriginalTime(displayedSeconds??0);updateManualButton();}
 }
});
async function responseJson(response:Response){
 const text=await response.text();let data:any;try{data=JSON.parse(text);}catch{}
 if(!response.ok)throw Object.assign(Error(data?.error??`保存请求失败（HTTP ${response.status}）`),{status:response.status,body:data});
 if(!data)throw Error('电脑没有返回有效保存确认');
 return data;
}

async function loadManual(id:string,preserveStatus=false,force=false){
 try{const response=await fetch(`/api/native-view/recordings/${id}/reviews`,{cache:'no-store',signal:AbortSignal.timeout(10000)});if(!response.ok)throw Error('读取人工判读失败');const data=await response.json();if(recordingId!==id)return;const signature=JSON.stringify(data);if(signature===workspaceSignature&&!force)return;workspaceSignature=signature;workspaceData=data;
  const selected=draftRestore?.runner??manualRunner.value;manualRunner.replaceChildren();for(const m of data.members){const option=document.createElement('option');option.value=m.runId;option.textContent=`${m.bib} · ${m.name} · ${stateText(m.status)}`;manualRunner.append(option);}if([...manualRunner.options].some(o=>o.value===selected))manualRunner.value=selected;
  manualRows=data.reviews;renderAdoption();manualHistory.replaceChildren();updateManualButton();
  const pending=await pendingManualFor(id);if(recordingId!==id)return;if(pending.length)(manualHistory.closest('details') as HTMLDetailsElement).open=true;pendingAdoption=await pendingOperation(id);if(recordingId!==id)return;renderAdoption();
  for(const row of pending){const holder=document.createElement('p'),retry=document.createElement('button'),resolve=document.createElement('button');holder.textContent=`本机待发送 · ${data.members.find((m:any)=>m.runId===row.runId)?.bib??row.runId} · PTS ${row.framePtsUs}μs `;retry.textContent='重试保存';retry.onclick=()=>{pendingManual=row;retryingManual=true;manualSave.disabled=false;manualSave.click();};resolve.textContent='核对后按最新版本另存';resolve.onclick=()=>{const expectedVersion=Math.max(0,...manualRows.filter(r=>r.runId===row.runId).map(r=>r.version));pendingManual={...row,replacesRequestId:row.requestId,requestId:crypto.randomUUID().replaceAll('-',''),expectedVersion};retryingManual=true;manualSave.disabled=false;manualSave.click();};holder.append(retry,resolve);manualHistory.append(holder);}for(const row of [...manualRows].reverse()){const line=document.createElement('p'),member=data.members.find((m:any)=>m.runId===row.runId);line.textContent=`${member?.bib??row.runId} · 判读 v${row.version} · PTS ${row.framePtsUs}μs · Timy3 ${deviceTimeText(row.deviceUs)} · 用时 ${row.elapsedUs==null?'待核验':(row.elapsedUs/1e6).toFixed(3)+'秒'} · ${row.zeroVersion==null?'旧版逐帧映射':`固定基准 v${row.zeroVersion} · T₀ ${deviceTimeText(row.zeroDeviceUs)} · 片段 ${((row.relativeUs??0)/1e6).toFixed(6)}秒`} · ${row.reason}`;manualHistory.append(line);}
  if(!data.members.length)manualStatus.textContent='';updateManualButton();
 }catch(error){if(recordingId===id&&!preserveStatus)manualStatus.textContent=`${(error as Error).message}，可重新打开录像重试`;}finally{if(recordingId===id)updateManualButton();}
}
manualRunner.addEventListener('change',()=>{updateManualButton();renderAdoption();scheduleDraft();});manualNote.addEventListener('input',scheduleDraft);
manualSave.addEventListener('click',async()=>{
 if(savingManual||adopting)return;
 updateManualButton();if(manualBlocked&&!retryingManual){manualStatus.textContent=manualBlocked;return;}
 const id=recordingId;savingManual=true;updateManualButton();
 try{
  const result=await saveManual({request:pendingManual,
   capture:()=>{
    const pts=selectedNativePts(timing?.frames?.framePtsUs,displayedSeconds!);
    const canvas=document.createElement('canvas');
    const context=canvas.getContext('2d');if(!context)throw Error('无法创建截图，请重新打开录像后重试');drawUpright(canvas,context,original,appliedRotation);drawFinishLine(canvas,context,reviewLine);
    const image=canvas.toDataURL('image/jpeg',.85);if(!image.startsWith('data:image/jpeg;base64,'))throw Error('当前画面未能生成有效截图');
    return {requestId:crypto.randomUUID().replaceAll('-',''),runId:manualRunner.value,framePtsUs:pts,expectedVersion:Math.max(0,...manualRows.filter(r=>r.runId===manualRunner.value).map(r=>r.version)),note:manualNote.value,imageBase64:image.split(',')[1],zeroId:videoZero.requestId,zeroVersion:videoZero.version,displayRotation:appliedRotation,finishLine:reviewLine};
   },keep:(request:any)=>keepManual(id,request),
   submit:async(request:any)=>responseJson(await fetch(`/api/native-view/recordings/${id}/reviews`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(request),signal:AbortSignal.timeout(15000)})),
   acknowledge:async(request:any)=>{await acknowledgeManual(request.requestId);if(request.replacesRequestId)await acknowledgeManual(request.replacesRequestId);},
   onStage:(text:string)=>{manualStatus.textContent=text;}
  });
  if(result.saved){pendingManual=undefined;manualStatus.textContent=`人工判读 v${result.receipt.version} 已保存 · 正式成绩未自动改变`+(result.cleanupError?'；待发送记录清理未完成，重复提交不会新增版本':'');await loadManual(id,true,true);}
  else{pendingManual=result.request;manualStatus.textContent=`保存失败：${result.error}；${result.queued?'本次截图保留在待发送记录，可点击重试':result.request?'截图仍保留在此页面，尚未确认写入待发送记录，请勿关闭页面':'未生成截图，请按提示重新选帧或重试'}`;if(result.queued)await loadManual(id,true,true);}
 }catch(error){manualStatus.textContent=`保存未完成：${(error as Error).message}；录像与已有判读保留`;}
 finally{savingManual=false;retryingManual=false;updateManualButton();renderAdoption();manualStatus.scrollIntoView({block:"nearest",behavior:"smooth"});}
});
async function loadTiming(id:string,version:number){
 timingIssue='';clockQuality.textContent='正在读取录像逐帧时间记录…';
 try{const response=await fetch(`/api/native-view/recordings/${id}/timing`,{cache:'no-store',signal:AbortSignal.timeout(10000)});if(version!==originalVersion)return;
  if(!response.ok)throw Error(`逐帧时间记录读取失败（HTTP ${response.status}），可点“重新读取录像时间”`);const loaded=await response.json();
  if(version!==originalVersion)return;timing=loaded;showOriginalTime(displayedSeconds??0);updateManualButton();
 }catch(error){if(version===originalVersion){timingIssue=(error as Error).message;clockQuality.textContent=timingIssue;updateManualButton();}}
}
document.querySelector('#reload-timing')!.addEventListener('click',()=>{timing=undefined;void loadTiming(recordingId,originalVersion);void loadZeros(recordingId,originalVersion);});
function showOriginalTime(seconds:number){
 layoutOriginal(seconds);
 const time=replayDisplayTime(timing,videoZero,seconds);
 originalClock.textContent=`Timy3时间（参考）：${deviceTimeText(time.deviceUs)} · 本组用时：${time.elapsedUs==null?'待核验':(time.elapsedUs/1e6).toFixed(3)+'秒'}`;
 document.querySelector('#replay-time-hud')!.textContent=originalClock.textContent;
 clockQuality.textContent=timingIssue||`${time.index==null?'':`帧 ${time.index+1} · PTS ${time.ptsUs}μs · `}${time.reason}`;
 const base=(videoZero?.framePtsUs??0)/1e6;position.max=String(Math.max(0,(timing?.frames?.framePtsUs?.at(-1)/1e6||original.duration||1)-base));position.value=String(Math.max(0,seconds-base));
 relativeClock.textContent=`录像位置：${seconds.toFixed(3)}秒 · ${time.relativeUs==null?'还没选开始画面':'距开始画面：'+(time.relativeUs/1e6).toFixed(3)+'秒'}`;
}
async function openOriginal(row:any){
 if(savingManual||zeroBusy||adopting)return;await flushDraft();
 const version=++originalVersion;draftRestoring=true;draftRestore=undefined;workspaceSignature='';workspaceData=undefined;pendingAdoption=undefined;
 seekZeroOnOpen=true;videoZero=undefined;zeroRows=[];zeroIssue='';pendingZero=undefined;zeroChoice=undefined;zeroEvidenceChanged=false;zeroRejected=false;zeroBusy=false;timing=undefined;timingIssue='';recordingId=row.recordingId;try{pendingZero=JSON.parse(sessionStorage.getItem('obstacle-pending-zero:'+recordingId)??'null')??undefined;}catch{}displayedSeconds=undefined;pendingManual=undefined;manualStatus.textContent='';manualRows=[];manualRunner.replaceChildren();manualNote.value='';updateManualButton();setMonitorMode('review');
 try{draftRestore=await readDraft(recordingId);}catch(error){document.querySelector('#draft-status')!.textContent=`草稿读取未完成：${(error as Error).message}`;}
 if(version!==originalVersion)return;desiredSeekSeconds=draftRestore?.seconds;manualNote.value=draftRestore?.note??'';originalRotation=draftRestore?.rotation??'auto';originalZoom=draftRestore?.zoom??1;reviewLineOverride=typeof draftRestore?.finishLine==='number'?linePosition(draftRestore.finishLine):undefined;(document.querySelector('#original-rotation') as HTMLSelectElement).value=originalRotation;(document.querySelector('#original-zoom') as HTMLSelectElement).value=String(originalZoom);
 if(frameCallback!=null)original.cancelVideoFrameCallback(frameCallback);
 const next=(_:number,frame:VideoFrameCallbackMetadata)=>{if(version!==originalVersion)return;displayedSeconds=frame.mediaTime;showOriginalTime(frame.mediaTime);updateManualButton();frameCallback=original.requestVideoFrameCallback(next);};
 if(original.requestVideoFrameCallback)frameCallback=original.requestVideoFrameCallback(next);
 original.src=row.url;original.hidden=false;review.hidden=false;originalClock.textContent='正在读取该录像的时间记录…';document.querySelector('#replay-time-hud')!.textContent=originalClock.textContent;
 await Promise.all([loadManual(recordingId),loadZeros(recordingId,version),loadTiming(recordingId,version)]);
 if(version!==originalVersion)return;draftRestoring=false;draftRestore=undefined;scheduleDraft();original.scrollIntoView({behavior:'smooth',block:'center'});
}

const video=document.querySelector<HTMLVideoElement>('#preview')!,status=document.querySelector('#status')!,cadence=document.querySelector('#cadence')!,capture=document.querySelector('#capture')!;
const nativeImage=document.querySelector<HTMLImageElement>('#native-preview')!,original=document.querySelector<HTMLVideoElement>('#original')!,recordings=document.querySelector('#recordings')!,recordingStatus=document.querySelector('#recording-status')!;
let highFrameActive=false;
let closeHighFrameRate:(()=>void)|undefined;
function openHfr(){if(closeHighFrameRate)return;closeHighFrameRate=startHighFrameRate({onMetadata:(header:any)=>{phoneLine=linePosition(header.finishLine);if(liveLineOverride==null&&liveLine!==phoneLine){liveLine=phoneLine;layoutLiveLine();}},rotationOverride:()=>liveRotation,latency:document.querySelector('#live-latency'),canvas:document.querySelector('#hfr-preview'),status,cadence,onActive:(active:boolean)=>{highFrameActive=active;if(active){nativeImage.hidden=true;video.hidden=true;}}});}
let nativeURL='',nativeBusy=false,nativeActive=false,lastNative=0,archiveSignature='';
async function nativeFrame(){
 if(nativeBusy||document.hidden||highFrameActive||!hostActive||monitorMode!=='live')return;nativeBusy=true;
 try{const response=await fetch('/api/native-view/preview',{cache:'no-store',signal:AbortSignal.timeout(2000)});
  if(response.status===200&&!highFrameActive){const blob=await response.blob();const url=URL.createObjectURL(blob);if(nativeURL)URL.revokeObjectURL(nativeURL);nativeURL=url;nativeImage.src=url;nativeImage.hidden=false;video.hidden=true;nativeActive=true;lastNative=performance.now();status.textContent='原生手机实时画面已连接 · 预览不参与计时';cadence.textContent='原生监看最高5fps · 优先保留120fps录像';capture.textContent='停录后完整录像自动校验同步';}
  else if(nativeActive&&performance.now()-lastNative>2000){nativeImage.hidden=true;video.hidden=false;nativeActive=false;status.textContent='原生监看画面中断；录像状态见下方';}
 }catch{/* Existing browser WebRTC preview remains usable on older hosts. */}finally{nativeBusy=false;}
}
async function refreshRecordings(){
 try{const response=await fetch(`/api/native-view/recordings?limit=${libraryLimit}&heatId=${encodeURIComponent(libraryHeat)}`,{cache:'no-store',signal:AbortSignal.timeout(3000)});if(!response.ok)return;const rows=await response.json();const issues=await fetch('/api/native-view/manifest-issues',{cache:'no-store',signal:AbortSignal.timeout(3000)}).then(r=>r.ok?r.json():[]).catch(()=>[]);const signature=JSON.stringify([rows,issues]);if(signature===archiveSignature)return;archiveSignature=signature;
  recordingStatus.textContent=rows.length?`共${rows.length}段录像，选择一段开始回放`:'还没有收到录像。手机停录后会自动传到这里。';recordings.replaceChildren();document.querySelector<HTMLButtonElement>('#load-more')!.hidden=rows.length<libraryLimit;
  if(issues.length){const details=document.createElement('details'),title=document.createElement('summary');title.textContent=`清单待处理 ${issues.length} 份 · 原录像保留`;details.append(title);for(const issue of issues){const line=document.createElement('p');line.textContent=`${issue.recordingId} · ${issue.directory} · ${issue.reason}`;details.append(line);}recordings.append(details);}
  const uploadLabels:Record<string,string>={'phone-saved':'手机已保存',queued:'电脑接收未齐',verifying:'已收齐校验中',confirmed:'电脑确认',unknown:'上传状态未知'};
  for(const row of rows){const item=document.createElement('div');item.className='recording-row';const label=document.createElement('span');
   const receipt=row.upload?`${uploadLabels[row.upload.state]??uploadLabels.unknown} · 回执 ${row.upload.confirmedFiles.length}/${row.upload.requiredFiles}${row.upload.queue?` · ${({queued:'排队',uploading:'上传中',paused:'已暂停'} as Record<string,string>)[row.upload.queue]??'队列未知'}`:''}`:row.videoComplete?'录像已收到':'等待录像回执';
   label.textContent=`${row.name} · ${new Date(row.createdUtc).toLocaleString()} · ${receipt}`;item.append(label);
   if(row.videoComplete&&row.url){const button=document.createElement('button');button.textContent='回放录像';button.onclick=()=>void openOriginal(row).catch(e=>{document.querySelector('#draft-status')!.textContent=`打开录像未完成：${e.message}`;});item.append(button);}if(!row.heatId&&row.videoComplete){const link=document.createElement('button');link.textContent='选择组次';link.onclick=()=>void associateRecording(row);item.append(link);}recordings.append(item);}
  if(!recordingId&&!draftRestoring){const last=await readDraft('__last');const row=rows.find((r:any)=>r.recordingId===last?.recordingId);if(row)void openOriginal(row).catch(()=>{});}
 }catch{recordingStatus.textContent='录像列表暂时无法更新，正在重试';}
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
 }else if(data.kind==='capture')capture.textContent=`手机相机报告 ${data.fps??'未知'} fps · 目标 ${data.target??120} fps · 录像帧率录完核验`;
}
function connect(){
 if(!hostActive||monitorMode!=='live')return;
 clearTimeout(retry);const old=ws;ws=undefined;old?.close();clearPeer();viewerId='';
 if(!['127.0.0.1','localhost','[::1]'].includes(location.hostname)){status.textContent='请在计时电脑点击“手机实时画面”打开本机监看';return;}
 const socket=new WebSocket(`${location.protocol==='https:'?'wss:':'ws:'}//${location.host}/api/live-view/ws`);ws=socket;
 socket.onmessage=e=>{if(ws!==socket)return;void receive(JSON.parse(e.data).data).catch(error=>{status.textContent=`画面协商失败：${error.message}，可重新连接`;});};
 socket.onclose=()=>{if(ws!==socket)return;clearPeer();status.textContent='电脑监看连接已断开，正在重试';retry=setTimeout(connect,3000);};
 socket.onerror=()=>{if(ws===socket)status.textContent='本机预览连接失败';};
}
document.querySelector('#reconnect')!.addEventListener('click',()=>{setMonitorMode('live');connect();});video.addEventListener('click',()=>void video.play());
original.addEventListener('loadedmetadata',()=>{layoutOriginal(original.currentTime);restoreZeroPosition();position.max=String(Number.isFinite(original.duration)?original.duration:1);updateManualButton();});original.addEventListener('loadeddata',updateManualButton);original.addEventListener('error',()=>{manualStatus.textContent='录像无法解码，请重开录像并检查同步是否完整';updateManualButton();});
original.addEventListener('play',updateManualButton);original.addEventListener('pause',updateManualButton);
original.addEventListener('seeking',()=>{displayedSeconds=undefined;updateManualButton();originalClock.textContent='正在定位画面与Timy3时间…';document.querySelector('#replay-time-hud')!.textContent=originalClock.textContent;});
original.addEventListener('seeked',()=>{scheduleDraft();if(!original.requestVideoFrameCallback){displayedSeconds=original.currentTime;showOriginalTime(original.currentTime);}updateManualButton();});
original.addEventListener('timeupdate',()=>{if(!original.seeking&&!original.requestVideoFrameCallback)showOriginalTime(original.currentTime);});
position.addEventListener('input',()=>{original.pause();original.currentTime=Number(position.value)+(videoZero?.framePtsUs??0)/1e6;originalClock.textContent='正在定位画面与Timy3时间…';});
for(const [id,delta]of [['previous-frame',-1],['next-frame',1]]as const)document.querySelector('#'+id)!.addEventListener('click',()=>{const t=videoZeroTime(timing,videoZero,displayedSeconds??original.currentTime),pts=timing?.frames?.framePtsUs;if(t.index==null||!pts)return;original.pause();original.currentTime=pts[Math.max(0,Math.min(pts.length-1,t.index+delta))]/1e6;});
setInterval(()=>{if(!hostActive||monitorMode!=='live'||highFrameActive)return;if(!peer||['failed','disconnected','closed'].includes(peer.connectionState)){send({kind:'watch'});return;}void peer.getStats().then(stats=>{for(const r of stats.values())if(r.type==='inbound-rtp'&&r.kind==='video'){
 const frames=r.framesDecoded??0,time=r.timestamp;const fps=last.time>0?(frames-last.frames)*1000/(time-last.time):undefined;last={frames,time};
 cadence.textContent=`接收解码 ${fps==null?'采样中':fps.toFixed(1)+' fps'} · 丢帧 ${r.framesDropped??0}`;
 }}).catch(()=>{});},2000);
setInterval(()=>void nativeFrame(),200);setInterval(()=>void refreshRecordings(),2000);
window.addEventListener('pagehide',()=>{void flushDraft().catch(()=>{});closeHighFrameRate?.();clearTimeout(retry);if(nativeURL)URL.revokeObjectURL(nativeURL);const old=ws;ws=undefined;old?.close();clearPeer();});openHfr();connect();void refreshRecordings();void loadHeatFilter();setInterval(()=>void refreshLifecycle(),2000);setInterval(()=>void loadHeatFilter(),5000);setInterval(()=>{if(recordingId&&!savingManual&&!adopting&&!zeroBusy&&!draftRestoring)void loadManual(recordingId,true);},3000);

function scheduleDraft(){if(draftRestoring||!recordingId)return;clearTimeout(draftTimer);draftTimer=setTimeout(()=>void flushDraft().catch(()=>{}),350);}
async function flushDraft(){clearTimeout(draftTimer);if(!recordingId||draftRestoring)return;const snapshot={seconds:displayedSeconds??original.currentTime,runner:manualRunner.value,note:manualNote.value,mode:monitorMode,rotation:originalRotation,zoom:originalZoom,finishLine:reviewLineOverride};try{await saveDraft(recordingId,snapshot);document.querySelector('#draft-status')!.textContent='回放位置、号码与备注草稿已保留';}catch(error){document.querySelector('#draft-status')!.textContent=`草稿尚未确认保留：${(error as Error).message}；请勿关闭页面`;throw error;}}
function closeLive(){closeHighFrameRate?.();closeHighFrameRate=undefined;highFrameActive=false;clearTimeout(retry);const old=ws;ws=undefined;old?.close();clearPeer();}
function setMonitorMode(mode:string){monitorMode=mode==='review'?'review':'live';(window as any).chrome?.webview?.postMessage({type:'viewedRecording',recordingId:monitorMode==='review'?recordingId||null:null});document.querySelector<HTMLElement>('#live-panel')!.hidden=monitorMode!=='live';document.querySelector<HTMLElement>('#review-panel')!.hidden=monitorMode!=='review';document.querySelector('h1')!.textContent=monitorMode==='live'?'手机实时画面':'录像回放';document.querySelector('#show-live')!.setAttribute('aria-pressed',String(monitorMode==='live'));document.querySelector('#show-review')!.setAttribute('aria-pressed',String(monitorMode==='review'));if(monitorMode==='live'&&hostActive){openHfr();connect();}else closeLive();scheduleDraft();}
document.querySelector('#show-live')!.addEventListener('click',()=>setMonitorMode('live'));document.querySelector('#show-review')!.addEventListener('click',()=>setMonitorMode('review'));
(window as any).obstacleMonitor={setMode:setMonitorMode,pause:()=>{hostActive=false;closeLive();original.pause();return flushDraft();},resume:()=>{hostActive=true;if(monitorMode==='live'){openHfr();connect();}},saveDraft:flushDraft,checkpoint:()=>{(window as any).__draftCheckpoint=0;void flushDraft().then(()=>(window as any).__draftCheckpoint=1,()=>(window as any).__draftCheckpoint=-1);},setHeat:async(id:string)=>{await loadHeatFilter();const select=document.querySelector<HTMLSelectElement>('#heat-filter')!;select.value=id;libraryHeat=id;archiveSignature='';await refreshRecordings();}};
document.querySelector('#zero-frame')!.addEventListener('click',()=>{original.pause();original.currentTime=(videoZero?.framePtsUs??0)/1e6;});
const replayFullscreen=setupReplayFullscreen(document.querySelector('#replay-player'),document.querySelector('#original-fullscreen'),()=>requestAnimationFrame(()=>layoutOriginal(displayedSeconds??original.currentTime)));
(window as any).obstacleMonitor.exitFullscreen=replayFullscreen.close;
document.querySelector('#player-settings-toggle')!.addEventListener('click',()=>{
 const open=document.querySelector('#replay-player')!.classList.toggle('show-view-options');
 const button=document.querySelector('#player-settings-toggle')!;button.textContent=open?'收起设置':'画面设置';button.setAttribute('aria-expanded',String(open));
 requestAnimationFrame(()=>layoutOriginal(displayedSeconds??original.currentTime));
});
document.querySelector<HTMLSelectElement>('#original-zoom')!.addEventListener('change',e=>{originalZoom=Number((e.target as HTMLSelectElement).value);layoutOriginal(displayedSeconds??original.currentTime);scheduleDraft();});
document.addEventListener('keydown',e=>{if(monitorMode!=='review'||!recordingId||e.altKey||e.ctrlKey||e.metaKey||(e.target as HTMLElement)?.closest('input,textarea,select,button,[role="slider"],[contenteditable]'))return;const key=e.key;if(key==='ArrowLeft'||key==='ArrowRight'||key==='Home'||key===' '){e.preventDefault();if(key===' ')original.paused?void original.play():original.pause();else document.querySelector<HTMLButtonElement>('#'+(key==='Home'?'zero-frame':key==='ArrowLeft'?'previous-frame':'next-frame'))!.click();}});
let heatSignature='';async function loadHeatFilter(){try{const rows=await responseJson(await fetch('/api/native-view/heats',{signal:AbortSignal.timeout(5000)}));const signature=JSON.stringify(rows.map((r:any)=>[r.id,r.name]));if(signature===heatSignature)return;heatSignature=signature;const select=document.querySelector<HTMLSelectElement>('#heat-filter')!,selected=select.value;select.replaceChildren(new Option('全部组次',''));for(const row of rows){const option=document.createElement('option');option.value=row.id;option.textContent=row.name;select.append(option);}select.value=selected;}catch{document.querySelector('#recording-status')!.textContent='组次筛选暂不可用，录像仍可回放';}}
document.querySelector<HTMLSelectElement>('#heat-filter')!.addEventListener('change',e=>{libraryHeat=(e.target as HTMLSelectElement).value;libraryLimit=50;archiveSignature='';void refreshRecordings();});
document.querySelector('#load-more')!.addEventListener('click',()=>{libraryLimit+=50;archiveSignature='';void refreshRecordings();});
async function refreshLifecycle(){try{const rows=await responseJson(await fetch('/api/native-view/capture-states',{signal:AbortSignal.timeout(3000)}));const labels:any={starting:'启动中',recording:'录制中',stopping:'正在保存',saved:'手机已保存',failed:'录像失败，检查保留录像'};document.querySelector('#capture-lifecycle')!.textContent=rows.length?rows.slice(-3).map((r:any)=>`${labels[r.state]??r.state} · App ${r.appVersion}`).join('；'):'等待手机报告录像状态';}catch{document.querySelector('#capture-lifecycle')!.textContent='暂时联系不到手机，录像保存情况尚不清楚';}}
async function associateRecording(row:any){try{const heat=(document.querySelector('#heat-filter') as HTMLSelectElement).value;if(!heat)throw Error('先在左侧筛选中选择要补关联的组次');const note='';await responseJson(await fetch(`/api/native-view/recordings/${row.recordingId}/associate`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({recordingId:row.recordingId,heatId:heat,requestId:crypto.randomUUID().replaceAll('-',''),note}),signal:AbortSignal.timeout(10000)}));archiveSignature='';void refreshRecordings();}catch(error){document.querySelector('#recording-status')!.textContent=(error as Error).message;}}
function renderAdoption(){
 const select=document.querySelector<HTMLSelectElement>('#adoption-review')!,previous=select.value;select.replaceChildren();
 const rows=manualRows.filter(r=>r.runId===manualRunner.value).reverse();for(const r of rows){const o=document.createElement('option');o.value=r.requestId;o.textContent=`第${r.version}次 · ${r.elapsedUs==null?'时间待检查':(r.elapsedUs/1e6).toFixed(3)+'秒'}`;select.append(o);}if([...select.options].some(o=>o.value===previous))select.value=previous;
 const member=workspaceData?.results?.find((r:any)=>r.runId===manualRunner.value),chosen=rows.find(r=>r.requestId===select.value);
 document.querySelector<HTMLButtonElement>('#adopt-review')!.disabled=adopting||savingManual||!!pendingAdoption||!chosen||chosen.elapsedUs==null||chosen.timingMethod!=='fixed-zero-pts-v1'||['dns','dnf','dsq','cancelled'].includes(member?.state)||member?.adopted?.reviewId===chosen.requestId;
 document.querySelector<HTMLButtonElement>('#revoke-review')!.disabled=adopting||!!pendingAdoption||member?.source!=='manual-video';
 document.querySelector<HTMLButtonElement>('#restore-manual-runner')!.disabled=adopting||!!pendingAdoption||!['dns','dnf','dsq','cancelled'].includes(member?.state);
 document.querySelector<HTMLButtonElement>('#adopt-manual-backup')!.disabled=adopting||!!pendingAdoption||member?.backupElapsedUs==null||['dns','dnf','dsq','cancelled'].includes(member?.state);
 document.querySelector<HTMLButtonElement>('#retry-adoption')!.hidden=!pendingAdoption;document.querySelector<HTMLButtonElement>('#archive-adoption')!.hidden=!pendingAdoption;
 const body=document.querySelector('#manual-results')!;body.replaceChildren();for(const r of workspaceData?.results??[]){const tr=document.createElement('tr');for(const value of [r.bib,r.rank??'—',r.display??'—',`${sourceLabels[r.source]??r.source} · ${stateText(r.state)}`,r.adopted&&r.latestReview!==r.adopted.reviewId?'有新判读待确认':r.adopted?'已明确采用':'待裁判确认']){const td=document.createElement('td');td.textContent=String(value);tr.append(td);}body.append(tr);}
}
document.querySelector('#adoption-review')!.addEventListener('change',renderAdoption);
async function submitAdoption(action:string,retryOriginal=false){
 if(adopting||savingManual||zeroBusy)return;const id=recordingId,member=workspaceData?.results?.find((r:any)=>r.runId===manualRunner.value);const status=document.querySelector('#adoption-status')!;adopting=true;
 try{if(!retryOriginal){if(!member||!workspaceData.heatId)throw Error('缺少本组号码或成绩状态，请重新读取录像');pendingAdoption={requestId:crypto.randomUUID().replaceAll('-',''),action,state:'queued',command:{heatId:workspaceData.heatId,runId:member.runId,expectedHeatVersion:workspaceData.heatVersion,expectedRevision:member.revision,reviewId:action==='restore'||action==='backup'?'':action==='revoke'?member.adopted?.reviewId:(document.querySelector('#adoption-review') as HTMLSelectElement).value,note:manualNote.value}};pendingAdoption.command.requestId=pendingAdoption.requestId;}
  renderAdoption();status.textContent='正在确认成绩，请稍候…';await keepOperation(id,pendingAdoption);
  await responseJson(await fetch(`/api/native-view/heats/${pendingAdoption.command.heatId}/manual-results/${pendingAdoption.action}`,{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(pendingAdoption.command),signal:AbortSignal.timeout(120000)}));
  const operation=pendingAdoption;pendingAdoption=undefined;status.textContent=operation.action==='adopt'?'已确认成绩，排名已更新（精度待检验）':operation.action==='revoke'?'已撤销人工视频成绩，历史与录像保留':operation.action==='restore'?'已明确恢复选手为待核对；请重新判读并确认成绩':'已明确采用独立光电备份成绩';try{await acknowledgeOperation(operation.requestId);}catch{status.textContent+='；电脑里的发送记录稍后会整理，重复点击不会重复记成绩';}
  await loadManual(id,true,true);
 }catch(error){status.textContent=`确认未完成：${(error as Error).message}；原记录保留，请核对后重试`;}
 finally{adopting=false;renderAdoption();status.scrollIntoView({block:'nearest'});}
}
document.querySelector('#adopt-review')!.addEventListener('click',()=>void submitAdoption('adopt'));document.querySelector('#revoke-review')!.addEventListener('click',()=>void submitAdoption('revoke'));document.querySelector('#retry-adoption')!.addEventListener('click',()=>void submitAdoption('',true));document.querySelector('#archive-adoption')!.addEventListener('click',async()=>{if(!pendingAdoption)return;try{await keepOperation(recordingId,{...pendingAdoption,state:'archived'});pendingAdoption=undefined;await loadManual(recordingId,true,true);document.querySelector('#adoption-status')!.textContent='原记录已保留，请重新核对选手和画面后确认';renderAdoption();}catch(e){document.querySelector('#adoption-status')!.textContent=`请求仍保留：${(e as Error).message}`;}});

document.querySelector('#restore-manual-runner')!.addEventListener('click',()=>void submitAdoption('restore'));document.querySelector('#adopt-manual-backup')!.addEventListener('click',()=>void submitAdoption('backup'));

function layoutOriginal(seconds:number){
 const w=original.videoWidth,h=original.videoHeight;if(!w||!h)return;
 const pts=timing?.frames?.framePtsUs?.length?selectedNativePts(timing.frames.framePtsUs,seconds):Math.round(seconds*1e6);
 appliedRotation=displayRotation(frameRotation(timing?.frames,pts),originalRotation);
 const size=rotatedSize(w,h,appliedRotation),stage=document.querySelector<HTMLElement>('#video-stage')!,surface=document.querySelector<HTMLElement>('#original-surface')!;
 stage.style.overflow=originalZoom>1?'auto':'hidden';
 const scale=Math.min(stage.clientWidth/size.width,stage.clientHeight/size.height)*originalZoom;
 surface.style.width=`${size.width*scale}px`;surface.style.height=`${size.height*scale}px`;
 original.style.width=`${w*scale}px`;original.style.height=`${h*scale}px`;original.style.transform=`translate(-50%,-50%) rotate(${appliedRotation}deg)`;original.dataset.rotation=String(appliedRotation);
 reviewLine=reviewLineOverride??recordedLine(timing?.frames,pts);const line=document.querySelector<HTMLElement>('#original-finish-line')!;line.style.left=`${reviewLine*100}%`;updateLineControls('original',reviewLine);
}
document.querySelector<HTMLSelectElement>('#live-rotation')!.addEventListener('change',e=>{liveRotation=(e.target as HTMLSelectElement).value;});
document.querySelector<HTMLSelectElement>('#original-rotation')!.addEventListener('change',e=>{originalRotation=(e.target as HTMLSelectElement).value;layoutOriginal(displayedSeconds??original.currentTime);scheduleDraft();});
new ResizeObserver(()=>layoutOriginal(displayedSeconds??original.currentTime)).observe(document.querySelector('#video-stage')!);
document.querySelector('#original-play')!.addEventListener('click',()=>{if(original.paused)void original.play().catch(e=>{manualStatus.textContent=`播放未开启：${e.message}`;});else original.pause();});
original.addEventListener('play',()=>{document.querySelector('#original-play')!.textContent='暂停';});original.addEventListener('pause',()=>{document.querySelector('#original-play')!.textContent='播放';});

function updateLineControls(kind:string,value:number){
 (document.querySelector('#'+kind+'-line-position') as HTMLInputElement).value=String(Math.round(value*1000));
 document.querySelector('#'+kind+'-line-label')!.textContent=`${(value*100).toFixed(1)}%`;
 document.querySelector('#'+kind+'-finish-line')!.setAttribute('aria-valuenow',String(Math.round(value*1000)));
}
function layoutLiveLine(){
 const stage=document.querySelector<HTMLElement>('.stage')!,canvas=document.querySelector<HTMLCanvasElement>('#hfr-preview')!;
 const w=!canvas.hidden?canvas.width:!nativeImage.hidden?nativeImage.naturalWidth:video.videoWidth;
 const h=!canvas.hidden?canvas.height:!nativeImage.hidden?nativeImage.naturalHeight:video.videoHeight;
 const rect=imageFitRect(stage.clientWidth,stage.clientHeight,w,h),line=document.querySelector<HTMLElement>('#live-finish-line')!;
 line.style.left=`${rect.left+rect.width*liveLine}px`;line.style.top=`${rect.top}px`;line.style.height=`${rect.height}px`;updateLineControls('live',liveLine);
}
function setLine(kind:string,value:number){value=linePosition(Math.max(0,Math.min(1,value)));if(kind==='live'){liveLineOverride=value;liveLine=value;layoutLiveLine();}else{reviewLineOverride=value;layoutOriginal(displayedSeconds??original.currentTime);scheduleDraft();}}
for(const kind of ['live','original']){
 document.querySelector('#'+kind+'-line-position')!.addEventListener('input',e=>setLine(kind,Number((e.target as HTMLInputElement).value)/1000));
 document.querySelector('#'+kind+'-line-center')!.addEventListener('click',()=>setLine(kind,.5));
 document.querySelector('#'+kind+'-line-follow')!.addEventListener('click',()=>{if(kind==='live'){liveLineOverride=undefined;liveLine=phoneLine;layoutLiveLine();}else{reviewLineOverride=undefined;layoutOriginal(displayedSeconds??original.currentTime);scheduleDraft();}});
 const line=document.querySelector<HTMLElement>('#'+kind+'-finish-line')!;
 function point(e:PointerEvent){if(kind==='original'){const r=document.querySelector('#original-surface')!.getBoundingClientRect();if(r.width)setLine(kind,(e.clientX-r.left)/r.width);}else{const stage=document.querySelector<HTMLElement>('.stage')!,r=stage.getBoundingClientRect(),canvas=document.querySelector<HTMLCanvasElement>('#hfr-preview')!;const image=imageFitRect(stage.clientWidth,stage.clientHeight,!canvas.hidden?canvas.width:nativeImage.naturalWidth||video.videoWidth,!canvas.hidden?canvas.height:nativeImage.naturalHeight||video.videoHeight);if(image.width)setLine(kind,(e.clientX-r.left-image.left)/image.width);}}
 line.addEventListener('pointerdown',e=>{e.preventDefault();line.focus({preventScroll:true});line.setPointerCapture(e.pointerId);point(e);});
 line.addEventListener('pointermove',e=>{if(line.hasPointerCapture(e.pointerId))point(e);});
 line.addEventListener('pointerup',e=>{if(line.hasPointerCapture(e.pointerId))line.releasePointerCapture(e.pointerId);});
 line.addEventListener('keydown',e=>{if(e.key==='ArrowLeft'||e.key==='ArrowRight'){e.preventDefault();setLine(kind,(kind==='live'?liveLine:reviewLine)+(e.key==='ArrowLeft'?-.01:.01));}});
}
new ResizeObserver(layoutLiveLine).observe(document.querySelector('.stage')!);
new MutationObserver(layoutLiveLine).observe(document.querySelector('#hfr-preview')!,{attributes:true,attributeFilter:['width','height','hidden']});
nativeImage.addEventListener('load',layoutLiveLine);video.addEventListener('resize',layoutLiveLine);
