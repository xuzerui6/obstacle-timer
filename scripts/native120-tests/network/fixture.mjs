// Local TLS + v4 text-WebSocket fixture. No external service, real device data,
// account, certificate, or signing identity is used by this test.
import https from 'node:https';
import {readFileSync,writeFileSync,mkdirSync} from 'node:fs';
import {createHash} from 'node:crypto';
import {execFileSync} from 'node:child_process';
const folder=process.argv[2];mkdirSync(folder,{recursive:true});
writeFileSync(`${folder}/openssl.cnf`,'[req]\ndistinguished_name=dn\nx509_extensions=ext\nprompt=no\n[dn]\nCN=127.0.0.1\n[ext]\nsubjectAltName=IP:127.0.0.1\nbasicConstraints=critical,CA:TRUE\nkeyUsage=critical,digitalSignature,keyEncipherment,keyCertSign\nextendedKeyUsage=serverAuth\n');
execFileSync('openssl',['req','-x509','-newkey','rsa:2048','-nodes','-keyout',`${folder}/key.pem`,'-out',`${folder}/root.pem`,'-days','1','-config',`${folder}/openssl.cnf`],{stdio:'ignore'});
execFileSync('openssl',['x509','-in',`${folder}/root.pem`,'-outform','DER','-out',`${folder}/root.der`]);
const now=()=>Number(process.hrtime.bigint()/1000n)+2000000,base=now();
let session='fixture-session-1',sequence=0,textSyncs=0,binarySyncs=0;
const clients=new Set();
const clock=()=>({id:`anchor-${++sequence}`,sessionId:session,deviceId:'fixture-timy',connectionId:'fixture-usb',source:'simulation',raw:'TIMY: synthetic',hostUs:now(),deviceTimeUs:43200000000+now()-base});
const state=()=>({sessionId:session,protocol:4,timyOnline:true,currentHeat:{heat:{id:'fixture-heat',sessionId:session,name:'synthetic',state:'running',start:{eventId:'start',deviceId:'fixture-timy',connectionId:'fixture-usb',source:'simulation',raw:'C0 synthetic',deviceTimeUs:43199000000,hostUs:base-1000000}}},deviceClock:clock()});
function send(socket,type,data,opcode=1){
 const body=Buffer.from(JSON.stringify({type,data}));
 const head=body.length<126?Buffer.from([0x80|opcode,body.length]):Buffer.from([0x80|opcode,126,body.length>>8,body.length&255]);
 if(!socket.destroyed)socket.write(Buffer.concat([head,body]));
}
const server=https.createServer({key:readFileSync(`${folder}/key.pem`),cert:readFileSync(`${folder}/root.pem`)},(req,res)=>{
 let body='';req.on('data',part=>body+=part);req.on('end',()=>{
  res.setHeader('Content-Type','application/json');
  if(req.url==='/api/pair'){
   if(JSON.parse(body).secret!=='fixture-secret'){res.statusCode=403;return res.end(JSON.stringify({error:'fixture bad secret'}));}
   return res.end(JSON.stringify({token:'fixture-token',sessionId:session,protocol:4}));
  }
  if(req.url==='/test/restart'){session='fixture-session-2';for(const socket of clients)send(socket,'state',state());return res.end('{}');}
  if(req.url==='/test/stats')return res.end(JSON.stringify({textSyncs,binarySyncs}));
  res.statusCode=404;res.end('{}');
 });
});
server.on('upgrade',(req,socket)=>{
 if(req.url!=='/api/ws'||req.headers.authorization!=='Bearer fixture-token'){socket.end('HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\n\r\n');return;}
 const key=createHash('sha1').update(req.headers['sec-websocket-key']+'258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
 socket.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${key}\r\n\r\n`);
 clients.add(socket);send(socket,'state',state());
 const timer=setInterval(()=>send(socket,'deviceClock',{sessionId:session,reading:clock()}),200);
 socket.on('close',()=>{clearInterval(timer);clients.delete(socket);});socket.on('error',()=>{});
 let pending=Buffer.alloc(0);
 socket.on('data',chunk=>{
  pending=Buffer.concat([pending,chunk]);
  while(pending.length>=2){
   const opcode=pending[0]&15,masked=(pending[1]&128)!==0;let length=pending[1]&127,offset=2;
   if(length===126){if(pending.length<4)return;length=pending.readUInt16BE(2);offset=4;}
   if(length===127){socket.destroy();return;}
   if(!masked||pending.length<offset+4+length)return;
   const mask=pending.subarray(offset,offset+4);offset+=4;
   const body=Buffer.from(pending.subarray(offset,offset+length));for(let i=0;i<body.length;i++)body[i]^=mask[i%4];pending=pending.subarray(offset+length);
   if(opcode===8){socket.end(Buffer.from([0x88,2,3,232]));return;}
   if(opcode===9){socket.write(Buffer.concat([Buffer.from([0x8a,body.length]),body]));continue;}
   if(opcode!==1&&opcode!==2)continue;
   if(opcode===1)textSyncs++;else binarySyncs++;
   const {type,data}=JSON.parse(body.toString());if(type==='sync')send(socket,'sync',{...data,t2:now(),t3:now(),sessionId:session,proof:'synthetic-proof'});
  }
 });
});
server.listen(0,'127.0.0.1',()=>writeFileSync(`${folder}/port.txt`,String(server.address().port)));
