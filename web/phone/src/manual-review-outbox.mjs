function open(){return new Promise((resolve,reject)=>{let expired=false;const timer=setTimeout(()=>{expired=true;reject(Error('本机保存队列打开超时，请关闭其他旧监看页后重试'));},8000);let r;
 try{r=indexedDB.open('obstacle-native-desktop-reviews',1);}catch(error){clearTimeout(timer);reject(error);return;}
 r.onupgradeneeded=()=>{if(!r.result.objectStoreNames.contains('pending'))r.result.createObjectStore('pending',{keyPath:'requestId'});};
 r.onsuccess=()=>{clearTimeout(timer);if(expired)r.result.close();else{r.result.onversionchange=()=>r.result.close();resolve(r.result);}};
 r.onerror=()=>{clearTimeout(timer);reject(r.error);};r.onblocked=()=>{clearTimeout(timer);expired=true;reject(Error('本机队列被旧监看页占用，请关闭旧页后重试；原记录保留'));};});}
async function transaction(mode,action){const db=await open();try{return await new Promise((resolve,reject)=>{const tx=db.transaction('pending',mode);let request;const timer=setTimeout(()=>{try{tx.abort();}catch{}reject(Error('本机保存队列操作超时，尚未确认保存'));},8000);
 try{request=action(tx.objectStore('pending'));}catch(error){clearTimeout(timer);reject(error);return;}
 tx.oncomplete=()=>{clearTimeout(timer);resolve(request?.result);};tx.onerror=()=>{clearTimeout(timer);reject(tx.error);};tx.onabort=()=>{clearTimeout(timer);reject(tx.error??Error('本机保存操作中止'));};});}finally{db.close();}}
export function keepManual(recordingId,request){return transaction('readwrite',store=>store.put({...request,recordingId}));}
export function acknowledgeManual(id){return transaction('readwrite',store=>store.delete(id));}
export async function pendingManualFor(recordingId){return (await transaction('readonly',store=>store.getAll())).filter(r=>r.recordingId===recordingId);}
