// Keep the existing video and controls together; never replace the playing element.
export function setupReplayFullscreen(player,toggle,onChange=()=>{}){
 let fallback=false,lastHostState;
 const isOpen=()=>document.fullscreenElement===player||fallback;
 function refresh(){const open=isOpen();player.classList.toggle('is-fullscreen',open);toggle.textContent=open?'退出全屏':'全屏查看';toggle.setAttribute('aria-pressed',String(open));
  if(lastHostState!==open){lastHostState=open;globalThis.chrome?.webview?.postMessage({type:'replayFullscreen',open});}onChange(open);}
 async function close(){if(document.fullscreenElement===player)await document.exitFullscreen();fallback=false;refresh();}
 toggle.addEventListener('click',async()=>{
  if(isOpen()){await close();return;}
  // The desktop host owns the real window. Avoid a second browser fullscreen
  // mode that could exit itself while the host moves the view into its root.
  if(globalThis.chrome?.webview){fallback=true;refresh();return;}
  try{if(!player.requestFullscreen)throw Error('unavailable');await player.requestFullscreen();}
  catch{fallback=true;}
  refresh();
 });
 document.addEventListener('fullscreenchange',refresh);
 document.addEventListener('keydown',e=>{if(e.key==='Escape'&&fallback){e.preventDefault();void close();}});
 refresh();return {close,isOpen};
}
