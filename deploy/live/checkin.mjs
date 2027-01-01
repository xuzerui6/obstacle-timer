import {DatabaseSync} from 'node:sqlite'
import {readFileSync} from 'node:fs'
import {join} from 'node:path'
import {createHash,randomBytes,randomInt,timingSafeEqual} from 'node:crypto'
import {exportPhotos} from './photo-export.mjs'

const random=()=>randomBytes(16).toString('hex')
const text=x=>typeof x==='string'&&x.length<=120&&!/[\x00-\x1f]/.test(x)
const idPattern=/^[a-f0-9]{32}$/
function roster(body){
  const ids=new Set(), orders=new Map()
  if(!body||!text(body.title)||!Array.isArray(body.rows)||!body.rows.length||body.rows.length>2000)return
  const rows=[]
  for(const {id,name,sex,team,bib,group,division} of body.rows){
    if(!text(id)||!idPattern.test(id)||ids.has(id)||![name,team,bib,division,group].every(text)||
       !name.trim()||!division.trim()||!group.trim()||!['男','女','未指定'].includes(sex))return
    const order=(orders.get(division)||0)+1
    ids.add(id);orders.set(division,order)
    rows.push({id,name,sex,team,bib,group,division,order})
  }
  return {title:body.title,rows}
}
async function read(req,limit){
  const parts=[];let n=0
  for await(const chunk of req){if((n+=chunk.length)>limit)return null;parts.push(chunk)}
  return Buffer.concat(parts)
}
// Accept bounded JPEG images only. Client compression removes camera metadata.
function jpeg(bytes){
  if(bytes.length<100||bytes.readUInt16BE(0)!==0xffd8||bytes.readUInt16BE(bytes.length-2)!==0xffd9)return false
  let pos=2,dimensions=false
  while(pos+4<bytes.length&&bytes[pos]===255){
    const marker=bytes[pos+1],size=bytes.readUInt16BE(pos+2)
    if(size<2||pos+2+size>=bytes.length)return false
    if(marker===192||marker===193||marker===194){
      if(size<11)return false
      const height=bytes.readUInt16BE(pos+5),width=bytes.readUInt16BE(pos+7)
      if(!width||!height||width>4096||height>4096||width*height>6000000)return false
      dimensions=true
    }
    if(marker===218)return dimensions&&size>=6
    pos+=2+size
  }
  return false
}
export function checkin(dir,hash,assets){
  const pages=new Map(['checkin.html','checkin.js','checkin.css'].map(file=>[file,readFileSync(join(assets,file))]))
  const db=new DatabaseSync(join(dir,'checkin.sqlite'))
  db.exec('PRAGMA secure_delete=ON; CREATE TABLE IF NOT EXISTS events(id TEXT PRIMARY KEY, data TEXT, access TEXT, pin TEXT); CREATE TABLE IF NOT EXISTS photos(event TEXT,id TEXT,rev TEXT,status TEXT,bytes BLOB,PRIMARY KEY(event,id))')
  const find=db.prepare('SELECT * FROM events WHERE id=?'), state=db.prepare('SELECT id,rev,status FROM photos WHERE event=?')
  const one=db.prepare('SELECT bytes FROM photos WHERE event=? AND id=? AND rev=?')
  const failures=new Map(),tickets=new Map()
  let inflight=0,downloads=0
  return async(req,res,send)=>{
    const m=/^\/checkin\/([a-f0-9]{32})\/([a-z.-]*)(?:\/([a-f0-9]{32}))?$/.exec(req.url)
    if(!m)return send(404)
    const [,event,op,id]=m,method=req.method, auth=req.headers.authorization||''
    const bearer=/^Bearer ([a-f0-9]{64})$/.exec(auth)
    const admin=!!bearer&&timingSafeEqual(createHash('sha256').update(bearer[1]).digest(),Buffer.from(hash,'hex'))
    let current=find.get(event)
    const json=x=>send(200,JSON.stringify(x))
    const open=()=>!!current?.access
    function data(){
      const board=JSON.parse(current.data), saved=new Map(state.all(event).map(x=>[x.id,x]))
      for(const x of board.rows)Object.assign(x,saved.get(x.id)||{rev:'0',status:'pending'})
      return board
    }
    function status(){
      if(!current)return json({active:false,rows:[],title:''})
      return json({...data(),active:open(),...(admin&&open()?{access:current.access,pin:current.pin}:{})})
    }
    if(op==='open'&&method==='POST'&&!id){
      if(!admin)return send(401)
      const bytes=await read(req,1048576)
      if(!bytes)return send(413)
      let next
      try{next=roster(JSON.parse(bytes))}catch{}
      if(!next)return send(400)
      current=find.get(event)
      const saved=new Set(state.all(event).filter(x=>x.status==='done').map(x=>x.id))
      const index=new Map(next.rows.map(x=>[x.id,x]))
      if(current&&JSON.parse(current.data).rows.some(x=>saved.has(x.id)&&
        (index.get(x.id)?.name!==x.name||index.get(x.id)?.sex!==x.sex)))return send(409)
      db.prepare('INSERT OR REPLACE INTO events VALUES(?,?,?,?)').run(event,JSON.stringify(next),current?.access||random(),current?.pin||String(randomInt(100000,1000000)))
      current=find.get(event)
      return status()
    }
    if(op==='status'&&method==='GET'&&admin)return status()
    if(!current)return send(404)
    if(op==='close'&&method==='POST'&&admin){
      db.prepare('UPDATE events SET access=NULL,pin=NULL WHERE id=?').run(event)
      current=find.get(event);return status()
    }
    if(op==='clear'&&method==='DELETE'&&admin){
      if(open())return send(409)
      db.exec('BEGIN')
      try{db.prepare('DELETE FROM photos WHERE event=?').run(event);db.prepare('DELETE FROM events WHERE id=?').run(event);db.exec('COMMIT')}
      catch(e){db.exec('ROLLBACK');throw e}
      return send(204)
    }
    if(!open()&&!admin)return send(410)
    if(!id&&method==='GET'&&pages.has(op||'checkin.html')){
      res.setHeader('Content-Security-Policy',"default-src 'self'; img-src 'self' blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'")
      return send(200,pages.get(op||'checkin.html'),op.endsWith('.js')?'text/javascript':op.endsWith('.css')?'text/css':'text/html')
    }
    const ticket=op==='download'&&id&&tickets.get(id)
    const permitted=ticket&&ticket.event===event&&ticket.access===current.access&&ticket.until>Date.now()
    if(!admin&&!permitted){
      const [key,pin]=auth.split('.')
      if(key!=='Staff '+current.access)return send(401)
      const failed=failures.get(event)
      if(failed&&failed.until>Date.now()&&failed.count>=10)return send(429)
      if(pin!==current.pin){
        if(failed&&failed.until>Date.now())failed.count++
        else failures.set(event,{until:Date.now()+60000,count:1})
        return send(401)
      }
    }
    if(op==='status'&&method==='GET')return status()
    if(op==='ticket'&&method==='POST'){
      for(const [k,v] of tickets)if(v.until<Date.now())tickets.delete(k)
      if(tickets.size>=100)return send(429)
      const token=random();tickets.set(token,{event,access:current.access,until:Date.now()+60000})
      return json({token})
    }
    if(method==='GET'&&((op==='download'&&permitted)||(op==='export'&&admin))){
      if(downloads>=2)return send(429)
      if(permitted)tickets.delete(id)
      const {rows}=data()
      if(!rows.some(x=>x.status==='done'))return send(409)
      downloads++
      try{
        return await exportPhotos(res,rows,x=>{
          if(!admin&&find.get(event)?.access!==current.access)throw Error('closed')
          return one.get(event,x.id,x.rev).bytes
        })
      }finally{downloads--}
    }
    if(!id||!['photo','absent','reset'].includes(op))return send(404)
    const item=data().rows.find(x=>x.id===id)
    if(!item)return send(404)
    if(op==='photo'&&method==='GET'){
      if(item.status!=='done')return send(404)
      return res.writeHead(200,{'Content-Type':'image/jpeg'}).end(one.get(event,id,item.rev).bytes)
    }
    if(method!=='POST'||(!admin&&op!=='photo'&&item.status==='done'))return send(403)
    let bytes=null
    if(op==='photo'){
      if(req.headers['content-type']!=='image/jpeg')return send(415)
      if(inflight>=6)return send(429)
      inflight++
      try{bytes=await read(req,1048576)}finally{inflight--}
      if(!bytes)return send(413)
      if(!jpeg(bytes))return send(415)
    }
    // Check again after reading the body. A close, re-draw, or another phone may have won.
    const latest=find.get(event)
    if(!latest||latest.access!==current.access||latest.data!==current.data)return send(409)
    const expected=req.headers['if-match']
    const rev=db.prepare('SELECT rev FROM photos WHERE event=? AND id=?').get(event,id)?.rev||'0'
    if(expected!==rev)return send(409)
    db.prepare('INSERT OR REPLACE INTO photos VALUES(?,?,?,?,?)').run(event,id,random(),bytes?'done':op==='absent'?'absent':'pending',bytes)
    return status()
  }
}
