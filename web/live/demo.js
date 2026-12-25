// Demo data only. Production pages will consume the timing desk's confirmed snapshot.
const districts = ['长春','吉林','延边','白山','通化','松原','辽源','四平']
const range = n => Array.from({length:n}, (_,i)=>i)
const time = (n,precision=2) => n == null ? '—' : (n/10**precision).toFixed(precision)
const num = n => String(n).padStart(2,'0')
const stages = ['资格赛 · 第一轮','资格赛 · 第二轮','资格赛 · 待确认晋级','半决赛 · 第 1 组','半决赛 · 第 2 组','大决赛','最终排名']
const relay = ['预赛 · 男子','预赛 · 女子','预赛 · 待确认入围','决赛 · 男子','决赛 · 女子','最终排名']
function snapshot(group,step){
  if(group===2) return teams(step)
  const starts=range(16).map(i=>{
    const id=(i*7+4)%16+1+group*16
    const first=i<step? 3180+(i*113+group*19)%371:null
    const second=i+16<step? 3100+(i*87+group*27)%393:null
    return {id,name:'选手'+num(id),unit:districts[i%8]+'队',first,second,best:second==null?first:Math.min(first,second)}
  })
  const rows=starts.filter(a=>a.best!=null).sort((a,b)=>a.best-b.best)
  rows.forEach((a,i)=>a.rank=i+1)
  const heats=[]
  function heat(name,list,order,at){
    const done=step>=at
    const result=done?order.map(i=>list[i]):[]
    heats.push({name,list,result,done,current:step===at-1})
    return result.slice(0,2)
  }
  if(step>=33){
    const s=n=>rows[n-1]
    const left=heat('半决赛 1',[1,4,5,8].map(s),[0,2,1,3],34)
    const right=heat('半决赛 2',[2,3,6,7].map(s),[1,0,3,2],35)
    heat('大决赛', [...left,...right],[2,0,3,1],36)
  }
  const final=step>=36 ? [...heats[2].result,...[2,3].flatMap(i=>heats.slice(0,2).map(h=>h.result[i]).sort((a,b)=>a.rank-b.rank)),...rows.slice(8)] : []
  return {starts,rows,heats,final,stage:stages[step<16?0:step<32?1:step-30],max:36}
}
function teams(step){
  const starts=range(4).map(i=>{
    const man=step>=1?[31568,32805,31942,32179][i]:null
    const woman=step>=2?[34912,33216,34763,32811][i]:null
    const a=step>=4?[31241,31773,32054,30810][i]:null
    const b=step>=5?[33385,33270,31933,32681][i]:null
    return {id:41+i,name:districts[i]+'队',unit:'男 '+num(i+1)+' / 女 '+num(i+17),man,woman,total:woman==null?null:man+woman,a,b,sum:b==null?null:a+b}
  })
  const rows=[...starts].sort((a,b)=>a.total-b.total)
  if(step>=2)rows.forEach((a,i)=>a.rank=i+1)
  const final=step===5?[...rows].sort((a,b)=>a.sum-b.sum):[]
  return {starts,rows,final,stage:relay[step],max:5}
}