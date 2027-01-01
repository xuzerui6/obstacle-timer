import {checkin} from './checkin.mjs'
import {createServer} from 'node:https'
import {createHash,timingSafeEqual} from 'node:crypto'
import {readFileSync,writeFileSync,renameSync,existsSync,statSync} from 'node:fs'
import {join} from 'node:path'
import {pathToFileURL} from 'node:url'

const digest=data=>createHash('sha256').update(data).digest()
const str=v=>typeof v==='string'&&v.length<=512
const list=(v,f)=>Array.isArray(v)&&v.every(f)
const fields=(v,keys)=>v&&Object.keys(v).sort().join(',')===keys
const panel=v=>fields(v,'columns,rows,title')&&str(v.title)&&list(v.columns,str)&&list(v.rows,row=>list(row,str))
const flight=v=>fields(v,'active,done,matches,name,results,stage,starts,total')&&str(v.name)&&str(v.stage)
  &&typeof v.active==='boolean'&&Number.isSafeInteger(v.done)&&Number.isSafeInteger(v.total)
  &&[v.starts,v.results,v.matches].every(a=>list(a,panel))
const valid=v=>fields(v,'flights,name,sport')&&str(v.name)&&str(v.sport)&&list(v.flights,flight)

export function handler(dir,hash,assets){
  if(!/^[a-f0-9]{64}$/.test(hash))throw Error('Missing publishing key digest')
  const photos=checkin(dir,hash,assets)
  const files=new Map()
  for(const [name,type] of Object.entries({'board.html':'text/html','live.css':'text/css','board.js':'text/javascript','mountains.svg':'image/svg+xml'}))
    files.set(name,[type,readFileSync(join(assets,name))])
  // Keep capacity for uploads and page loads even when many spectators wait.
  const listeners=new Map()
  let waiting=0
  function waitForChange(id,res){
    return new Promise(resolve=>{
      let group=listeners.get(id)
      if(!group)listeners.set(id,group=new Set())
      const finish=()=>{
        if(!group.delete(finish))return
        waiting--
        if(!group.size)listeners.delete(id)
        clearTimeout(timer)
        res.off('close',finish)
        resolve()
      }
      const timer=setTimeout(finish,15000)
      res.once('close',finish)
      group.add(finish)
      waiting++
    })
  }
  let last
  return async(req,res)=>{
    res.setHeader('Cache-Control','no-store')
    res.setHeader('Referrer-Policy','no-referrer')
    res.setHeader('X-Content-Type-Options','nosniff')
    res.setHeader('X-Robots-Tag','noindex')
    res.setHeader('Content-Security-Policy',"default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'")
    const send=(status,data,type='application/json')=>res.writeHead(status,{'Content-Type':type+'; charset=utf-8'}).end(data)
    try{
      if(req.url.startsWith('/checkin/'))return await photos(req,res,send)
      const match=/^\/e\/([a-f0-9]{32})\/([a-z.]*)$/.exec(req.url)
      if(!match)return send(404)
      const [,id,file]=match, path=join(dir,id+'.json')
      if(req.method==='POST'&&file==='snapshot'){
        const token=/^Bearer ([a-f0-9]{64})$/.exec(req.headers.authorization||'')
        if(!token||!timingSafeEqual(digest(token[1]),Buffer.from(hash,'hex')))return send(401)
        if(req.headers['content-type']?.split(';')[0]!=='application/json')return send(415)
        const parts=[]
        let size=0
        for await(const chunk of req){
          if((size+=chunk.length)>2097152)return send(413)
          parts.push(chunk)
        }
        let board
        try{board=JSON.parse(Buffer.concat(parts))}catch{return send(400)}
        if(!valid(board))return send(400)
        const data=Buffer.from(JSON.stringify(board))
        writeFileSync(path+'.tmp',data,{mode:0o600})
        renameSync(path+'.tmp',path)
        last=undefined
        for(const wake of listeners.get(id)||[])wake()
        return send(204)
      }
      if(req.method!=='GET'||!existsSync(path))return send(404)
      if(file!=='snapshot'){
        const asset=files.get(file||'board.html')
        return asset?send(200,asset[1],asset[0]):send(404)
      }
      const watch=req.headers['x-live-wait']==='1' && waiting<96
      if(watch)res.setHeader('X-Live-Wait','1')
      function snapshot(){
        if(last?.path!==path){
          const data=readFileSync(path)
          last={path,data,etag:'"'+digest(data).toString('hex')+'"',time:statSync(path).mtimeMs}
        }
        return last
      }
      if(watch && req.headers['if-none-match']===snapshot().etag)await waitForChange(id,res)
      if(res.destroyed)return
      const current=snapshot()
      res.setHeader('ETag',current.etag)
      res.setHeader('X-Timing-Stale',Date.now()-current.time>30000?'1':'0')
      return req.headers['if-none-match']===current.etag?send(304):send(200,current.data)
    }catch{if(!res.headersSent)send(503);else res.destroy()}
  }
}
if(process.argv[1]&&import.meta.url===pathToFileURL(process.argv[1]).href){
  const tls=process.env.CREDENTIALS_DIRECTORY
  const server=createServer({key:readFileSync(join(tls,'privkey.pem')),cert:readFileSync(join(tls,'fullchain.pem')),minVersion:'TLSv1.2',requestTimeout:10000,headersTimeout:8000},
    handler(process.env.STATE_DIRECTORY,process.env.PUBLISH_HASH,'web/live'))
  server.maxConnections=128
  server.listen(8443)
}