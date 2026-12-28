import {handler} from './server.mjs'
import {createServer} from 'node:http'
import {mkdtempSync,utimesSync} from 'node:fs'
import {randomBytes,createHash} from 'node:crypto'
import {tmpdir} from 'node:os'
import {join} from 'node:path'
import assert from 'node:assert/strict'
const key=randomBytes(32).toString('hex'),dir=mkdtempSync(join(tmpdir(),'live-'))
const server=createServer(handler(dir,createHash('sha256').update(key).digest('hex'),'web/live'))
await new Promise(done=>server.listen(0,'127.0.0.1',done))
try{
 const id='a'.repeat(32),root='http://127.0.0.1:'+server.address().port+'/e/'+id+'/',url=root+'snapshot'
 const data={name:'虚构公开测试赛',sport:'单板',flights:[]}
 const send=(body,k=key)=>fetch(url,{method:'POST',headers:{Authorization:'Bearer '+k,'Content-Type':'application/json'},body:JSON.stringify(body)})
 assert.equal((await send(data,'x')).status,401)
 assert.equal((await send({...data,private:'secret'})).status,400)
 assert.equal((await fetch(url)).status,404)
 assert.equal((await send(data)).status,204)
 for(const path of ['','board.js','live.css','mountains.svg'])assert.equal((await fetch(root+path)).status,200)
 utimesSync(join(dir,id+'.json'),0,0)
 const res=await fetch(url)
 assert.deepEqual(await res.json(),data)
 assert.equal(res.headers.get('x-timing-stale'),'1')
 const get=()=>fetch(url,{headers:{'If-None-Match':res.headers.get('etag')}})
 assert.equal((await get()).status,304)
 assert.equal((await send(data)).status,204)
 assert.equal((await get()).headers.get('x-timing-stale'),'0')
 const pending=fetch(url,{headers:{'If-None-Match':res.headers.get('etag'),'X-Live-Wait':'1'},signal:AbortSignal.timeout(3000)})
 await new Promise(resolve=>setTimeout(resolve,100))
 assert.equal((await send({...data,name:'第二轮'})).status,204)
 const pushed=await pending
 assert.equal(pushed.headers.get('x-live-wait'),'1')
 assert.equal((await pushed.json()).name,'第二轮')
 assert.equal((await get()).status,200)
 console.log('PASS authorization, schema, assets, stale, ETag, reconnect, update')
}finally{server.close()}