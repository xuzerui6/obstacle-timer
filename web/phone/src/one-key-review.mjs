import {matchingSaveReceipt} from './manual-save.mjs';

const modeKey='obstacle-one-key-review';
export const savedPending='已保存，待采用';

export function oneKeyMode(storage){
 try{return storage.getItem(modeKey)==='on';}catch{return false;}
}

export function setOneKeyMode(storage,enabled){
 storage.setItem(modeKey,enabled?'on':'off');
}

export function sameOneKeyTarget(before,current){
 return !!current&&['recordingId','heatId','runId','selection','playback','framePtsUs','zeroId','zeroVersion']
  .every(key=>before[key]===current[key]);
}

export async function saveAndAdopt({before,save,current,adopt}){
 const saved=await save();
 if(!saved.saved)return {saved};
 const valid=()=>sameOneKeyTarget(before,current());
 try{
  if(!matchingSaveReceipt(before.recordingId,before,saved.receipt))
   throw Error('保存回执与锁定判读不一致');
  if(!valid())throw Error('所选选手或画面已改变，请重新核对');
  if(saved.receipt.precisionEligible===false||saved.receipt.elapsedUs==null||saved.receipt.timingMethod!=='fixed-zero-pts-v1')
   throw Error('判读时间待核验，请重新核对');
  if(before.expectedElapsedUs!==undefined&&saved.receipt.elapsedUs!==before.expectedElapsedUs)
   throw Error('核验用时与显示不符，请复核该帧');
  const {adoptId,heatId,runId,expectedHeatVersion,expectedRevision,requestId:reviewId,note}=before;
  const proof={framePtsUs:before.framePtsUs,zeroId:before.zeroId,zeroVersion:before.zeroVersion};
  const operation={requestId:adoptId,action:'adopt',state:'queued',proof,
   command:{requestId:adoptId,heatId,runId,expectedHeatVersion,expectedRevision,reviewId,note}};
  return {saved,operation,adopted:await adopt(operation,valid)};
 }catch(error){
  return {saved,state:savedPending,error:error?.message??String(error)};
 }
}

// Recovery is a read of authoritative workspace data. Queued operations remain explicit controls.
export function recoverOneKey(before,workspace){
 if(!before||before.recordingId!==workspace.recordingId||before.heatId!==workspace.heatId)return;
 const review=workspace.reviews.find(row=>matchingSaveReceipt(before.recordingId,before,row));
 if(!review)return {state:'保存尚未确认'};
 const result=workspace.results.find(row=>row.runId===before.runId);
 const adopted=result?.adopted;
 if(result?.state==='confirmed'&&adopted?.recordingId===before.recordingId&&
    adopted.reviewId===review.requestId&&adopted.framePtsUs===review.framePtsUs&&
    adopted.zeroId===review.zeroId&&adopted.zeroVersion===review.zeroVersion)
  return {review,state:'已采用'};
 return {review,state:savedPending};
}
