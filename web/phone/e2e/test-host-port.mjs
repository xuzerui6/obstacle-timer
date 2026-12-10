import {execFile} from 'node:child_process';
import {promisify} from 'node:util';
import {createServer} from 'node:net';

export function excludedRanges(text){
 return text.split(/\r?\n/).flatMap(line=>{
  const match=/^\s*(\d+)\s+(\d+)(?:\s+\*)?\s*$/.exec(line);
  if(!match)return [];
  const first=Number(match[1]),last=Number(match[2]);
  return first>0&&last>=first&&last<=65535?[[first,last]]:[];
 });
}
export function selectPortPair(used,ranges,choose=()=>20000+Math.floor(Math.random()*40000)){
 const unavailable=port=>used.has(port)||ranges.some(([first,last])=>port>=first&&port<=last);
 for(let attempt=0;attempt<2000;attempt++){
  const port=choose();
  if(port>0&&port<65535&&!unavailable(port)&&!unavailable(port+1))return port;
 }
 throw Error('No available adjacent test ports');
}
export async function freePortPair(){
 if(process.platform==='win32'){
  // Windows excludes additional TCP ranges even when netstat shows no listener.
  // Avoid binding/releasing probes: local security probes can leave TIME_WAIT.
  const exec=promisify(execFile),options={windowsHide:true,timeout:10000};
  const [{stdout:connections},...reserved]=await Promise.all([
   exec('netstat.exe',['-ano'],options),
   exec('netsh.exe',['interface','ipv4','show','excludedportrange','protocol=tcp'],options),
   exec('netsh.exe',['interface','ipv6','show','excludedportrange','protocol=tcp'],options)
  ]);
  const used=new Set(connections.split(/\r?\n/).flatMap(line=>{
   const match=/^\s*TCP\s+\S+:(\d+)\s/.exec(line);return match?[Number(match[1])]:[];
  }));
  return selectPortPair(used,reserved.flatMap(row=>excludedRanges(row.stdout)));
 }
 for(let attempt=0;attempt<50;attempt++){
  const first=createServer(),second=createServer();
  const listen=(server,port)=>new Promise((resolve,reject)=>{server.once('error',reject);server.listen(port,'127.0.0.1',()=>resolve(server.address().port));});
  const close=server=>new Promise(resolve=>server.listening?server.close(resolve):resolve());
  try{const port=await listen(first,0);if(port>=65535)continue;await listen(second,port+1);return port;}
  catch{/* Try another OS-selected pair. */}
  finally{await Promise.all([close(first),close(second)]);}
 }
 throw Error('No available adjacent test ports');
}
