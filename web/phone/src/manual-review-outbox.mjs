function open(){return new Promise((resolve,reject)=>{const r=indexedDB.open('obstacle-native-desktop-reviews',1);r.onupgradeneeded=()=>r.result.createObjectStore('pending',{keyPath:'requestId'});r.onsuccess=()=>resolve(r.result);r.onerror=()=>reject(r.error);});}
async function transaction(mode,action){const db=await open();try{return await new Promise((resolve,reject)=>{const tx=db.transaction('pending',mode),request=action(tx.objectStore('pending'));tx.oncomplete=()=>resolve(request?.result);tx.onerror=()=>reject(tx.error);tx.onabort=()=>reject(tx.error);});}finally{db.close();}}
export function keepManual(recordingId,request){return transaction('readwrite',store=>store.put({...request,recordingId}));}
export function acknowledgeManual(id){return transaction('readwrite',store=>store.delete(id));}
export async function pendingManualFor(recordingId){return (await transaction('readonly',store=>store.getAll())).filter(r=>r.recordingId===recordingId);}
