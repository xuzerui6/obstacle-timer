export function requestGeneration() {
 let current=0;
 return {get current(){return current;},next:()=>++current,accepts:(generation)=>generation===current};
}

export function retainedRunner(members, runId) {
 return members.some(member=>member.runId===runId) ? runId : '';
}

export function matchingRunner(members, bib) {
 const matches=members.filter(member=>member.bib===bib);
 return matches.length===1 ? matches[0] : undefined;
}

export function closingSections(check) {
 const runners=state=>check.reviewList.filter(row=>row.state===state).map(row=>`${row.bib} · ${row.name}`);
 return [
  ['待判',runners('待判')],['待采用 / 待复核',runners('待采用')],
  ['未匹配光电',check.unmatchedFinishes],['证据不完整',check.evidenceGaps]
 ];
}

export function judgingRoster({members,reviewList,results}) {
 const todo=new Map(reviewList.map(row=>[row.runId,row.state]));
 const standings=new Map(results.map(row=>[row.runId,row]));
 return members.flatMap(member=>{
  const result=standings.get(member.runId);
  const state=todo.get(member.runId)??(result?.state==='confirmed'?'已采用':undefined);
  return state?[{...member,state,newReview:state==='待采用'&&!!result?.adopted}]:[];
 });
}

export function matchingAdoptionReceipt(operation,receipt,recordingId) {
 const {command,proof}=operation;
 return operation.action==='adopt'&&receipt?.requestId===command.requestId&&
  receipt.manualVideo?.reviewId===command.reviewId&&receipt.manualVideo?.recordingId===recordingId&&
  (!proof||receipt.manualVideo.framePtsUs===proof.framePtsUs&&receipt.manualVideo.zeroId===proof.zeroId&&
   receipt.manualVideo.zeroVersion===proof.zeroVersion)&&
  receipt.revision===command.expectedRevision+1;
}

export function nextRunnerAfterAdoption({before,current,workspace,operation,receipt}) {
 const command=operation.command;
 if(!matchingAdoptionReceipt(operation,receipt,before.recordingId)||command.runId!==before.runId||
    before.recordingId!==current.recordingId||before.heatId!==current.heatId||
    before.selection!==current.selection||before.runId!==current.runId||
    command.heatId!==before.heatId||workspace?.heatId!==before.heatId||
    workspace.recordingId!==before.recordingId||!Number.isSafeInteger(workspace.heatVersion)||
    workspace.heatVersion<=command.expectedHeatVersion)return undefined;
 const adopted=workspace.results.find(row=>row.runId===command.runId);
 if(adopted?.revision!==receipt.revision||adopted.adopted?.reviewId!==command.reviewId||
    adopted.adopted?.recordingId!==before.recordingId||adopted.latestReview!==command.reviewId)return undefined;
 const roster=judgingRoster(workspace),index=roster.findIndex(row=>row.runId===command.runId);
 if(index<0||roster[index].state!=='已采用')return undefined;
 // Continue in roster order, wrapping once to catch earlier unjudged entries.
 return [...roster.slice(index+1),...roster.slice(0,index)].find(row=>row.state==='待判');
}
