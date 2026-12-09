export function manualBlockReason({recordingId,runner,seconds,seeking,paused,ready,width,height,pts,saving}){
 if(saving)return '正在保存撞线画面，请稍候…';
 if(!recordingId)return '请先打开要复核的录像';
 if(!Array.isArray(pts)||!pts.length)return '录像的逐帧时间还没读到，请点“重新读取录像时间”';
 if(!runner)return '此录像没有可选号码：请核对录像所属组次，或选择已关联比赛的录像';
 if(!ready||!width||!height)return '录像画面还没准备好，请稍候';
 if(!paused)return '请先暂停录像，再保存当前撞线帧';
 if(seeking||!Number.isFinite(seconds))return '正在定位所选帧，请等待画面更新';
 return '';
}
export function selectedNativePts(pts,seconds){
 if(!Array.isArray(pts)||!pts.length||!Number.isFinite(seconds))throw Error('还没读到这张画面的时间，请等待画面更新后再保存');
 const target=Math.round(seconds*1e6);let low=0,high=pts.length;
 while(low<high){const mid=(low+high)>>1;if(pts[mid]<=target)low=mid+1;else high=mid;}
 const value=pts[low-1];if(!Number.isSafeInteger(value)||value<0)throw Error('当前画面没有对应的录像帧，请重新定位');return value;
}
export function matchingSaveReceipt(recordingId,request,receipt){
 return receipt?.requestId===request.requestId&&receipt.recordingId===recordingId&&
  receipt.runId===request.runId&&receipt.framePtsUs===request.framePtsUs&&
  receipt.version===request.expectedVersion+1&&(receipt.zeroId??null)===(request.zeroId??null)&&
  (receipt.zeroVersion??null)===(request.zeroVersion??null);
}
// Every stage, including canvas capture, is inside the same error boundary.
export async function saveManual({request,capture,keep,submit,acknowledge,onStage=(_text)=>{}}){
 let current=request,queued=false,receipt;
 try{
  if(!current){onStage('正在读取所选画面并生成截图…');current=await capture();}
  onStage('正在将截图保存到电脑里…');await keep(current);queued=true;
  onStage('正在提交电脑并等待保存确认…');receipt=await submit(current);
 }catch(error){return {request:current,queued,saved:false,error:error?.message??String(error)};}
 try{await acknowledge(current);}catch(error){return {request:current,queued:true,saved:true,receipt,cleanupError:error?.message??String(error)};}
 return {request:current,queued:false,saved:true,receipt};
}
