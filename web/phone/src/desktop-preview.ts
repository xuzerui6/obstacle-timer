import {APP_VERSION} from './protocol';
import {manualBlockReason,matchingSaveReceipt,saveManual} from './manual-save.mjs';
import {keepManual,acknowledgeManual,pendingManualFor,saveDraft,readDraft,readOneKey,keepOperation,acknowledgeOperation,pendingOperation} from './manual-review-outbox.mjs';
import {oneKeyMode,setOneKeyMode,sameOneKeyTarget,saveAndAdopt,recoverOneKey,savedPending} from './one-key-review.mjs';
import {startHighFrameRate} from './high-frame-rate.mjs';
import './desktop-preview.css';
import './review-workspace.css';
import {requestGeneration,retainedRunner,matchingRunner,judgingRoster,matchingAdoptionReceipt,nextRunnerAfterAdoption,closingSections} from './judging-workspace.mjs';
import {displayRotation,frameRotation,rotatedSize,drawUpright} from './video-orientation.mjs';
import {deviceTimeText} from './native-playback-time.mjs';
import {matchesFinishBasis} from './finish-basis.mjs';
import {submitZero,resolveZeroConflict} from './zero-save.mjs';
import {adjacentFrameGap,frameAt,stepFrame,presentedFrame,framePresentation,photocellLocation,finishReference} from './judging-frames.mjs';
import {replayDisplayTime} from './replay-display.mjs';
import {linePosition,imageFitRect,recordedLine,drawFinishLine} from './finish-line.mjs';
import {setupReplayFullscreen} from './replay-fullscreen.mjs';
document.querySelector('#monitor-version')!.textContent='v'+APP_VERSION;
const stateLabels:Record<string,string>={preparing:'准备中',ready:'已就绪',armed:'待发令',running:'在赛',pending:'待核对',confirmed:'已确认',dns:'未出发',dnf:'未完成',dsq:'取消资格',cancelled:'已取消'};
const sourceLabels:Record<string,string>={'manual-video':'视频人工判读（精度待检验）','photocell-backup':'光电门备份',camera:'已检查的视频',pending:'待核对',historical:'尚未采用'};
const stateText=(s:string)=>stateLabels[s?.toLowerCase()]??s;
const review=document.querySelector<HTMLElement>('#original-review')!,position=document.querySelector<HTMLInputElement>('#original-position')!,originalClock=document.querySelector('#original-clock')!,clockQuality=document.querySelector('#original-clock-quality')!;
const manualRunner=document.querySelector<HTMLSelectElement>('#manual-runner')!,manualSave=document.querySelector<HTMLButtonElement>('#manual-save')!,manualNote=document.querySelector<HTMLInputElement>('#manual-note')!,manualStatus=document.querySelector('#manual-status')!,manualHistory=document.querySelector('#manual-history')!;
const oneKeyToggle=document.querySelector<HTMLButtonElement>('#one-key-toggle')!,oneKeyButton=document.querySelector<HTMLButtonElement>('#one-key-review')!;
const adoptionStatus=document.querySelector('#adoption-status')!;
let oneKeyEnabled=false;
let displayedOneKeyTarget:ReturnType<typeof reviewTarget>|undefined;
try{oneKeyEnabled=oneKeyMode(localStorage);}catch{/* Keep the default when storage is inaccessible. */}
oneKeyToggle.setAttribute('aria-pressed',String(oneKeyEnabled));
let timingIssue='',timing:any,originalVersion=0,frameCallback:number|undefined,recordingId='',displayedSeconds:number|undefined,manualRows:any[]=[],savingManual=false;
let manualBlocked='',queuedManual:any[]=[];
const pendingCaptures=new Map<string,any>();
const captureKey=(id:string,runId:string)=>id+':'+runId;
function retryForSelected(){
 const runId=manualRunner.value,pending=queuedManual.filter(row=>row.runId===runId);
 return pendingCaptures.get(captureKey(recordingId,runId))??(pending.length===1?pending[0]:undefined);
}
let workspaceData:any,workspaceSignature='',adopting=false,pendingAdoption:any,draftTimer:ReturnType<typeof setTimeout>|undefined,draftRestoring=false,draftRestore:any,desiredSeekSeconds:number|undefined;
const timingRequests=requestGeneration(), zeroRequests=requestGeneration(), workspaceRequests=requestGeneration(), originalOpens=requestGeneration(),archiveRequests=requestGeneration();
const roster=document.querySelector('#judging-roster')!, runnerStatus=document.querySelector('#runner-status')!;
const heatJudgingStatus=document.querySelector<HTMLElement>('#heat-judging-status')!;
const reviewSelector=document.querySelector<HTMLSelectElement>('#adoption-review')!;
const reviewFrameButton=document.querySelector<HTMLButtonElement>('#review-frame')!;
const closingButton=document.querySelector<HTMLButtonElement>('#closing-check')!;
const closingDialog=document.querySelector<HTMLDialogElement>('#closing-dialog')!;
const closingRequests=requestGeneration();
const bibInput=document.querySelector<HTMLInputElement>('#bib-search')!;
let selectionGeneration=0;
const presentation=framePresentation();
let controlledSeekTime:number|undefined, playbackInteraction=0;
let locatingPhotocell=false,lastPhotocellReason='';
function selectionContext(){
 return {recordingId,heatId:workspaceData?.heatId,runId:manualRunner.value,selection:selectionGeneration};
}
function reviewTarget(){
 return {...selectionContext(),playback:playbackInteraction,framePtsUs:currentPresentedPts(),
  zeroId:videoZero?.requestId,zeroVersion:videoZero?.version};
}
let liveLine=.5,phoneLine=.5,liveLineOverride:number|undefined,reviewLine=.5,reviewLineOverride:number|undefined;
let liveRotation='auto',originalRotation='auto',originalZoom=1,appliedRotation=0;
type HeatOption={id:string,name:string,phase:string,orderOnly?:boolean,hasStart:boolean,sessionId:string};
const heatFilter=document.querySelector<HTMLSelectElement>('#heat-filter')!,heatRequests=requestGeneration();
const clipMenu=document.querySelector<HTMLButtonElement>('#clip-menu')!;
const library=document.querySelector<HTMLElement>('.library')!;
function expandClips(open:boolean){
 library.classList.toggle('expanded',open);
 clipMenu.setAttribute('aria-expanded',String(open));
}
document.querySelector('#switch-live')!.addEventListener('click',()=>setMonitorMode('live'));
clipMenu.onclick=()=>expandClips(!library.classList.contains('expanded'));
document.addEventListener('click',event=>{
 if(!library.contains(event.target as Node))expandClips(false);
});
document.addEventListener('keydown',event=>{
 if(event.key==='Escape'&&library.classList.contains('expanded')){
  expandClips(false);clipMenu.focus();
 }
});
const reviewPanel=document.querySelector<HTMLElement>('#review-panel')!;
let heatOptions:HeatOption[]=[],heatSignature='',playingHeat='',replayTitle='';
let replayNavigation:any;
function displayReplay(row:any){
 clipMenu.textContent='录像 · '+new Date(row.createdUtc).toLocaleTimeString('zh-CN',{hour12:false});
 clipMenu.title=row.name+' · '+new Date(row.createdUtc).toLocaleString();
 for(const item of library.querySelectorAll<HTMLElement>('.recording-row'))
  item.classList.toggle('selected-clip',item.dataset.recordingId===row.recordingId);
 replayNavigation=row.replayNavigation;
 playingHeat=row.heatId||row.replayHeatId||'';
 replayTitle=row.replayHeatId?row.name+' · 资格赛历史录像（只读）':'';
 reviewPanel.classList.toggle('qualification-replay',!!replayTitle);
 reviewPanel.classList.remove('different-heat');
 document.querySelector('#replay-heat')!.textContent=(replayTitle||workspaceData?.heatName||'录像回放')+(workspaceData?.orderOnly?' · PK 只判名次':'');
 renderRoster();
 if(displayedSeconds!=null&&!original.seeking&&timing)showOriginalTime(displayedSeconds);
}
let monitorMode='live',hostActive=true,libraryLimit=50,libraryHeat='',requestedClip='';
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
function restoreZeroPosition(){if(!seekZeroOnOpen||original.readyState<1||desiredSeekSeconds==null&&!videoZero)return;seekZeroOnOpen=false;const target=desiredSeekSeconds??videoZero.framePtsUs/1e6;desiredSeekSeconds=undefined;if(target>0)seekTo(target);}
function frameBlock(saving=false){return manualBlockReason({recordingId,runner:'zero',seconds:displayedSeconds,seeking:original.seeking,paused:original.paused,ready:original.readyState>=2,width:original.videoWidth,height:original.videoHeight,pts:timing?.frames?.framePtsUs,saving})||
 (currentPresentedPts()==null?'当前呈现帧与保存时间不一致，请重新定位。':'');}
let manualBasis=false;
function elapsedText(us:number){return (us/1e6).toFixed(workspaceData?.phase==='mixedTeam'?6:3);}
function automaticBasis(){
 return workspaceData?.phase==='mixedTeam'&&!workspaceData.orderOnly&&!manualBasis;
}
function directFrameMode(){
 return automaticBasis() && document.body.classList.contains('timing-desk');
}
function canUseOneKey(){return oneKeyEnabled||directFrameMode();}
function updateManualButton(){
 const orderOnly=workspaceData?.orderOnly===true;
 reviewPanel.classList.toggle('order-only',orderOnly);
 reviewFrameButton.disabled=savingManual||adopting||zeroBusy||original.readyState<1||!selectedReviewFrame();
 manualBlocked=manualBlockReason({recordingId,runner:manualRunner.value,seconds:displayedSeconds,seeking:original.seeking,paused:original.paused,ready:original.readyState>=2,width:original.videoWidth,height:original.videoHeight,pts:timing?.frames?.framePtsUs,saving:savingManual});
 const awaitingRunner=!manualRunner.value && !!workspaceData?.members?.length && !!timing?.frames?.framePtsUs?.length;
 if(awaitingRunner)manualBlocked='请选择选手';
 if(!manualBlocked){
  const pts=currentPresentedPts();
  if(pts==null)manualBlocked='当前呈现帧与保存时间不一致，请等待画面更新或重新定位。';
  else if(orderOnly)manualBlocked='';else if(zeroBusy||zeroLoading)manualBlocked='正在读取或保存开始画面，请稍候';else if(pendingZero||zeroChoice)manualBlocked='请先确认开始画面的保存结果';else if(zeroEvidenceChanged)manualBlocked='请重新读取录像时间，核对更新后的时间依据';else if(automaticBasis())manualBlocked='';else if(!videoZero)manualBlocked='请先暂停并选择开始画面，点击“从这一帧开始计算”';else if(pts<videoZero.framePtsUs)manualBlocked='当前画面在开始画面之前，请重新选择';}
 const retry=retryForSelected();
 oneKeyToggle.disabled=savingManual||adopting;
 manualSave.disabled=savingManual||adopting||zeroBusy||!retry&&!!manualBlocked;
 document.querySelector('#manual-blocker')!.textContent=retry&&!savingManual
  ?`待重试原截图 · PTS ${retry.framePtsUs}μs`:awaitingRunner?'':manualBlocked;
 manualSave.title=retry?'重试发送原截图及其原始帧时间':manualBlocked;
 manualSave.textContent=savingManual?'保存中…':retry?'重试保存':orderOnly?'保存过线名次':'保存撞线画面';
 const direct=directFrameMode();
 reviewPanel.classList.toggle('frame-recovery',!!retry||!!pendingAdoption||!!zeroIssue||!!pendingZero||!!zeroChoice);
 reviewPanel.classList.toggle('direct-frame',direct);
 oneKeyButton.hidden=orderOnly||!canUseOneKey();
 if(canUseOneKey()){
  const target=reviewTarget(),member=workspaceData?.results?.find((row:any)=>row.runId===target.runId);
  displayedOneKeyTarget=target;
  const reason=retry||queuedManual.some(row=>row.runId===target.runId)?'请先核对待发送截图':
   pendingAdoption?'请先核对未完成的成绩操作':manualBlocked||
   (!member||!target.heatId||['dns','dnf','dsq','cancelled'].includes(member.state)?'请先核对选手成绩状态':'');
  oneKeyButton.disabled=savingManual||adopting||!hostActive||!!reason;
  const label=target.runId?` · ${runnerLabel(target.runId)} · PTS ${target.framePtsUs??'—'}μs`:'';
  if(direct){
   const t=target.framePtsUs==null?null:replayDisplayTime(timing,undefined,target.framePtsUs/1e6);
   const elapsed=t?.ptsUs===target.framePtsUs?t?.elapsedUs:null;
   oneKeyButton.disabled ||= elapsed==null || !workspaceData.startEventId || timing?.alignment?.start?.eventId!==workspaceData.startEventId;
   oneKeyButton.textContent=!target.runId?'请选择运动员':elapsed==null?'当前帧无有效用时':
    (savingManual?'正在确认':'确认成绩')+' · '+runnerLabel(target.runId)+' · '+elapsedText(elapsed)+' 秒';
  }else oneKeyButton.textContent='保存并采用'+label;
  oneKeyButton.title=reason||oneKeyButton.textContent;
 }
 const blocked=pendingZero||zeroChoice?(zeroBusy||savingManual?'正在保存，请稍候':''):frameBlock(zeroBusy||savingManual);
 zeroButton.disabled=zeroLoading||zeroEvidenceChanged||!!blocked;zeroButton.title=blocked||zeroIssue;
 zeroButton.textContent=zeroChoice?'确认用原选帧覆盖':pendingZero?'查询／重试开始画面':automaticBasis()?'手动固定时间基准':workspaceData?.phase==='mixedTeam'?'恢复自动对时':'从这一帧开始计算';
 acceptOtherZero.hidden=!zeroChoice;acceptOtherZero.disabled=zeroBusy;
}
function showZero(){
 if(workspaceData?.orderOnly){zeroStatus.textContent=zeroHistory.textContent="";return;}
 zeroStatus.textContent=zeroBusy?'正在保存开始画面…':zeroLoading?'正在读取开始画面…':zeroIssue||(automaticBasis()?'自动对时 · 保存时核对当前帧与 Timy3 起跑信号':!videoZero?'还没选开始画面。暂停在想要的位置，点击“从这一帧开始计算”。':`已保存开始画面（第${videoZero.version}次） · Timy3时间 ${deviceTimeText(videoZero.deviceUs)}${videoZero.deviceUs==null?' · 这段录像的时间还需要检查':' · 后面的时间从这张画面接着计算'}`);
 zeroHistory.textContent=!automaticBasis()&&zeroRows.length>1?`已保留${zeroRows.length}次设置，更改开始画面不会改动已确认成绩。`:'';
}
async function loadZeros(id:string,version:number){
 const request=zeroRequests.next(),isCurrent=()=>version===originalVersion&&zeroRequests.accepts(request);
 zeroLoading=true;showZero();updateManualButton();
 try{const rows=await responseJson(await fetch(`/api/native-view/recordings/${id}/zeros`,{cache:'no-store',signal:AbortSignal.timeout(10000)}));if(!isCurrent())return;
  zeroRows=rows;videoZero=rows.at(-1);zeroEvidenceChanged=false;
  const queued=pendingZero;
  if(queued&&rows.some((row:any)=>row.requestId===queued.requestId&&row.framePtsUs===queued.framePtsUs&&row.version===queued.expectedVersion+1))rememberZero();
  if(!zeroChoice)zeroIssue=pendingZero?'开始画面回执待确认，可查询或重试原请求':'';
  restoreZeroPosition();
 }catch(error){if(isCurrent())zeroIssue=`开始画面读取失败：${(error as Error).message}；请重新读取时间记录`;}
 finally{if(isCurrent()){zeroLoading=false;showZero();showOriginalTime(displayedSeconds??0);updateManualButton();}}
}
acceptOtherZero.addEventListener('click',()=>{
 if(!zeroChoice||zeroBusy)return;
 zeroChoice=undefined;rememberZero();zeroIssue='';showZero();showOriginalTime(displayedSeconds??0);updateManualButton();
});
zeroButton.addEventListener('click',async()=>{
 if(workspaceData?.phase==='mixedTeam'&&!pendingZero&&!zeroChoice){
  if(manualBasis){manualBasis=false;zeroIssue='';showZero();updateManualButton();return;}
  manualBasis=true;
 }
 await saveBasis();
});
async function saveBasis(automatic=false){
 if(zeroBusy||savingManual||zeroLoading||zeroEvidenceChanged||!pendingZero&&!zeroChoice&&frameBlock())return;
 const id=recordingId,version=originalVersion;
 const choice=zeroChoice;
 const presented=frameBlock()?undefined:currentPresentedPts();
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
  showCurrentZero(zero);rememberZero();if(!automatic)void loadManual(id,true);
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
}

// Resolve the finish frame against archived USB evidence, retaining the Timy3 start.
// The operator may move the playhead, change runners or open another clip while awaiting the receipt.
async function prepareBasis(target:ReturnType<typeof reviewTarget>){
 if(!automaticBasis())return true;
 const version=originalVersion;
 if(!matchesFinishBasis(videoZero,target,workspaceData.startEventId))await saveBasis(true);
 if(version!==originalVersion)return false;
 const current=reviewTarget();
 if(!automaticBasis()||!hostActive||monitorMode!=='review'||!original.paused||original.seeking||
    !sameOneKeyTarget({...target,zeroId:current.zeroId,zeroVersion:current.zeroVersion},current)){
  runnerStatus.textContent='画面或选手已变化，请核对后重新保存。';return false;
 }
 if(zeroIssue||pendingZero||zeroChoice||zeroEvidenceChanged||
    !matchesFinishBasis(videoZero,target,workspaceData.startEventId)){
  const reason=videoZero?.recordingId===target.recordingId && videoZero?.framePtsUs===target.framePtsUs &&
   !videoZero?.syncBounds && videoZero?.reason;
  zeroIssue=zeroIssue||(reason?`此帧对时未通过 · ${reason.split(' · ').at(-1)}`:'此帧对时未通过，请检查起跑信号或手动固定可靠基准。');
  showZero();return false;
 }
 return true;
}
async function responseJson(response:Response){
 const text=await response.text();let data:any;try{data=JSON.parse(text);}catch{}
 if(!response.ok)throw Object.assign(Error(data?.error??`保存请求失败（HTTP ${response.status}）`),{status:response.status,body:data});
 if(!data)throw Error('电脑没有返回有效保存确认');
 return data;
}

async function loadManual(id:string,preserveStatus=false,force=false){
 const request=workspaceRequests.next(),version=originalVersion,selection=selectionGeneration;
 const isCurrent=()=>workspaceRequests.accepts(request)&&originalVersion===version&&recordingId===id;
 try{
  const data=await responseJson(await fetch(`/api/native-view/recordings/${id}/reviews`,{cache:'no-store',signal:AbortSignal.timeout(10000)}));
  if(!isCurrent()||data.recordingId!==id)return;
  const signature=JSON.stringify(data);
  if(signature===workspaceSignature&&!force)return workspaceData;
  // Scheduled PK posts the complete order directly. It has no frame adoption queue.
  const [pending,operation,oneKey]=data.scheduled && data.orderOnly ? [[],undefined,undefined] : await Promise.all([pendingManualFor(id),pendingOperation(id),
   preserveStatus?undefined:readOneKey(id)]);
  if(!isCurrent())return;
  const heatChanged=workspaceData!=null&&workspaceData.heatId!==data.heatId;
  const restore=draftRestore;
  draftRestore=undefined;
  const recovered=recoverOneKey(oneKey,data);
  const selected=heatChanged?'':manualRunner.value||
   (selection===selectionGeneration&&(restore?.heatId==null||restore.heatId===data.heatId)?restore?.runner:'')||
   (recovered?.review?oneKey.runId:'');
  if(heatChanged)selectionGeneration++;
  workspaceSignature=signature;workspaceData=data;showZero();closingButton.disabled=!data.heatId;
  manualRunner.replaceChildren();
  for(const member of data.members){
   manualRunner.add(new Option(`${member.bib} · ${member.name} · ${stateText(member.status)}`,member.runId));
  }
  manualRunner.value=retainedRunner(data.members,selected);
  if(!manualRunner.value){
   if(selected)selectionGeneration++;
   runnerStatus.textContent=selected||heatChanged?'原选手已不在当前名单，请重新选择。':data.members.length?'请选择选手。':'这段录像尚无可选组员。';
  }
  queuedManual=pending;manualRows=data.reviews;pendingAdoption=operation;
  renderRoster();renderAdoption();manualHistory.replaceChildren();
  if(recovered){
   if(recovered.review)showSaveReceipt(recovered.review,oneKey.label);
   adoptionStatus.textContent=`${oneKey.label} · ${recovered.state}`;
   if(recovered.review&&manualRunner.value===oneKey.runId)selectSavedReview(recovered.review.requestId);
  }
  if(pending.length)(manualHistory.closest('details') as HTMLDetailsElement).open=true;
  for(const row of pending){
   const holder=document.createElement('p'),retry=document.createElement('button'),resolve=document.createElement('button');
   holder.textContent=`本机待发送 · ${data.members.find((m:any)=>m.runId===row.runId)?.bib??row.runId} · PTS ${row.framePtsUs}μs `;
   retry.textContent='重试这条记录';
   resolve.textContent='核对后按最新版本另存';
   const submit=(request:any)=>{
    if(savingManual||adopting||zeroBusy||!selectRunner(row.runId))return;
    void submitManual(request);
   };
   retry.onclick=()=>submit(row);
   resolve.onclick=()=>{
    const expectedVersion=Math.max(0,...manualRows.filter(r=>r.runId===row.runId).map(r=>r.version));
    submit({...row,replacesRequestId:row.requestId,requestId:crypto.randomUUID().replaceAll('-',''),expectedVersion});
   };
   holder.append(retry,resolve);manualHistory.append(holder);
  }
  for(const row of [...manualRows].reverse()){
   const line=document.createElement('p'),member=data.members.find((m:any)=>m.runId===row.runId);
   line.textContent=workspaceData.orderOnly?`${member?.bib??row.runId} · 过线帧 v${row.version} · PTS ${row.framePtsUs}μs`:`${member?.bib??row.runId} · 判读 v${row.version} · PTS ${row.framePtsUs}μs · Timy3 ${deviceTimeText(row.deviceUs)} · 用时 ${row.elapsedUs==null?'待核验':elapsedText(row.elapsedUs)+'秒'} · ${row.zeroVersion==null?'旧版逐帧映射':`固定基准 v${row.zeroVersion} · T₀ ${deviceTimeText(row.zeroDeviceUs)} · 片段 ${((row.relativeUs??0)/1e6).toFixed(6)}秒`} · ${row.reason}`;
   manualHistory.append(line);
  }
  return data;
 }catch(error){
  if(isCurrent()){
   if((error as {status?:number}).status===410){
    workspaceData=undefined;workspaceSignature='';manualRows=[];manualRunner.replaceChildren();
    pendingAdoption=undefined;queuedManual=[];manualHistory.replaceChildren();
    closingButton.disabled=true;selectionGeneration++;renderRoster();renderAdoption();
    runnerStatus.textContent='本组已删除，原片保留；请先在管理组次中恢复。';
    manualStatus.textContent=runnerStatus.textContent;
   }else runnerStatus.textContent='名单刷新失败，可重新打开录像重试。';
   if(!preserveStatus)manualStatus.textContent=(error as Error).message;
  }
 }finally{if(isCurrent())updateManualButton();}
}
function runnerLabel(runId:string){
 const member=workspaceData?.members.find((row:any)=>row.runId===runId);
 return member?`${member.bib} · ${member.name}`:runId;
}
let frameTimeLabel='待核验';
function runnerReference(runId:string){
 return finishReference(workspaceData?.results?.find((row:any)=>row.runId===runId));
}
function updateFinishButton(){
 const button=document.querySelector<HTMLButtonElement>('#photocell-frame')!;
 const ref=runnerReference(manualRunner.value);
 button.textContent=ref.label;
 button.title=ref.reason||ref.label+' (G)';
}
let orderedRuns:string[]=[], orderKey='',orderSaving=false;
function updateOrderProgress(){
 const eligible=workspaceData.members.filter((r:any)=>!['Dns','Dnf','Dsq'].includes(r.status)).length;
 document.querySelector('#heat-evidence')!.textContent='已选 '+orderedRuns.length+' / '+eligible+' 人';
}
function scheduledRoster(){
 const data=workspaceData;
 const key=recordingId+'-'+data.heatId+'-'+data.heatVersion;
 if(orderKey!==key){orderedRuns=[];orderKey=key;}
 updateOrderProgress();
 const incomplete=()=>orderedRuns.length<2||orderedRuns.length+penalties.length!==data.members.length;
 const penalties=data.members.filter((r:any)=>['Dns','Dnf','Dsq'].includes(r.status)).map((r:any)=>r.runId);
 const add=(label:string,action:()=>void,disabled=false)=>{
  const b=document.createElement('button');
  b.type='button';b.textContent=label;b.disabled=disabled||orderSaving;
  b.onclick=action;roster.append(b);return b;
 };
 for(const [i,r] of data.members.entries()){
  const rank=orderedRuns.indexOf(r.runId)+1;
  const penalty=penalties.includes(r.runId);
  const button=add(r.bib+' · '+r.name+(penalty?'　'+r.status.toUpperCase():''),()=>{
   if(!orderedRuns.includes(r.runId))orderedRuns.push(r.runId);
   renderRoster();
  },rank>0||penalty);
  if(rank){
   const place=document.createElement('span');
   place.className='pk-place';
   place.textContent='第 '+rank+' 名'+(data.advancing&&rank<=2?' · 拟晋级':'');
   button.append(place);
  }
  button.dataset.runId=r.runId;
  button.style.borderLeft='6px solid '+['#dc3741','#119654','#3367dc','#eac324'][i];
  button.style.opacity='1';
  button.setAttribute('aria-pressed',String(rank>0));
 }
 add('撤销',()=>{orderedRuns.pop();renderRoster();},!orderedRuns.length);
 add('重选',()=>{orderedRuns=[];renderRoster();},!orderedRuns.length);
 const id=recordingId;
 add(orderSaving?'保存中…':data.advancing?'确认名次并晋级':'确认名次并继续',async()=>{
  if(orderSaving||id!==recordingId||data!==workspaceData||incomplete())return;
  orderSaving=true;
  for(const button of roster.querySelectorAll('button'))button.disabled=true;
  try{
   const result=await responseJson(await fetch('/api/native-view/recordings/'+id+'/order',{
    method:'POST',headers:{'Content-Type':'application/json'},
    body:JSON.stringify({heatId:data.heatId,version:data.heatVersion,runs:[...orderedRuns,...penalties]}),
    signal:AbortSignal.timeout(15000)
   }));
   if(id===recordingId){
    orderedRuns=[];workspaceSignature='';
    roster.textContent='名次已保存　'+result.next;
   }
  }catch(e){
   if(id===recordingId){
    orderSaving=false;renderRoster();
    const error=document.createElement('p');error.textContent=String(e);roster.append(error);
   }
  }finally{orderSaving=false;}
 },incomplete()).classList.add('primary');

}
function renderRoster(){
 updateFinishButton();
 const selected=manualRunner.value;
 const focused=roster.contains(document.activeElement)?(document.activeElement as HTMLButtonElement).dataset.runId:undefined;
 roster.replaceChildren();
 reviewPanel.classList.toggle('scheduled-order',!!workspaceData?.scheduled);
 if(directFrameMode()&&displayedSeconds!=null)showOriginalTime(displayedSeconds);
 const rosterHeading=document.querySelector<HTMLElement>('.judging-roster>strong');
 if(rosterHeading)rosterHeading.textContent=workspaceData?.scheduled?'按过线顺序点选':workspaceData?.orderOnly?'过线名次':'本组判读名单';
 manualSave.hidden=!!workspaceData?.scheduled;
 if(workspaceData?.scheduled){scheduledRoster();return;}
 if(replayTitle){
  const r=replayNavigation;
  if(!r){roster.textContent='请检查组次及起跑记录';return;}
  const who=document.createElement('strong'),result=document.createElement('div');
  who.textContent=r.bib+' · '+r.name;
  const metric=(node:HTMLElement,label:string,value:string)=>{
   const title=document.createElement('small'),number=document.createElement('strong');
   node.classList.add('review-metric');title.textContent=label;number.textContent=value;
   node.append(title,number);
  };
  metric(result,'Timy3 原始用时',r.display!=null?r.display+' 秒':'待确认');
  const current=document.createElement('div');current.id='current-frame-time';
  metric(current,'当前画面用时',frameTimeLabel);
  roster.append(who,result,current);
  const check=r.check,message=document.createElement('small');
  if(check){
   const saved=document.createElement('button');
   const same=check.request.startId===r.start.eventId&&check.request.revision===r.revision;
   metric(saved,same?'复核用时':'历史复核',(check.elapsedUs/1e6).toFixed(3)+' 秒');
   saved.title='回到已保存的撞线帧';saved.id='qualification-saved';
   saved.onclick=()=>seekTo(check.request.framePtsUs/1e6);
   roster.append(saved);
  }
  message.textContent='历史录像仅供查看，正式成绩以 Timy3 为准';
  roster.append(message);
  return;
 }
 for(const row of workspaceData?judgingRoster(workspaceData):[]){
  const button=document.createElement('button'),status=document.createElement('small');
  button.type='button';button.dataset.runId=row.runId;button.dataset.state=row.state;
  if(document.body.classList.contains('timing-desk')){
   const index=workspaceData.members.findIndex((m:any)=>m.runId===row.runId);
   if(index>=0&&index<4)button.style.borderLeft='4px solid '+['#dc3741','#119654','#3367dc','#eac324'][index];
  }
  button.setAttribute('aria-pressed',String(row.runId===selected));
  const time=workspaceData.results.find((result:any)=>result.runId===row.runId)?.display;
  status.textContent=row.newReview?'有新判读待确认':row.state==='已采用'&&time!=null?`已采用 · ${time} 秒`:row.state;
  if(workspaceData?.orderOnly){
   const result=workspaceData.results.find((r:any)=>r.runId===row.runId);
   const rank=result?.rank;
   button.classList.toggle('placed',rank!=null);
   const tied=rank!=null&&workspaceData.results.some((r:any)=>r.runId!==row.runId&&r.rank===rank);
   status.textContent=rank==null?stateText(result?.state):((tied?'并列':'')+'第 '+rank+' 名');
  }
  button.append(document.createTextNode(`${row.bib} · ${row.name}`),status);
  button.onclick=()=>{selectRunner(row.runId);};roster.append(button);
  if(row.runId===focused)button.focus({preventScroll:true});
 }
}
function selectRunner(runId:string){
 if(!retainedRunner(workspaceData?.members??[],runId))return false;
 manualRunner.value=runId;updateFinishButton();selectionGeneration++;workspaceRequests.next();runnerStatus.textContent='';
 for(const button of roster.querySelectorAll('button')){
  const selected=button.dataset.runId===runId;
  button.setAttribute('aria-pressed',String(selected));
  if(selected){
   const visible=roster.getBoundingClientRect(),bounds=button.getBoundingClientRect();
   if(bounds.top<visible.top)roster.scrollTop+=bounds.top-visible.top;
   else if(bounds.bottom>visible.bottom)roster.scrollTop+=bounds.bottom-visible.bottom;
  }
 }
 updateManualButton();renderAdoption();scheduleDraft();
 return true;
}
manualRunner.addEventListener('change',()=>selectRunner(manualRunner.value));
bibInput.addEventListener('input',()=>{runnerStatus.textContent='';});
bibInput.addEventListener('keydown',e=>{
 if(e.key!=='Enter'||e.isComposing)return;
 e.preventDefault();
 const member=matchingRunner(workspaceData?.members??[],bibInput.value);
 if(!member||!selectRunner(member.runId)){
  runnerStatus.textContent='请输入完整且唯一的号码（保留前导零）。';return;
 }
 bibInput.value='';bibInput.blur();
});
closingDialog.addEventListener('close',()=>{closingRequests.next();});
closingDialog.addEventListener('keydown',event=>{if(event.key==='Escape')event.stopPropagation();});
closingButton.addEventListener('click',async()=>{
 const {heatId,recordingId:id}=selectionContext(),version=originalVersion,request=closingRequests.next();
 if(!heatId||closingDialog.open)return;
 const content=document.querySelector('#closing-content')!,title=document.querySelector('#closing-title')!;
 const current=()=>closingDialog.open&&closingRequests.accepts(request)&&version===originalVersion&&workspaceData?.heatId===heatId;
 title.textContent='本组收尾检查';content.textContent='正在读取本组收尾检查…';closingDialog.showModal();
 try{
  const check=await responseJson(await fetch(`/api/native-view/recordings/${id}/closing-check`,{cache:'no-store',signal:AbortSignal.timeout(15000)}));
  if(!current())return;
  if(check.recordingId!==id||check.heatId!==heatId)throw Error('录像所属组次已变化，请重新打开录像');
  title.textContent=`${check.name} · 本组收尾检查`;content.replaceChildren();
  for(const [label,rows]of closingSections(check)){
   const section=document.createElement('section'),heading=document.createElement('h3'),list=document.createElement('ul');
   heading.textContent=`${label} · ${rows.length}`;
   for(const text of rows){const item=document.createElement('li');item.textContent=text;list.append(item);}
   section.append(heading,list);content.append(section);
  }
 }catch(error){if(current())content.textContent=`收尾检查读取失败：${(error as Error).message}`;}
});
manualNote.addEventListener('input',scheduleDraft);
const newRequestId=()=>crypto.randomUUID().replaceAll('-','');
function manualRequest(target:ReturnType<typeof reviewTarget>){
 return {requestId:newRequestId(),runId:target.runId,framePtsUs:target.framePtsUs,
  expectedVersion:Math.max(0,...manualRows.filter(row=>row.runId===target.runId).map(row=>row.version)),
  note:manualNote.value,zeroId:workspaceData?.orderOnly?undefined:target.zeroId,zeroVersion:workspaceData?.orderOnly?undefined:target.zeroVersion};
}

function captureManual(request:ReturnType<typeof manualRequest>){
 const pts=request.framePtsUs;
 if(pts==null||currentPresentedPts()!==pts)throw Error('当前呈现帧与保存时间不一致，请重新定位。');
 const canvas=document.createElement('canvas');
 const context=canvas.getContext('2d');if(!context)throw Error('无法创建截图，请重新打开录像后重试');
 layoutOriginal(pts/1e6);drawUpright(canvas,context,original,appliedRotation);drawFinishLine(canvas,context,reviewLine);
 const image=canvas.toDataURL('image/jpeg',.85);
 if(!image.startsWith('data:image/jpeg;base64,'))throw Error('当前画面未能生成有效截图');
 return {...request,imageBase64:image.split(',')[1],displayRotation:appliedRotation,finishLine:reviewLine};
}

function revealReceipts(){
 if(document.body.classList.contains('timing-desk')){
  const area=document.querySelector<HTMLElement>('.judging-roster');
  if(area)area.scrollTop=area.scrollHeight;
  return;
 }
 // Fullscreen already pins both receipts inside the operation area.
 if(!document.querySelector('#replay-player')!.classList.contains('is-fullscreen'))
  document.querySelector('#judge-receipts')!.scrollIntoView({block:'nearest'});
}
function showSaveReceipt(receipt:any,label:string,cleanupError?:string){
 manualStatus.textContent=`${label} · 人工判读 v${receipt.version} 已保存 · PTS ${receipt.framePtsUs}μs`+
  (cleanupError?'；待发送记录清理未完成，重复提交不会新增版本':'');
 revealReceipts();
}
function selectSavedReview(requestId:string){
 const option=document.querySelector<HTMLSelectElement>('#adoption-review')!;
 if([...option.options].some(row=>row.value===requestId))option.value=requestId;
 renderAdoption();
}

async function performManualSave(target:ReturnType<typeof reviewTarget>,label:string,
 request:ReturnType<typeof manualRequest>,retry?:any,oneKey?:any){
 const id=target.recordingId,runId=target.runId;
 const result=await saveManual({request:retry,capture:()=>captureManual(request),
  keep:(row:any)=>keepManual(id,row,oneKey),
  submit:async(row:any)=>{
   const receipt=await responseJson(await fetch(`/api/native-view/recordings/${id}/reviews`,{
    method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(row),signal:AbortSignal.timeout(15000)
   }));
   if(!matchingSaveReceipt(id,row,receipt))throw Error('保存回执与本次选手、帧或基准不一致');
   return receipt;
  },
  acknowledge:async(row:any)=>{await acknowledgeManual(row.requestId);if(row.replacesRequestId)await acknowledgeManual(row.replacesRequestId);},
  onStage:(message:string)=>{manualStatus.textContent=message;}
 });
 if(result.saved){
  pendingCaptures.delete(captureKey(id,runId));
  queuedManual=queuedManual.filter(row=>row.requestId!==result.receipt.requestId&&row.requestId!==retry?.replacesRequestId);
  showSaveReceipt(result.receipt,label,result.cleanupError);
 }else{
  if(result.request)pendingCaptures.set(captureKey(id,runId),result.request);
  manualStatus.textContent=`${label} · 保存失败：${result.error}；${result.queued?'本次截图保留在待发送记录，可点击重试':result.request?'截图仍保留在此页面，尚未确认写入待发送记录，请勿关闭页面':'未生成截图，请按提示重新选帧或重试'}`;
 }
 return result;
}

manualSave.addEventListener('click',()=>void submitManual(retryForSelected()));
async function submitManual(retry?:any){
 if(savingManual||adopting||zeroBusy)return;
 updateManualButton();if(manualBlocked&&!retry){manualStatus.textContent=manualBlocked;return;}
 if(!retry&&automaticBasis()&&!await prepareBasis(reviewTarget()))return;
 const target=reviewTarget(),id=target.recordingId,runId=target.runId;
 if(retry&&retry.runId!==runId)return;
 workspaceRequests.next();savingManual=true;updateManualButton();renderAdoption();
 try{
  const result=await performManualSave(target,runnerLabel(runId),manualRequest(target),retry);
  if(result.saved||result.queued){
   const workspace=await loadManual(id,true,true);
   if(result.saved&&workspace&&target.selection===selectionGeneration&&runId===manualRunner.value)
    selectSavedReview(result.receipt.requestId);
   if(result.saved){
    manualStatus.textContent+=result.receipt.timingMethod==='video-order'?' · 已保存过线帧，名次按帧顺序更新':' · 正式成绩未自动改变';
    revealReceipts();
   }
  }
 }catch(error){manualStatus.textContent=`保存未完成：${(error as Error).message}；录像与已有判读保留`;}
 finally{savingManual=false;updateManualButton();renderAdoption();}
}

oneKeyToggle.addEventListener('click',()=>{
 if(savingManual||adopting)return;
 try{
  setOneKeyMode(localStorage,!oneKeyEnabled);
  oneKeyEnabled=!oneKeyEnabled;
  oneKeyToggle.setAttribute('aria-pressed',String(oneKeyEnabled));
  updateManualButton();
 }catch{runnerStatus.textContent='此设备无法保存一键模式设置，请使用两步判读。';}
});

oneKeyButton.addEventListener('click',()=>void submitOneKey());
async function submitOneKey(){
 const displayed=displayedOneKeyTarget;
 updateManualButton();
 if(workspaceData?.orderOnly||!canUseOneKey()||oneKeyButton.disabled||monitorMode!=='review')return;
 let target=reviewTarget();const id=target.recordingId,label=runnerLabel(target.runId);
 if(!displayed||!sameOneKeyTarget(displayed,target)){
  runnerStatus.textContent='所选选手或画面已改变，请核对按钮后再操作。';
  return;
 }
 if(automaticBasis()){
  if(!await prepareBasis(target))return;
  updateManualButton();if(oneKeyButton.disabled||!canUseOneKey())return;
  target=reviewTarget();
 }
 const member=workspaceData.results.find((row:any)=>row.runId===target.runId);
 const expectedElapsedUs=directFrameMode()&&target.framePtsUs!=null?
  replayDisplayTime(timing,undefined,target.framePtsUs/1e6).elapsedUs:undefined;
 const before=Object.freeze({...target,...manualRequest(target),label,expectedElapsedUs,adoptId:newRequestId(),
  expectedHeatVersion:workspaceData.heatVersion,expectedRevision:member.revision});
 workspaceRequests.next();savingManual=true;adoptionStatus.textContent='';updateManualButton();renderAdoption();
 try{
  const result=await saveAndAdopt({before,
   save:()=>performManualSave(target,label,before,undefined,before),
   current:()=>monitorMode==='review'&&hostActive&&canUseOneKey()&&original.paused&&!original.seeking?reviewTarget():undefined,
   adopt:async(operation:any,valid:()=>boolean)=>{
    adoptionStatus.textContent=`${label} · 正在采用已保存判读…`;
    revealReceipts();
    return sendAdoption(id,operation,valid);
   }
  });
  if(!result.saved.saved){
   if(result.saved.queued)await loadManual(id,true,true);
   return;
  }
  if(result.adopted){
   showAdoptionReceipt(label,result.operation,result.adopted);
   await refreshAfterAdoption(before,before.playback,result.operation,result.adopted.receipt,true);
  }else{
   adoptionStatus.textContent=`${label} · ${savedPending}：${result.error}`;
   revealReceipts();
   const workspace=await loadManual(id,true,true);
   if(workspace&&before.selection===selectionGeneration&&before.runId===manualRunner.value)
    selectSavedReview(result.saved.receipt.requestId);
   // Reconcile a lost receipt from authoritative results without advancing.
   if(workspace&&recoverOneKey(before,workspace)?.state==='已采用')
    adoptionStatus.textContent=`${label} · 已采用（本组成绩已核对）`;
  }
  revealReceipts();
 }catch(error){adoptionStatus.textContent=`一键操作未完成：${(error as Error).message}；请核对保存回执与本组成绩`;}
 finally{savingManual=false;renderAdoption();updateManualButton();}
}
async function loadTiming(id:string,version:number){
 const request=timingRequests.next(),isCurrent=()=>version===originalVersion&&timingRequests.accepts(request);
 timingIssue='';clockQuality.textContent='正在读取录像逐帧时间记录…';
 try{const response=await fetch(`/api/native-view/recordings/${id}/timing`,{cache:'no-store',signal:AbortSignal.timeout(10000)});if(!isCurrent())return;
  if(!response.ok)throw Error(`逐帧时间记录读取失败（HTTP ${response.status}），可点“重新读取录像时间”`);const loaded=await response.json();
  if(!isCurrent())return;timing=loaded;document.querySelector('#replay-player')!.classList.remove('timing-error');showOriginalTime(displayedSeconds??0);updateManualButton();
 }catch(error){if(isCurrent()){document.querySelector('#replay-player')!.classList.add('timing-error');timingIssue=(error as Error).message;clockQuality.textContent=timingIssue;updateManualButton();}}
}
document.querySelector('#reload-timing')!.addEventListener('click',()=>{if(!recordingId||zeroBusy||savingManual||adopting)return;timing=undefined;void loadTiming(recordingId,originalVersion);void loadZeros(recordingId,originalVersion);});
function showOriginalTime(seconds:number){
 const index=timing?.frames?.framePtsUs;
 const number=index?.length?frameAt(index,Math.round(seconds*1e6))+1:0;
 const gap=adjacentFrameGap(index,number-1,timing?.frames?.fps);
 const frameInfo=document.querySelector<HTMLElement>('#desk-frame')!;
 const positionText=(number?'第 '+number+' 帧  ·  ':'')+seconds.toFixed(3)+' 秒';
 frameInfo.textContent=gap?'#'+number+' · '+gap:positionText;
 frameInfo.title=gap?positionText+' · 请核对相邻画面':'';
 frameInfo.style.color=gap?'#b42318':'';
 layoutOriginal(seconds);
 const a=timing?.alignment,target=replayNavigation;
 const valid=target?.start&&a&&a.sessionId===target.sessionId&&(!a.start||a.start.eventId===target.start.eventId);
 const time=replayTitle
  ?replayDisplayTime(valid?{...timing,alignment:{...a,start:target.start}}:undefined,undefined,seconds)
  :replayDisplayTime(timing,automaticBasis()?undefined:videoZero,seconds);
 frameTimeLabel=time.elapsedUs==null?'待核验':elapsedText(time.elapsedUs)+' 秒';
 if(directFrameMode()){
  const beforeStart=time.deviceUs!=null&&a?.start&&time.deviceUs<a.start.deviceTimeUs;
  frameInfo.textContent='第 '+(number||'—')+' 帧 · '+(beforeStart?'起跑前':time.elapsedUs==null?'用时待核验':'用时 '+frameTimeLabel)+(gap?' · '+gap:'');
  frameInfo.title=positionText+' · Timy3 '+deviceTimeText(time.deviceUs);
 }
 const frameLabel=roster.querySelector('#current-frame-time strong');
 if(frameLabel&&frameLabel.textContent!==frameTimeLabel)frameLabel.textContent=frameTimeLabel;
 originalClock.textContent=`Timy3时间（参考）：${deviceTimeText(time.deviceUs)} · 本组用时：${time.elapsedUs==null?'待核验':elapsedText(time.elapsedUs)+'秒'}`;
 document.querySelector('#replay-time-hud')!.textContent=originalClock.textContent;
 clockQuality.textContent=timingIssue||`${time.index==null?'':`帧 ${time.index+1} · PTS ${time.ptsUs}μs · `}${time.reason}`;
 const base=directFrameMode()?0:(videoZero?.framePtsUs??0)/1e6;position.min=String((timing?.frames?.framePtsUs?.[0]??0)/1e6-base);position.max=String(Math.max(0,(timing?.frames?.framePtsUs?.at(-1)/1e6||original.duration||1)-base));position.value=String(seconds-base);
 if(replayTitle){
  relativeClock.textContent='录像位置：'+seconds.toFixed(3)+' 秒 · '+(time.elapsedUs!=null?'按本组 Timy3 起跑计算，当前帧时间仅供复核':valid?time.reason:'未找到同一会话的起跑记录，请核对组次');
  return;
 }
 relativeClock.textContent=`录像位置：${seconds.toFixed(3)}秒 · ${automaticBasis()?'自动对时 · 保存时核验':time.relativeUs==null?'还没选开始画面':'距开始画面：'+(time.relativeUs/1e6).toFixed(3)+'秒'}`;
}
async function openOriginal(row:any){
 if(savingManual||zeroBusy||adopting)return;
 const opening=originalOpens.next();
 try{await flushDraft();}catch{return;}
 if(!originalOpens.accepts(opening)||savingManual||zeroBusy||adopting)return;
 expandClips(false);frameTimeLabel='待核验';
 const version=++originalVersion;draftRestoring=true;draftRestore=undefined;selectionGeneration++;workspaceSignature='';workspaceData=undefined;closingDialog.close();closingButton.disabled=true;pendingAdoption=undefined;
 manualBasis=false;seekZeroOnOpen=true;videoZero=undefined;zeroRows=[];zeroIssue='';pendingZero=undefined;zeroChoice=undefined;zeroEvidenceChanged=false;zeroRejected=false;zeroBusy=false;timing=undefined;timingIssue='';recordingId=row.recordingId;displayReplay(row);try{pendingZero=JSON.parse(sessionStorage.getItem('obstacle-pending-zero:'+recordingId)??'null')??undefined;}catch{}displayedSeconds=undefined;controlledSeekTime=undefined;presentation.reset();queuedManual=[];manualStatus.textContent='';manualRows=[];manualRunner.replaceChildren();manualHistory.replaceChildren();manualNote.value='';bibInput.value='';runnerStatus.textContent='正在读取本组名单…';document.querySelector('#adoption-status')!.textContent='';renderRoster();renderAdoption();updateManualButton();setMonitorMode('review');
 try{const saved=await readDraft(recordingId);if(version!==originalVersion)return;draftRestore=saved;}catch(error){if(version===originalVersion)document.querySelector('#draft-status')!.textContent=`草稿读取未完成：${(error as Error).message}`;}
 if(version!==originalVersion)return;desiredSeekSeconds=draftRestore?.seconds;manualNote.value=draftRestore?.note??'';originalRotation=draftRestore?.rotation??'auto';originalZoom=draftRestore?.zoom??1;reviewLineOverride=typeof draftRestore?.finishLine==='number'?linePosition(draftRestore.finishLine):undefined;(document.querySelector('#original-rotation') as HTMLSelectElement).value=originalRotation;(document.querySelector('#original-zoom') as HTMLSelectElement).value=String(originalZoom);
 watchPresentedFrame();
 original.src=row.url;original.hidden=false;review.hidden=false;originalClock.textContent='正在读取该录像的时间记录…';document.querySelector('#replay-time-hud')!.textContent=originalClock.textContent;
 await Promise.all([loadManual(recordingId),loadZeros(recordingId,version),loadTiming(recordingId,version)]);
 if(version!==originalVersion)return;draftRestoring=false;draftRestore=undefined;scheduleDraft();
 if(adoptionStatus.textContent)revealReceipts();else if(!document.body.classList.contains('timing-desk'))original.scrollIntoView({behavior:'smooth',block:'center'});
}

const video=document.querySelector<HTMLVideoElement>('#preview')!,status=document.querySelector('#status')!,cadence=document.querySelector('#cadence')!,capture=document.querySelector('#capture')!;
const nativeImage=document.querySelector<HTMLImageElement>('#native-preview')!,original=document.querySelector<HTMLVideoElement>('#original')!,recordings=document.querySelector('#recordings')!,recordingStatus=document.querySelector('#recording-status')!;
let highFrameActive=false;
let closeHighFrameRate:(()=>void)|undefined;
function openHfr(){if(closeHighFrameRate)return;closeHighFrameRate=startHighFrameRate({onMetadata:(header:any)=>{phoneLine=linePosition(header.finishLine);if(liveLineOverride==null&&liveLine!==phoneLine){liveLine=phoneLine;layoutLiveLine();}},rotationOverride:()=>liveRotation,latency:document.querySelector('#live-latency'),canvas:document.querySelector('#hfr-preview'),status,cadence,onActive:(active:boolean)=>{highFrameActive=active;if(active){nativeImage.hidden=true;video.hidden=true;}}});}
let nativeURL='',nativeBusy=false,nativeActive=false,lastNative=0,archiveSignature='';
async function nativeFrame(){
 if(nativeBusy||peer||previewPaused||document.hidden||highFrameActive||!hostActive||monitorMode!=='live')return;nativeBusy=true;
 try{const response=await fetch('/api/native-view/preview',{cache:'no-store',signal:AbortSignal.timeout(2000)});
  if(response.status===200&&!peer&&!previewPaused&&hostActive&&monitorMode==='live'&&!highFrameActive){const blob=await response.blob();const url=URL.createObjectURL(blob);if(nativeURL)URL.revokeObjectURL(nativeURL);nativeURL=url;nativeImage.src=url;nativeImage.hidden=false;video.hidden=true;nativeActive=true;lastNative=performance.now();status.textContent='原生手机实时画面已连接 · 预览不参与计时';cadence.textContent='原生监看最高5fps · 优先保留高帧率原片';capture.textContent='停录后完整录像自动校验同步';}
  else if(nativeActive&&performance.now()-lastNative>2000){nativeImage.hidden=true;video.hidden=false;nativeActive=false;status.textContent='原生监看画面中断；录像状态见下方';}
 }catch{/* Existing browser WebRTC preview remains usable on older hosts. */}finally{nativeBusy=false;}
}
async function refreshRecordings(){
 const request=archiveRequests.next(),opening=originalOpens.current;
 try{const response=await fetch(`/api/native-view/recordings?reviewLibrary=1&limit=${libraryLimit}&heatId=${encodeURIComponent(libraryHeat)}`,{cache:'no-store',signal:AbortSignal.timeout(3000)});if(!response.ok)throw Error();const rows=await response.json();const issues=await fetch('/api/native-view/manifest-issues',{cache:'no-store',signal:AbortSignal.timeout(3000)}).then(r=>r.ok?r.json():[]).catch(()=>[]);if(!archiveRequests.accepts(request))return;const signature=JSON.stringify([rows,issues]);if(signature===archiveSignature)return;archiveSignature=signature;
  const matches=rows.filter((r:any)=>!libraryHeat||(r.heatId||r.replayHeatId)===libraryHeat);
  library.classList.toggle('needs-attention',issues.length>0||rows.some((r:any)=>!r.videoComplete||!(r.heatId||r.replayHeatId)));
  if(document.body.classList.contains('timing-desk'))document.body.classList.toggle('desk-choose-clip',matches.length!==1||!matches[0]?.videoComplete);
  const playing=matches.find((r:any)=>r.recordingId===recordingId);
  if(playing)displayReplay(playing);
  recordingStatus.textContent=libraryHeat?'本组 '+matches.length+' 段录像'+(rows.length>matches.length?'，另有未关联录像':''):rows.length?`共${rows.length}段录像，选择一段开始回放`:'还没有收到录像。手机停录后会自动传到这里。';recordings.replaceChildren();document.querySelector<HTMLButtonElement>('#load-more')!.hidden=rows.length<libraryLimit;
  if(issues.length){const details=document.createElement('details'),title=document.createElement('summary');title.textContent=`清单待处理 ${issues.length} 份 · 原录像保留`;details.append(title);for(const issue of issues){const line=document.createElement('p');line.textContent=`${issue.recordingId} · ${issue.directory} · ${issue.reason}`;details.append(line);}recordings.append(details);}
  const uploadLabels:Record<string,string>={'phone-saved':'手机已保存',queued:'电脑接收未齐',verifying:'已收齐校验中',confirmed:'电脑确认',unknown:'上传状态未知'};
  for(const row of rows){const item=document.createElement('div');item.className='recording-row';item.dataset.recordingId=row.recordingId;item.classList.toggle('selected-clip',row.recordingId===recordingId);const label=document.createElement('span');
   const receipt=row.upload?`${uploadLabels[row.upload.state]??uploadLabels.unknown} · 回执 ${row.upload.confirmedFiles.length}/${row.upload.requiredFiles}${row.upload.queue?` · ${({queued:'排队',uploading:'上传中',paused:'已暂停'} as Record<string,string>)[row.upload.queue]??'队列未知'}`:''}`:row.videoComplete?'录像已收到':'等待录像回执';
   label.textContent=`${row.name}${row.replayHeatId?' · 历史录像（只读）':''} · ${new Date(row.createdUtc).toLocaleString()} · ${receipt}`;item.append(label);
   if(row.videoComplete&&row.url){const button=document.createElement('button');button.textContent='回放录像';button.onclick=()=>void openOriginal(row).catch(e=>{document.querySelector('#draft-status')!.textContent=`打开录像未完成：${e.message}`;});item.append(button);}if(!row.heatId&&!row.replayHeatId&&row.videoComplete){const link=document.createElement('button');link.textContent='选择组次';link.onclick=()=>void associateRecording(row);item.append(link);}recordings.append(item);}
  const chosen=requestedClip?matches.find((r:any)=>r.recordingId===requestedClip):matches.length===1?matches[0]:undefined;
  if(libraryHeat&&monitorMode==='review'&&chosen?.videoComplete&&chosen.url&&originalOpens.accepts(opening)){
   requestedClip='';
   if(chosen.recordingId!==recordingId)await openOriginal(chosen);
  }
  if(!requestedClip&&!recordingId&&!draftRestoring&&(monitorMode==='review'||!document.body.classList.contains('timing-desk'))){const last=await readDraft('__last').catch(()=>undefined);const row=matches.find((r:any)=>r.recordingId===last?.recordingId);if(row&&!row.replayHeatId&&!recordingId&&archiveRequests.accepts(request)&&originalOpens.accepts(opening))void openOriginal(row).catch(()=>{});}
 }catch{if(archiveRequests.accepts(request))recordingStatus.textContent='录像列表暂时无法更新，正在重试';}
}
let peerSince=0,lastVideoFrame=0,rtcFrameCallback:number|undefined,previewPaused=false;
let ws:WebSocket|undefined,peer:RTCPeerConnection|undefined,viewerId='',generation='',queued:{generation:string;candidate:RTCIceCandidateInit}[]=[],last={frames:0,time:0},retry:ReturnType<typeof setTimeout>|undefined,revision=0;
function send(data:any){if(ws?.readyState===WebSocket.OPEN)ws.send(JSON.stringify(data));}
function clearPeer(){
 revision++;
 if(rtcFrameCallback!=null)video.cancelVideoFrameCallback(rtcFrameCallback);
 rtcFrameCallback=undefined;lastVideoFrame=peerSince=0;
 const old=peer;peer=undefined;old?.close();video.srcObject=null;generation='';queued=[];last={frames:0,time:0};cadence.textContent='接收帧率：等待画面';capture.textContent='手机采集：等待相机';}
async function receive(data:any){
 if(data.kind==='hello'){viewerId=data.viewerId;send({kind:'watch'});return;}
 if(data.kind==='status'){if(!nativeActive&&!highFrameActive){status.textContent=data.status;if(data.closed)clearPeer();}return;}
 if(data.viewerId!==viewerId)return;
 if(data.kind==='offer'){
  // Keep candidates that arrived before the offer, but never from another generation.
  const early=queued.filter(c=>c.generation===data.generation);clearPeer();generation=data.generation;queued=early;
  const current=new RTCPeerConnection({iceServers:[]});peer=current;const ticket=revision;peerSince=performance.now();
  status.textContent='正在建立视频连接…';
  current.onicecandidate=e=>{if(peer===current&&e.candidate)send({kind:'candidate',generation,candidate:e.candidate.toJSON()});};
  current.ontrack=e=>{
   if(peer!==current||e.track.kind!=='video')return;
   nativeActive=false;nativeImage.hidden=true;video.hidden=false;
   video.srcObject=e.streams[0]??new MediaStream([e.track]);
   const paint=()=>{
    if(peer!==current)return;
    if(!lastVideoFrame){status.textContent='实时画面已连接';layoutLiveLine();}
    lastVideoFrame=performance.now();
    rtcFrameCallback=video.requestVideoFrameCallback(paint);
   };
   rtcFrameCallback=video.requestVideoFrameCallback(paint);
   void video.play().catch(()=>{if(peer===current)status.textContent='点画面开始播放';});
  };
  current.onconnectionstatechange=()=>{
   if(peer!==current)return;
   if(current.connectionState==='failed'||current.connectionState==='disconnected')status.textContent='画面中断，正在重连';
   else if(!lastVideoFrame&&current.connectionState==='connected')status.textContent='已连接，等待相机画面';
  };
  await current.setRemoteDescription(data.description);if(peer!==current||revision!==ticket)return;
  for(const c of queued){if(peer!==current)return;await current.addIceCandidate(c.candidate);}queued=[];
  await current.setLocalDescription(await current.createAnswer());if(peer!==current)return;
  send({kind:'answer',generation,description:current.localDescription?.toJSON()});
 }else if(data.kind==='candidate'){
  if(peer?.remoteDescription&&generation===data.generation)await peer.addIceCandidate(data.candidate);
  else if(queued.length<64)queued.push({generation:data.generation,candidate:data.candidate});
 }else if(data.kind==='capture'&&data.transport==='webrtc'&&generation===data.generation){
  phoneLine=linePosition(data.finishLine);
  if(liveLineOverride==null){liveLine=phoneLine;layoutLiveLine();}
  capture.textContent='WebRTC · 预览目标 30 fps';
 }else if(data.kind==='capture')capture.textContent=`手机相机报告 ${data.fps??'未知'} fps · 目标 ${data.target??120} fps · 录像帧率录完核验`;
}
function connect(){
 if(previewPaused||!hostActive||monitorMode!=='live')return;
 clearTimeout(retry);const old=ws;ws=undefined;old?.close();clearPeer();viewerId='';
 if(!['127.0.0.1','localhost','[::1]'].includes(location.hostname)){status.textContent='请在计时电脑点击“手机实时画面”打开本机监看';return;}
 const socket=new WebSocket(`${location.protocol==='https:'?'wss:':'ws:'}//${location.host}/api/live-view/ws`);ws=socket;
 socket.onmessage=e=>{if(ws!==socket)return;void receive(JSON.parse(e.data).data).catch(error=>{status.textContent=`画面协商失败：${error.message}，可重新连接`;});};
 socket.onclose=()=>{if(ws!==socket)return;clearPeer();status.textContent='电脑监看连接已断开，正在重试';retry=setTimeout(connect,3000);};
 socket.onerror=()=>{if(ws===socket)status.textContent='本机预览连接失败';};
}
document.querySelector('#reconnect')!.addEventListener('click',()=>{closeLive();setMonitorMode('live');});video.addEventListener('click',()=>void video.play());
original.addEventListener('loadedmetadata',()=>{layoutOriginal(original.currentTime);restoreZeroPosition();position.max=String(Number.isFinite(original.duration)?original.duration:1);updateManualButton();});original.addEventListener('loadeddata',updateManualButton);original.addEventListener('error',()=>{manualStatus.textContent='录像无法解码，请重开录像并检查同步是否完整';updateManualButton();});
original.addEventListener('play',updateManualButton);original.addEventListener('pause',updateManualButton);
original.addEventListener('seeking',()=>{displayedSeconds=undefined;if(directFrameMode())document.querySelector('#desk-frame')!.textContent='正在定位…';updateManualButton();originalClock.textContent='正在定位画面与Timy3时间…';document.querySelector('#replay-time-hud')!.textContent=originalClock.textContent;});
function currentPresentedPts(){
 return presentation.savePts(timing?.frames?.framePtsUs,original.currentTime);
}
function watchPresentedFrame(){
 if(frameCallback!=null)original.cancelVideoFrameCallback(frameCallback);
 const version=originalVersion,generation=presentation.generation;
 const next=(_:number,frame:VideoFrameCallbackMetadata)=>{
  if(version!==originalVersion||generation!==presentation.generation)return;
  presentation.present(generation,frame.mediaTime);
  const exactPts=presentedFrame(timing?.frames?.framePtsUs,frame.mediaTime);
  const seconds=exactPts==null?frame.mediaTime:exactPts/1e6;
  if(original.paused&&displayedSeconds!==seconds)scheduleDraft();
  displayedSeconds=seconds;
  showOriginalTime(displayedSeconds);updateManualButton();
  frameCallback=original.requestVideoFrameCallback(next);
 };
 if(original.requestVideoFrameCallback)frameCallback=original.requestVideoFrameCallback(next);
}
function seekTo(seconds:number){
 if(!recordingId||original.readyState<1)return;
 seekZeroOnOpen=false;
 const pts=timing?.frames?.framePtsUs;
 const index=frameAt(pts,Math.round(seconds*1e6)),target=pts?.[index];
 original.pause();
 if(target!=null&&!original.seeking&&currentPresentedPts()===target)return;
 // Seek inside the frame interval so browser time rounding cannot pick its predecessor.
 const upcoming=pts?.[index+1];
 const time=target==null?seconds:(target+(upcoming==null?0:Math.floor((upcoming-target)/2)))/1e6;
 if(!original.seeking&&time===original.currentTime)return;
 playbackInteraction++;
 presentation.reset(target);controlledSeekTime=time;
 watchPresentedFrame();original.currentTime=time;
 originalClock.textContent='正在定位画面与Timy3时间…';
 document.querySelector('#replay-time-hud')!.textContent=originalClock.textContent;
 updateManualButton();
}
original.addEventListener('seeking',()=>{
 if(controlledSeekTime===original.currentTime)return;
 playbackInteraction++;
 const pts=timing?.frames?.framePtsUs;
 presentation.reset(pts?.[frameAt(pts,Math.round(original.currentTime*1e6))]);
 watchPresentedFrame();updateManualButton();
});
original.addEventListener('seeked',()=>{
 controlledSeekTime=undefined;scheduleDraft();
 // 'seeked' means the frame at currentTime is decoded and displayed.
 // Controlled seeks land inside the target frame's interval, so that
 // displayed frame is the expected one. Confirm it here instead of
 // depending solely on requestVideoFrameCallback, which can stall
 // when the compositor presents no new frame (e.g. headless
 // fullscreen); the callback still refines the exact media time
 // whenever it fires.
 const expected=presentation.expectedPts;
 if(expected!=null){presentation.present(presentation.generation,expected/1e6);displayedSeconds=expected/1e6;showOriginalTime(displayedSeconds);}
 watchPresentedFrame();updateManualButton();
 if(!original.requestVideoFrameCallback)showOriginalTime(original.currentTime);
});
original.addEventListener('timeupdate',()=>{if(!original.seeking&&!original.requestVideoFrameCallback)showOriginalTime(original.currentTime);});
position.addEventListener('input',()=>seekTo(Number(position.value)+(directFrameMode()?0:(videoZero?.framePtsUs??0)/1e6)));
function navigateFrames(delta:number,unit:'frames'|'seconds'){
 if(!recordingId)return;
 const pts=timing?.frames?.framePtsUs;
 const start=original.seeking?presentation.expectedPts:currentPresentedPts()??pts?.[frameAt(pts,Math.round(original.currentTime*1e6))];
 const target=stepFrame(pts,start,delta,unit);
 if(target!=null)seekTo(target/1e6);
}
for(const [id,delta,unit]of [
 ['previous-frame',-1,'frames'],['next-frame',1,'frames'],['back-ten',-10,'frames'],['forward-ten',10,'frames'],
 ['back-second',-1,'seconds'],['forward-second',1,'seconds']
]as const)document.querySelector('#'+id)!.addEventListener('click',()=>navigateFrames(delta,unit));
function locatePhotocell(runId:string){
 const blocked=(reason:string)=>{lastPhotocellReason=reason;return false;};
 const ref=runnerReference(runId);
 if(ref.reason||ref.deviceUs==null)return blocked(ref.reason||'缺少终点时间。');
 if(zeroLoading||zeroBusy||pendingZero||zeroChoice)return blocked('开始画面还在读取或保存，请稍后再定位。');
 if(zeroEvidenceChanged)return blocked('录像时间依据已更新，请先点“重新读取录像时间”并核对。');
 if(!automaticBasis()&&videoZero&&(videoZero.requestId!==workspaceData?.zeroId||videoZero.proof?.start?.eventId!==workspaceData?.startEventId))
  return blocked('开始画面或本组起跑已改变，请重新打开录像核对。');
 if(original.readyState<2)return blocked('录像画面还未加载完成，请稍后再定位。');
 const location=photocellLocation(timing,automaticBasis()?undefined:videoZero,ref.deviceUs,workspaceData?.startEventId??null);
 if(location.ptsUs==null)return blocked(ref.manual?location.reason.replace(/光电/g,"手动 STOP "):location.reason);
 if(location.ptsUs/1e6>=original.duration)return blocked('终点时间超出了这段录像的可播放范围，请核对原片。');
 seekTo(location.ptsUs/1e6);
 lastPhotocellReason=automaticBasis()?'已定位到'+(ref.manual?'手动 STOP':'光电')+'附近，请逐帧核对撞线画面。':ref.manual
  ? '已定位到手动 STOP 附近，仅供参考，请逐帧核对撞线画面。'+(location.beforeZero?'当前帧早于开始画面。':'')
  : location.beforeZero?'已定位到开始画面之前。请核对撞线画面；要计算成绩，先选择更早的开始画面。':
  location.method==='archived-clock'?'已按录像时钟定位到光电附近；请逐帧核对，并选择开始画面后保存成绩。':'已定位到光电附近，请逐帧核对撞线画面。';
 return true;
}
document.querySelector('#photocell-frame')!.addEventListener('click',async()=>{
 if(locatingPhotocell)return;
 if(reviewPanel.classList.contains('different-heat'))return;
 if(replayTitle)return;
 if(!recordingId||!manualRunner.value){runnerStatus.textContent='请先打开同组录像并选择一名选手，再点定位。';return;}
 if(adopting||savingManual){runnerStatus.textContent='正在保存判读或成绩，请完成后再定位。';return;}
 const before=selectionContext(),playback=playbackInteraction;
 const button=document.querySelector<HTMLButtonElement>('#photocell-frame')!;
 locatingPhotocell=true;button.disabled=true;runnerStatus.textContent='正在查找当前选手的终点画面…';
 try{
  const refreshed=await loadManual(before.recordingId,true);
  if(before.selection!==selectionGeneration||playback!==playbackInteraction||monitorMode!=='review')return;
  if(!refreshed){runnerStatus.textContent='名单暂未刷新，请稍后重试定位；当前画面已保留。';return;}
  locatePhotocell(before.runId);runnerStatus.textContent=lastPhotocellReason;
 }catch(error){runnerStatus.textContent=`终点定位未完成：${(error as Error).message}；当前画面已保留。`;}
 finally{locatingPhotocell=false;button.disabled=false;}
});
document.querySelector<HTMLSelectElement>('#playback-rate')!.addEventListener('change',event=>{
 const rate=Number((event.target as HTMLSelectElement).value);
 original.defaultPlaybackRate=rate;original.playbackRate=rate;
});
setInterval(()=>{
 if(!hostActive||monitorMode!=='live'||highFrameActive||previewPaused||document.hidden)return;
 const current=peer;
 if(!current){if(!nativeActive)send({kind:'watch'});return;}
 const age=performance.now()-(lastVideoFrame||peerSince);
 if(current.connectionState==='failed'||age>(lastVideoFrame?6500:12000)){
  status.textContent='未收到画面，正在重连';
  clearPeer();send({kind:'watch'});return;
 }
 if(lastVideoFrame&&age>2500)status.textContent='等待相机恢复';
 else if(lastVideoFrame&&age<1000)status.textContent='实时画面已连接';
 void current.getStats().then(stats=>{if(peer!==current)return;for(const r of stats.values())if(r.type==='inbound-rtp'&&r.kind==='video'){
 const frames=r.framesDecoded??0,time=r.timestamp;const fps=last.time>0?(frames-last.frames)*1000/(time-last.time):undefined;last={frames,time};
 cadence.textContent=`接收解码 ${fps==null?'采样中':fps.toFixed(1)+' fps'} · 丢帧 ${r.framesDropped??0}`;
 }}).catch(()=>{});},2000);
setInterval(()=>void nativeFrame(),200);setInterval(()=>void refreshRecordings(),2000);
window.addEventListener('pagehide',()=>{selectionGeneration++;void flushDraft().catch(()=>{});closeHighFrameRate?.();clearTimeout(retry);if(nativeURL)URL.revokeObjectURL(nativeURL);const old=ws;ws=undefined;old?.close();clearPeer();});beginLive();void refreshRecordings();void loadHeatFilter();setInterval(()=>void refreshLifecycle(),2000);setInterval(()=>void loadHeatFilter(),5000);setInterval(()=>{if(recordingId&&!savingManual&&!adopting&&!zeroBusy&&!draftRestoring&&!locatingPhotocell)void loadManual(recordingId,true);},3000);

function scheduleDraft(){if(draftRestoring||!recordingId)return;clearTimeout(draftTimer);draftTimer=setTimeout(()=>void flushDraft().catch(()=>{}),350);}
async function flushDraft(){clearTimeout(draftTimer);if(!recordingId||draftRestoring)return;const snapshot={heatId:workspaceData?.heatId,seconds:displayedSeconds??original.currentTime,runner:manualRunner.value,note:manualNote.value,mode:monitorMode,rotation:originalRotation,zoom:originalZoom,finishLine:reviewLineOverride};try{await saveDraft(recordingId,snapshot);document.querySelector('#draft-status')!.textContent='回放位置、号码与备注草稿已保留';}catch(error){document.querySelector('#draft-status')!.textContent=`草稿尚未确认保留：${(error as Error).message}；请勿关闭页面`;throw error;}}
function beginLive(){
 if(previewPaused){status.textContent='监看已暂停';return;}
 openHfr();
 if(!ws||ws.readyState>=WebSocket.CLOSING)connect();
}
function closeLive(){nativeActive=false;nativeImage.hidden=true;video.hidden=false;
 document.querySelector<HTMLCanvasElement>('#hfr-preview')!.hidden=true;closeHighFrameRate?.();closeHighFrameRate=undefined;highFrameActive=false;clearTimeout(retry);const old=ws;ws=undefined;old?.close();clearPeer();}
function setMonitorMode(mode:string){if(mode==='live'){requestedClip='';originalOpens.next();}if(mode!==monitorMode){selectionGeneration++;original.pause();}monitorMode=mode==='review'?'review':'live';
 document.body.classList.toggle('review-mode',monitorMode==='review');
 clipMenu.hidden=monitorMode!=='review';
 document.querySelector<HTMLButtonElement>('#switch-live')!.hidden=clipMenu.hidden;
 if(clipMenu.hidden)expandClips(false);
 (window as any).chrome?.webview?.postMessage({type:'viewedRecording',recordingId:monitorMode==='review'?recordingId||null:null});document.querySelector<HTMLElement>('#live-panel')!.hidden=monitorMode!=='live';document.querySelector<HTMLElement>('#review-panel')!.hidden=monitorMode!=='review';document.querySelector('h1')!.textContent=monitorMode==='live'?'手机实时画面':'录像回放';document.querySelector('#show-live')!.setAttribute('aria-pressed',String(monitorMode==='live'));document.querySelector('#show-review')!.setAttribute('aria-pressed',String(monitorMode==='review'));if(monitorMode==='live'&&hostActive){beginLive();}else closeLive();scheduleDraft();}
document.querySelector('#show-live')!.addEventListener('click',()=>setMonitorMode('live'));document.querySelector('#show-review')!.addEventListener('click',()=>setMonitorMode('review'));
(window as any).obstacleMonitor={setMode:setMonitorMode,setPreviewPaused:(paused:boolean)=>{
 if(previewPaused===paused)return;
 previewPaused=paused;
 if(paused){closeLive();status.textContent='监看已暂停';}
 else if(hostActive&&monitorMode==='live')beginLive();
},pause:()=>{if(hostActive)selectionGeneration++;hostActive=false;closeLive();original.pause();return flushDraft();},resume:()=>{hostActive=true;if(monitorMode==='live'){beginLive();}},saveDraft:flushDraft,checkpoint:()=>{(window as any).__draftCheckpoint=0;void flushDraft().then(()=>(window as any).__draftCheckpoint=1,()=>(window as any).__draftCheckpoint=-1);},setHeat:selectLibraryHeat};
document.querySelector('#zero-frame')!.addEventListener('click',()=>seekTo((videoZero?.framePtsUs??0)/1e6));
const replayFullscreen=setupReplayFullscreen(document.querySelector('#replay-player'),document.querySelector('#original-fullscreen'),()=>requestAnimationFrame(()=>layoutOriginal(displayedSeconds??original.currentTime)));
// Only the integrated timing desk supplies its own live/replay controls.
const livePanel=document.querySelector<HTMLElement>('#live-panel')!;
type DeskRow={Identity:string,Detail:string,Ink:string};
const deskMore=document.querySelector<HTMLButtonElement>('#desk-more')!;
function expandDeskHistory(open:boolean){
 reviewPanel.classList.toggle('desk-history',open);
 deskMore.setAttribute('aria-expanded',String(open));
 deskMore.textContent=open?'收起记录':'更多记录';
}
deskMore.onclick=()=>expandDeskHistory(!reviewPanel.classList.contains('desk-history'));
const deskList=document.createElement('aside');
deskList.id='desk-list';
livePanel.append(deskList);
const teamScores=document.createElement('section');
teamScores.id='desk-teams';
document.querySelector('.judging-roster')!.append(teamScores);
function deskCards(title:string,rows:DeskRow[]){
 const group=document.createElement('section'),heading=document.createElement('strong');
 heading.textContent=title;group.append(heading);
 for(const row of rows){
  const card=document.createElement('div'),name=document.createElement('strong'),result=document.createElement('small');
  name.textContent=row.Identity;result.textContent=row.Detail;
  if(/^第 \d+ 名/.test(row.Detail))card.classList.add('placed');
  if(row.Ink)card.style.borderLeft='4px solid '+row.Ink;
  card.append(name,result);group.append(card);
 }
 return group;
}
(window as any).obstacleMonitor.setRoster=(data:{heat:string,members:DeskRow[],totals:DeskRow[]}|null)=>{
 if(!data)return;
 deskList.replaceChildren(deskCards('本组选手',data.members));
 teamScores.replaceChildren();
 if(data.totals.length){
  deskList.append(deskCards('团体成绩',data.totals));
  teamScores.append(deskCards('团体成绩',data.totals));
 }
};
(window as any).obstacleMonitor.frame=(heat:string)=>{
 if(monitorMode!=='review'||!heat||playingHeat!==heat||original.seeking||original.readyState<2||
    reviewPanel.classList.contains('different-heat'))return null;
 original.pause();
 const pts=currentPresentedPts();
 if(pts==null)return null;
 const canvas=document.createElement('canvas'),ctx=canvas.getContext('2d');
 if(!ctx)return null;
 layoutOriginal(pts/1e6);
 drawUpright(canvas,ctx,original,appliedRotation);
 drawFinishLine(canvas,ctx,reviewLine);
 const jpeg=canvas.toDataURL('image/jpeg',.96).split(',')[1];
 return jpeg?{jpeg,pts}:null;
};
const pictureOptions=document.createElement('details');
pictureOptions.className='desk-options';
pictureOptions.innerHTML='<summary>画面设置</summary>';
const liveInputs=Array.from(livePanel.querySelectorAll(':scope > label'));
(window as any).obstacleMonitor.setDesk=(enabled:boolean)=>{
 document.body.classList.toggle('timing-desk',enabled);
 if(enabled){
  if(!pictureOptions.isConnected){
   pictureOptions.append(...liveInputs);
   livePanel.append(pictureOptions);
  }
 }else if(pictureOptions.isConnected){
  livePanel.prepend(...liveInputs);
  pictureOptions.remove();
 }
};
(window as any).obstacleMonitor.exitFullscreen=replayFullscreen.close;
original.addEventListener('dblclick',event=>{
 event.preventDefault();
 document.querySelector<HTMLButtonElement>('#original-fullscreen')?.click();
});
(window as any).obstacleMonitor.pickMember=(heat:string,run:string)=>{
 if(monitorMode!=='review'||playingHeat!==heat||workspaceData?.heatId!==heat||
    reviewPanel.classList.contains('different-heat')||savingManual||adopting||orderSaving)return false;
 const target=Array.from(roster.querySelectorAll('button')).find(b=>b.dataset.runId===run);
 if(!target||target.disabled||!target.getClientRects().length)return false;
 target.click();
 return true;
};
document.querySelector('#player-settings-toggle')!.addEventListener('click',()=>{
 const open=document.querySelector('#replay-player')!.classList.toggle('show-view-options');
 const button=document.querySelector('#player-settings-toggle')!;button.textContent=open?'收起设置':'画面设置';button.setAttribute('aria-expanded',String(open));
 requestAnimationFrame(()=>layoutOriginal(displayedSeconds??original.currentTime));
});
document.querySelector<HTMLSelectElement>('#original-zoom')!.addEventListener('change',e=>{originalZoom=Number((e.target as HTMLSelectElement).value);layoutOriginal(displayedSeconds??original.currentTime);scheduleDraft();});
document.addEventListener('keydown',e=>{
 if(reviewPanel.classList.contains('different-heat')||monitorMode!=='review'||!recordingId||e.altKey||e.ctrlKey||e.metaKey||e.isComposing||
    (e.target as HTMLElement)?.closest('input,textarea,select,[role="slider"],[contenteditable]')||
    document.querySelector('dialog[open]'))return;
 const key=e.key.toLowerCase();
 if(key==='arrowleft'||key==='arrowright'){
  e.preventDefault();navigateFrames((key==='arrowleft'?-1:1)*(e.shiftKey?10:1),'frames');
 }else if(key==='j'||key==='l'){
  e.preventDefault();navigateFrames(key==='j'?-1:1,'seconds');
 }else if(!workspaceData?.orderOnly&&(key==='g'||key==='home')){
  e.preventDefault();document.querySelector<HTMLButtonElement>(key==='g'?'#photocell-frame':'#zero-frame')!.click();
 }else if(key===' '&&!(e.target as HTMLElement)?.closest('button')){
  e.preventDefault();document.querySelector<HTMLButtonElement>('#original-play')!.click();
 }
});
async function loadHeatFilter(){
 const request=heatRequests.next();
 try{
  const rows:HeatOption[]=await responseJson(await fetch('/api/native-view/heats',{cache:'no-store',signal:AbortSignal.timeout(5000)}));
  if(!heatRequests.accepts(request))return;
  const signature=JSON.stringify(rows.map(r=>[r.id,r.name,r.hasStart,r.phase,r.sessionId]));
  if(signature!==heatSignature){
   heatSignature=signature;heatOptions=rows;
   heatFilter.replaceChildren(new Option('全部组次',''),...rows.map(r=>new Option(r.name,r.id)));
  }
  heatFilter.value=libraryHeat;
  if(!recordingId)document.querySelector('#replay-time-hud')!.textContent=rows.length?'请选择比赛录像':'资格赛仅用 Timy3 计时。PK 赛和混合团体赛在此判读。';
  if(libraryHeat&&!heatFilter.value)await selectLibraryHeat('');
 }catch{recordingStatus.textContent='组次筛选暂不可用，录像仍可回放';}
}
async function selectLibraryHeat(id:string,clip?:string){
 requestedClip=clip||'';
 if(document.body.classList.contains('timing-desk')){
  expandDeskHistory(false);
  document.body.classList.remove('desk-choose-clip');
  window.scrollTo(0,0);
 }
 expandClips(false);
 if(!id||playingHeat!==id){clipMenu.textContent='选择录像';clipMenu.title='';}
 libraryHeat=id;libraryLimit=50;archiveSignature='';heatFilter.value=id;
 if(id&&!heatFilter.value)void loadHeatFilter();
 if(recordingId&&id&&playingHeat!==id){
  original.pause();selectionGeneration++;
  reviewPanel.classList.add('different-heat');
  (window as any).chrome?.webview?.postMessage({type:'viewedRecording',recordingId:null});
 }else reviewPanel.classList.remove('different-heat');
 recordings.replaceChildren();recordingStatus.textContent='正在查找录像…';
 await refreshRecordings();
}
heatFilter.addEventListener('change',()=>void selectLibraryHeat(heatFilter.value));
document.querySelector('#load-more')!.addEventListener('click',()=>{libraryLimit+=50;archiveSignature='';void refreshRecordings();});
async function refreshLifecycle(){try{const rows=await responseJson(await fetch('/api/native-view/capture-states',{signal:AbortSignal.timeout(3000)}));const labels:any={starting:'启动中',recording:'录制中',stopping:'正在保存',saved:'手机已保存',failed:'录像失败，检查保留录像'};document.querySelector('#capture-lifecycle')!.textContent=rows.length?rows.slice(-3).map((r:any)=>`${labels[r.state]??r.state} · App ${r.appVersion}`).join('；'):'等待手机报告录像状态';}catch{document.querySelector('#capture-lifecycle')!.textContent='暂时联系不到手机，录像保存情况尚不清楚';}}
async function associateRecording(row:any){
 await loadHeatFilter();
 const options=heatOptions.filter(h=>(h.hasStart||h.orderOnly)&&h.sessionId===row.sessionId&&h.phase!=='qualification');
 const dialog=document.createElement('dialog'),select=document.createElement('select'),message=document.createElement('p');
 const save=document.createElement('button'),cancel=document.createElement('button');
 select.setAttribute('aria-label','录像关联组次');
 select.replaceChildren(new Option('请选择组次',''),...options.map(h=>new Option(h.name,h.id)));
 select.value=options.find(h=>h.id===libraryHeat)?.id??'';
 const update=()=>{
  save.disabled=!select.value;
  message.textContent=!options.length?'没有同一会话中已起跑的视频组次。资格赛仅用 Timy3。':
   '请核对录像和组次，正式判读关联后不可改组。';
 };
 select.onchange=update;update();
 save.textContent='确认关联';cancel.textContent='取消';cancel.onclick=()=>dialog.close();
 dialog.onclose=()=>dialog.remove();
 dialog.append('选择组次 ',select,message,cancel,save);document.body.append(dialog);dialog.showModal();
 save.onclick=async()=>{
  const heatId=select.value;if(!heatId)return;
  save.disabled=select.disabled=cancel.disabled=true;dialog.oncancel=e=>e.preventDefault();
  try{
   await responseJson(await fetch('/api/native-view/recordings/'+row.recordingId+'/associate',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({recordingId:row.recordingId,heatId,requestId:crypto.randomUUID().replaceAll('-',''),note:''}),signal:AbortSignal.timeout(10000)}));
   dialog.close();await selectLibraryHeat(heatId);
   if(recordingId===row.recordingId)await loadManual(recordingId,false,true);
  }catch(error){message.textContent=(error as Error).message;save.disabled=select.disabled=cancel.disabled=false;dialog.oncancel=null;}
 };
}
function selectedReviewFrame(){
 const chosen=manualRows.find(row=>row.requestId===reviewSelector.value&&row.runId===manualRunner.value);
 const pts=timing?.frames?.framePtsUs;
 if(!chosen||!Number.isSafeInteger(chosen.framePtsUs)||pts?.[frameAt(pts,chosen.framePtsUs)]!==chosen.framePtsUs||
    chosen.framePtsUs/1e6>=original.duration)return undefined;
 return chosen;
}
function renderAdoption(){
 const select=reviewSelector,previous=select.value;select.replaceChildren();
 const rows=manualRows.filter(r=>r.runId===manualRunner.value).reverse();for(const r of rows){const o=document.createElement('option');o.value=r.requestId;o.textContent=`第${r.version}次 · ${r.elapsedUs==null?'时间待检查':elapsedText(r.elapsedUs)+'秒'}`;select.append(o);}if([...select.options].some(o=>o.value===previous))select.value=previous;
 const member=workspaceData?.results?.find((r:any)=>r.runId===manualRunner.value),chosen=rows.find(r=>r.requestId===select.value);
 const adopt=document.querySelector<HTMLButtonElement>('#adopt-review')!;
 adopt.disabled=adopting||savingManual||!!pendingAdoption||!chosen||chosen.elapsedUs==null||chosen.precisionEligible===false||chosen.timingMethod!=='fixed-zero-pts-v1'||['dns','dnf','dsq','cancelled'].includes(member?.state)||member?.adopted?.reviewId===chosen.requestId;
 document.querySelector<HTMLButtonElement>('#revoke-review')!.disabled=adopting||savingManual||!!pendingAdoption||member?.source!=='manual-video';
 document.querySelector<HTMLButtonElement>('#restore-manual-runner')!.disabled=adopting||savingManual||!!pendingAdoption||!['dns','dnf','dsq','cancelled'].includes(member?.state);
 document.querySelector<HTMLButtonElement>('#adopt-manual-backup')!.disabled=adopting||savingManual||!!pendingAdoption||member?.backupElapsedUs==null||['dns','dnf','dsq','cancelled'].includes(member?.state);
 for(const id of ['retry-adoption','archive-adoption']){
  const button=document.querySelector<HTMLButtonElement>('#'+id)!;
  button.hidden=!pendingAdoption;button.disabled=adopting||savingManual;
 }
 const groupReview=workspaceData?.phase==='knockout'||workspaceData?.phase==='mixedTeam';
 heatJudgingStatus.hidden=!groupReview;
 reviewFrameButton.hidden=!groupReview;
 reviewFrameButton.disabled=savingManual||adopting||zeroBusy||original.readyState<1||!selectedReviewFrame();
 adopt.textContent=groupReview?'确认采用用时':'确认成绩';
 document.querySelector('#replay-heat')!.textContent=replayTitle||workspaceData?.heatName||'录像回放';
 document.querySelector('#adoption-heading')!.textContent=workspaceData?.orderOnly?'PK 过线名次':groupReview?'本组计时记录':'本组成绩';
 const rankHeading=document.querySelector<HTMLElement>('#time-rank-heading')!;
 rankHeading.hidden=groupReview&&!workspaceData?.orderOnly;
 rankHeading.textContent=workspaceData?.orderOnly?'名次':'用时排名';
 if(groupReview){
  const todo=workspaceData.reviewList.filter((row:any)=>row.state==='待判').length;
  const unconfirmed=workspaceData.reviewList.filter((row:any)=>row.state==='待采用').length;
  if(workspaceData.scheduled)updateOrderProgress();
  else document.querySelector('#heat-evidence')!.textContent=`待判 ${todo} 人 · 待确认 ${unconfirmed} 人`;
 }
 const body=document.querySelector('#manual-results')!;
 body.replaceChildren();
 const resultRows=[...(workspaceData?.results??[])];
 if(workspaceData?.orderOnly)resultRows.sort((a,b)=>(a.rank??Infinity)-(b.rank??Infinity));
 for(const r of resultRows){
  const tr=document.createElement('tr');
  const values=[`${r.bib} · ${r.name}`];
  if(workspaceData.orderOnly)values.push(r.rank??'—',stateText(r.state),r.rank?'按过线帧判定':'待核对');
  else{
  if(!groupReview)values.push(r.rank??'—');
  values.push(r.display??'—',`${sourceLabels[r.source]??r.source} · ${stateText(r.state)}`,
   r.adopted&&r.latestReview!==r.adopted.reviewId?'有新判读待确认':r.state==='confirmed'?'已采用用时':'—');
  }
  for(const value of values){
   const td=document.createElement('td');td.textContent=String(value);tr.append(td);
  }
  body.append(tr);
 }
}
reviewSelector.addEventListener('change',renderAdoption);
reviewFrameButton.addEventListener('click',()=>{
 const chosen=selectedReviewFrame();
 if(!chosen||reviewFrameButton.disabled)return;
 seekTo(chosen.framePtsUs/1e6);
});
async function sendAdoption(id:string,operation:any,valid?:()=>boolean){
 if(!valid)pendingAdoption=operation;
 await keepOperation(id,operation);
 pendingAdoption=operation;
 renderAdoption();
 // The browser can change selection while IndexedDB is finishing the write.
 if(valid&&!valid()){
  await acknowledgeOperation(operation.requestId);
  pendingAdoption=undefined;
  throw Error('所选选手或画面已改变，请重新核对');
 }
 let receipt;
 try{
  receipt=await responseJson(await fetch(`/api/native-view/heats/${operation.command.heatId}/manual-results/${operation.action}`,{
   method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(operation.command),signal:AbortSignal.timeout(120000)
  }));
 }catch(error){
  // A definite conflict is preserved for audit and can be resolved with the
  // two-step controls. An uncertain response keeps the immutable retry.
  if(valid&&(error as {status?:number}).status===409){
   try{await keepOperation(id,{...operation,state:'archived'});pendingAdoption=undefined;}
   catch{/* The durable original remains available for explicit resolution. */}
  }
  throw error;
 }
 if(operation.action==='adopt'&&!matchingAdoptionReceipt(operation,receipt,id))
  throw Error('采用回执与本次判读不一致');
 pendingAdoption=undefined;
 let cleanupError=false;
 try{await acknowledgeOperation(operation.requestId);}catch{cleanupError=true;}
 return {receipt,cleanupError};
}
function showAdoptionReceipt(label:string,operation:any,{receipt,cleanupError}:Awaited<ReturnType<typeof sendAdoption>>){
 const groupReview=workspaceData?.phase==='knockout'||workspaceData?.phase==='mixedTeam';
 const bound=directFrameMode()&&operation.proof?.zeroId===videoZero?.requestId?videoZero?.syncBounds?.predictionUs:null;
 const precision=bound!=null&&bound>0&&bound<=2500?(bound<=1500?'对时 A 级':'对时 B 级'):'精度待检验';
 const adoptedText=groupReview?'已确认采用用时':'已确认成绩，计时排名已更新';
 adoptionStatus.textContent=label+' · '+(operation.action==='adopt'?`${adoptedText}（${precision}） · 成绩 v${receipt.revision}`:
  operation.action==='revoke'?'已撤销人工视频成绩，历史与录像保留':
  operation.action==='restore'?'已明确恢复选手为待核对；请重新判读并确认成绩':'已明确采用独立光电备份成绩');
 if(cleanupError)adoptionStatus.textContent+='；电脑里的发送记录稍后会整理，重复点击不会重复记成绩';
 revealReceipts();
}
async function refreshAfterAdoption(before:ReturnType<typeof selectionContext>,playbackBefore:number,
 operation:any,receipt:any,advance:boolean){
 const workspace=await loadManual(before.recordingId,true,true);
 if(workspace&&advance&&monitorMode==='review'&&hostActive){
  const next=nextRunnerAfterAdoption({before,current:selectionContext(),workspace,operation,receipt});
  if(next&&selectRunner(next.runId)){
   manualNote.value='';
   if(playbackBefore!==playbackInteraction||!locatePhotocell(next.runId))
    runnerStatus.textContent='已保留当前画面，请核对下一位的撞线帧。';
   adoptionStatus.textContent+=`；下一位 ${next.bib} · ${next.name}`;
  }
 }else if(!workspace)adoptionStatus.textContent+='；本组名单尚未刷新';
}
async function submitAdoption(action:string,retryOriginal=false){
 if(adopting||savingManual||zeroBusy||retryOriginal&&!pendingAdoption||!retryOriginal&&pendingAdoption)return;
 const before=selectionContext(),playbackBefore=playbackInteraction,id=before.recordingId;
 const member=workspaceData?.results?.find((row:any)=>row.runId===before.runId);
 workspaceRequests.next();adopting=true;updateManualButton();
 try{
  let operation=pendingAdoption;
  if(!retryOriginal){
   if(!member||!before.heatId)throw Error('缺少本组号码或成绩状态，请重新读取录像');
   const requestId=newRequestId(),reviewId=action==='restore'||action==='backup'?'':action==='revoke'?member.adopted?.reviewId:
    document.querySelector<HTMLSelectElement>('#adoption-review')!.value;
   operation={requestId,action,state:'queued',command:{requestId,heatId:before.heatId,runId:member.runId,
    expectedHeatVersion:workspaceData.heatVersion,expectedRevision:member.revision,reviewId,note:manualNote.value}};
  }
  renderAdoption();
  const label=runnerLabel(operation.command.runId);
  adoptionStatus.textContent=`${label} · 正在确认成绩，请稍候…`;
  const outcome=await sendAdoption(id,operation);
  showAdoptionReceipt(label,operation,outcome);
  await refreshAfterAdoption(before,playbackBefore,operation,outcome.receipt,!retryOriginal);
 }catch(error){adoptionStatus.textContent=`确认未完成：${(error as Error).message}；原记录保留，请核对后重试`;}
 finally{adopting=false;renderAdoption();updateManualButton();}
}
document.querySelector('#adopt-review')!.addEventListener('click',()=>void submitAdoption('adopt'));
document.querySelector('#revoke-review')!.addEventListener('click',()=>void submitAdoption('revoke'));
document.querySelector('#retry-adoption')!.addEventListener('click',()=>void submitAdoption('',true));
document.querySelector('#archive-adoption')!.addEventListener('click',async()=>{
 if(adopting||savingManual||!pendingAdoption)return;
 const id=recordingId,operation=pendingAdoption,status=document.querySelector('#adoption-status')!;
 workspaceRequests.next();adopting=true;renderAdoption();updateManualButton();
 try{
  await keepOperation(id,{...operation,state:'archived'});pendingAdoption=undefined;
  await loadManual(id,true,true);status.textContent='原记录已保留，请重新核对选手和画面后确认';
 }catch(error){status.textContent=`请求仍保留：${(error as Error).message}`;}
 finally{adopting=false;renderAdoption();updateManualButton();}
});

document.querySelector('#restore-manual-runner')!.addEventListener('click',()=>void submitAdoption('restore'));document.querySelector('#adopt-manual-backup')!.addEventListener('click',()=>void submitAdoption('backup'));

function layoutOriginal(seconds:number){
 const w=original.videoWidth,h=original.videoHeight;if(!w||!h)return;
 const pts=timing?.frames?.framePtsUs?.[frameAt(timing?.frames?.framePtsUs,Math.round(seconds*1e6))]??Math.round(seconds*1e6);
 appliedRotation=displayRotation(frameRotation(timing?.frames,pts),originalRotation);
 const size=rotatedSize(w,h,appliedRotation),stage=document.querySelector<HTMLElement>('#video-stage')!,surface=document.querySelector<HTMLElement>('#original-surface')!;
 stage.style.overflow=originalZoom>1?'auto':'hidden';
 // Fit the unzoomed picture before allocating the remaining width to judging.
 const fit=originalZoom===1 && stage.clientHeight ? Math.ceil(stage.clientHeight*size.width/size.height)+'px':'100%';
 const picture=stage.parentElement!;
 if(picture.style.getPropertyValue('--pk-fit')!==fit)picture.style.setProperty('--pk-fit',fit);
 const scale=Math.min(stage.clientWidth/size.width,stage.clientHeight/size.height)*originalZoom;
 surface.style.width=`${size.width*scale}px`;surface.style.height=`${size.height*scale}px`;
 original.style.width=`${w*scale}px`;original.style.height=`${h*scale}px`;original.style.transform=`translate(-50%,-50%) rotate(${appliedRotation}deg)`;original.dataset.rotation=String(appliedRotation);
 reviewLine=reviewLineOverride??recordedLine(timing?.frames,pts);const line=document.querySelector<HTMLElement>('#original-finish-line')!;line.style.left=`${reviewLine*100}%`;updateLineControls('original',reviewLine);
}
document.querySelector<HTMLSelectElement>('#live-rotation')!.addEventListener('change',e=>{liveRotation=(e.target as HTMLSelectElement).value;layoutLiveLine();});
document.querySelector<HTMLSelectElement>('#original-rotation')!.addEventListener('change',e=>{originalRotation=(e.target as HTMLSelectElement).value;layoutOriginal(displayedSeconds??original.currentTime);scheduleDraft();});
new ResizeObserver(()=>layoutOriginal(displayedSeconds??original.currentTime)).observe(document.querySelector('#video-stage')!);
document.querySelector('#original-play')!.addEventListener('click',()=>{if(original.paused)void original.play().catch(e=>{manualStatus.textContent=`播放未开启：${e.message}`;});else original.pause();});
original.addEventListener('play',()=>{
 playbackInteraction++;presentation.reset(undefined);watchPresentedFrame();
 document.querySelector('#original-play')!.textContent='暂停';updateManualButton();
});
original.addEventListener('pause',()=>{document.querySelector('#original-play')!.textContent='播放';updateManualButton();});

function updateLineControls(kind:string,value:number){
 (document.querySelector('#'+kind+'-line-position') as HTMLInputElement).value=String(Math.round(value*1000));
 document.querySelector('#'+kind+'-line-label')!.textContent=`${(value*100).toFixed(1)}%`;
 document.querySelector('#'+kind+'-finish-line')!.setAttribute('aria-valuenow',String(Math.round(value*1000)));
}
function layoutLiveLine(){
 const stage=document.querySelector<HTMLElement>('.stage')!,canvas=document.querySelector<HTMLCanvasElement>('#hfr-preview')!;
 const w=!canvas.hidden?canvas.width:!nativeImage.hidden?nativeImage.naturalWidth:video.videoWidth;
 const h=!canvas.hidden?canvas.height:!nativeImage.hidden?nativeImage.naturalHeight:video.videoHeight;
 const degrees=liveRotation==='auto'?0:Number(liveRotation);
 const swap=canvas.hidden&&nativeImage.hidden&&degrees%180!==0;
 if(canvas.hidden&&nativeImage.hidden){
  video.style.transform='rotate('+degrees+'deg)';
  video.style.width=swap?stage.clientHeight+'px':'100%';
  video.style.height=swap?stage.clientWidth+'px':'100%';
 }
 const rect=imageFitRect(stage.clientWidth,stage.clientHeight,swap?h:w,swap?w:h),line=document.querySelector<HTMLElement>('#live-finish-line')!;
 line.style.left=`${rect.left+rect.width*liveLine}px`;line.style.top=`${rect.top}px`;line.style.height=`${rect.height}px`;updateLineControls('live',liveLine);
}
function setLine(kind:string,value:number){value=linePosition(Math.max(0,Math.min(1,value)));if(kind==='live'){liveLineOverride=value;liveLine=value;layoutLiveLine();}else{reviewLineOverride=value;layoutOriginal(displayedSeconds??original.currentTime);scheduleDraft();}}
const linePresets=document.querySelector<HTMLSelectElement>('#line-presets')!;
const linePresetName=document.querySelector<HTMLInputElement>('#line-preset-name')!;
const linePresetKey='obstacle-finish-line-presets';
function readLinePresets():Map<string,number>{
 const entries=JSON.parse(localStorage.getItem(linePresetKey)??'[]');
 return new Map(Array.isArray(entries)?entries.filter(entry=>Array.isArray(entry)&&typeof entry[0]==='string'&&
  Number.isFinite(entry[1])&&entry[1]>=0&&entry[1]<=1):[]);
}
function showLinePresets(){
 linePresets.replaceChildren(new Option('套用场地预设',''));
 for(const name of readLinePresets().keys())linePresets.add(new Option(name,name));
}
function presetIssue(error:unknown){runnerStatus.textContent=`场地预设操作失败：${(error as Error).message}`;}
try{showLinePresets();}catch(error){presetIssue(error);}
linePresets.addEventListener('change',()=>{
 if(!linePresets.value)return;
 try{
  const preset=readLinePresets().get(linePresets.value);
  if(preset==null)throw Error('找不到此场地预设');
  linePresetName.value=linePresets.value;setLine('original',preset);runnerStatus.textContent=`已套用场地预设：${linePresets.value}`;
 }catch(error){presetIssue(error);}
 finally{linePresets.value='';}
});
document.querySelector('#save-line-preset')!.addEventListener('click',()=>{
 try{
  const name=linePresetName.value.trim();
  if(!recordingId||!original.videoWidth||!name)throw Error('请先打开录像并输入场地名称');
  const presets=readLinePresets();
  // reviewLine is already normalized to the width of the upright recording.
  presets.set(name,reviewLine);localStorage.setItem(linePresetKey,JSON.stringify([...presets]));
  showLinePresets();runnerStatus.textContent=`已保存场地预设：${name}`;
 }catch(error){presetIssue(error);}
});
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
