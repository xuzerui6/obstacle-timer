/**
 * @template T
 * @param {Promise<T>} promise
 * @param {number} timeoutMs
 * @param {string} message
 * @param {(value:T)=>void} [onLate]
 * @returns {Promise<T>}
 */
export function cameraTimeout(promise,timeoutMs,message,onLate=undefined){
 return new Promise((resolve,reject)=>{
  let settled=false;
  const timer=setTimeout(()=>{settled=true;reject(new Error(message));},timeoutMs);
  Promise.resolve(promise).then(value=>{
   if(settled){onLate?.(value);return;}settled=true;clearTimeout(timer);resolve(value);
  },error=>{if(settled)return;settled=true;clearTimeout(timer);reject(error);});
 });
}
export function cameraError(error,target,purpose){
 if(error?.name==='OverconstrainedError')return `浏览器无法提供${target}fps${purpose==='preview'?'预览':'录像'}；未开始录像。可先用普通预览，120fps录像要求保留`;
 if(error?.name==='NotAllowedError')return 'Safari相机权限未允许；请检查地址栏的网站相机权限，再重试';
 if(error?.name==='NotReadableError')return '相机暂时不可用或被其他页面占用；请停止其他页面的相机后重试';
 return error?.message??String(error);
}
