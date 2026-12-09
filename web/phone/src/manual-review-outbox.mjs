function open(){return new Promise((resolve,reject)=>{let expired=false;const timer=setTimeout(()=>{expired=true;reject(Error('电脑保存记录打开超时，请关闭其他旧页面后重试'));},8000);let r;
 try{r=indexedDB.open('obstacle-native-desktop-reviews',2);}catch(error){clearTimeout(timer);reject(error);return;}
 r.onupgradeneeded=()=>{for(const [name,keyPath] of [['pending','requestId'],['drafts','id'],['operations','requestId']])if(!r.result.objectStoreNames.contains(name))r.result.createObjectStore(name,{keyPath});};
 r.onsuccess=()=>{clearTimeout(timer);if(expired)r.result.close();else{r.result.onversionchange=()=>r.result.close();resolve(r.result);}};
 r.onerror=()=>{clearTimeout(timer);reject(r.error);};r.onblocked=()=>{clearTimeout(timer);expired=true;reject(Error('另一张旧页面正在使用保存记录，请关闭旧页后重试；记录保留'));};});}
async function transaction(mode,action,name='pending'){const db=await open();try{return await new Promise((resolve,reject)=>{const tx=db.transaction(name,mode);let request;const timer=setTimeout(()=>{try{tx.abort();}catch{}reject(Error('电脑保存记录等待超时，还没确认保存成功'));},8000);
 try{request=action(tx.objectStore(Array.isArray(name)?name[0]:name),tx);}catch(error){clearTimeout(timer);tx.abort();reject(error);return;}
 tx.oncomplete=()=>{clearTimeout(timer);resolve(request?.result);};tx.onerror=()=>{clearTimeout(timer);reject(tx.error);};tx.onabort=()=>{clearTimeout(timer);reject(tx.error??Error('本机保存操作中止'));};});}finally{db.close();}}
const oneKeyRecordId=recordingId=>'one-key:'+recordingId;
export function keepManual(recordingId,request,oneKey=null){
 return transaction('readwrite',(store,tx)=>{
  if(oneKey){
   const drafts=tx.objectStore('drafts');
   drafts.put({...oneKey,id:oneKeyRecordId(recordingId)});
   drafts.put({id:'__last',recordingId});
  }
  return store.put({...request,recordingId});
 },oneKey?['pending','drafts']:'pending');
}
export function readOneKey(recordingId){return readDraft(oneKeyRecordId(recordingId));}
export function acknowledgeManual(id){return transaction('readwrite',store=>store.delete(id));}
export async function pendingManualFor(recordingId){return (await transaction('readonly',store=>store.getAll())).filter(r=>r.recordingId===recordingId);}

export function saveDraft(id,draft){return transaction('readwrite',store=>{store.put({...draft,id});store.put({id:'__last',recordingId:id});},'drafts');}
export function readDraft(id){return transaction('readonly',store=>store.get(id),'drafts');}
export function keepOperation(recordingId,operation){return transaction('readwrite',store=>store.put({...operation,recordingId}),'operations');}
export function acknowledgeOperation(id){return transaction('readwrite',store=>store.delete(id),'operations');}
export async function pendingOperation(recordingId){return (await transaction('readonly',store=>store.getAll(),'operations')).find(r=>r.recordingId===recordingId&&r.state!=='archived');}
