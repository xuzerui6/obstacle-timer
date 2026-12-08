// Keep the existing video and controls together; never replace the playing element.
export function setupReplayFullscreen(player,toggle,onChange=()=>{}){
 let fallback=false;
 const isOpen=()=>document.fullscreenElement===player||fallback;
 function refresh(){const open=isOpen();player.classList.toggle('is-fullscreen',open);toggle.textContent=open?'退出全屏':'全屏查看';toggle.setAttribute('aria-pressed',String(open));onChange(open);}
 async function close(){if(document.fullscreenElement===player)await document.exitFullscreen();fallback=false;refresh();}
 toggle.addEventListener('click',async()=>{
  if(isOpen()){await close();return;}
  try{if(!player.requestFullscreen)throw Error('unavailable');await player.requestFullscreen();}
  catch{fallback=true;}
  refresh();
 });
 document.addEventListener('fullscreenchange',refresh);
 document.addEventListener('keydown',e=>{if(e.key==='Escape'&&fallback){e.preventDefault();void close();}});
 refresh();return {close,isOpen};
}
