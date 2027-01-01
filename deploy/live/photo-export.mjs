import {crc32} from 'node:zlib'
import {Readable} from 'node:stream'
import {pipeline} from 'node:stream/promises'

// Store one already-compressed JPEG at a time. ZIP32, UTF-8 names, no shared temp files.
function* zip(entries){
  const central=[]
  let at=0
  for(const [path,bytes] of entries){
    const name=Buffer.from(path), h=Buffer.alloc(30)
    h.writeUInt32LE(0x04034b50);h.writeUInt16LE(20,4);h.writeUInt16LE(0x800,6)
    h.writeUInt16LE(33,12);h.writeUInt32LE(crc32(bytes),14)
    h.writeUInt32LE(bytes.length,18);h.writeUInt32LE(bytes.length,22);h.writeUInt16LE(name.length,26)
    const c=Buffer.alloc(46)
    c.writeUInt32LE(0x02014b50);c.writeUInt16LE(20,4);h.copy(c,6,4,28);c.writeUInt32LE(at,42)
    central.push(Buffer.concat([c,name]))
    at+=30+name.length+bytes.length
    yield h;yield name;yield bytes
  }
  const end=Buffer.alloc(22), directory=Buffer.concat(central)
  end.writeUInt32LE(0x06054b50);end.writeUInt16LE(central.length,8);end.writeUInt16LE(central.length,10)
  end.writeUInt32LE(directory.length,12);end.writeUInt32LE(at,16)
  yield directory;yield end
}
const xml=s=>String(s).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;')
function sheet(lines){
  const rel='http://schemas.openxmlformats.org/officeDocument/2006/relationships'
  const main='http://schemas.openxmlformats.org/spreadsheetml/2006/main'
  const link=(kind,target)=>'<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="'+rel+'/'+kind+'" Target="'+target+'"/></Relationships>'
  const body=lines.map(line=>'<row>'+line.map(x=>'<c t="inlineStr"><is><t>'+xml(x)+'</t></is></c>').join('')+'</row>').join('')
  const files={
    '[Content_Types].xml':'<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>',
    '_rels/.rels':link('officeDocument','xl/workbook.xml'),
    'xl/workbook.xml':'<workbook xmlns="'+main+'" xmlns:r="'+rel+'"><sheets><sheet name="检录统计" sheetId="1" r:id="rId1"/></sheets></workbook>',
    'xl/_rels/workbook.xml.rels':link('worksheet','worksheets/sheet1.xml'),
    'xl/worksheets/sheet1.xml':'<worksheet xmlns="'+main+'"><cols><col min="1" max="7" width="18" customWidth="1"/><col min="8" max="8" width="48" customWidth="1"/></cols><sheetData>'+body+'</sheetData></worksheet>'
  }
  return Buffer.concat([...zip(Object.entries(files).map(([k,v])=>[k,Buffer.from(v)]))])
}
function clean(text){
  let name=Array.from(text.normalize('NFC').replace(/[\\/:*?"<>|\x00-\x1f]/g,'_').trim()).slice(0,32).join('').replace(/[ .]+$/,'')||'未指定'
  return /^(con|prn|aux|nul|com\d|lpt\d)(\.|$)/i.test(name)?'_'+name:name
}
export function fileList(rows){
  const used=new Set(), count=new Map()
  const names=rows.map(x=>{
    const n=clean(x.division)+'/'+[x.name,x.sex,x.group].map(clean).join('_')
    if(x.status==='done') count.set(n.toLowerCase(),(count.get(n.toLowerCase())||0)+1)
    return n
  })
  return rows.map((x,i)=>{
    if(x.status!=='done')return ''
    const base=names[i]+(count.get(names[i].toLowerCase())>1?'_'+clean(x.bib):'')
    let file=base,k=1
    while(used.has(file.toLowerCase()))file=base+'_'+(++k)
    used.add(file.toLowerCase())
    return file+'.jpg'
  })
}
export async function exportPhotos(res,rows,photo){
  const paths=fileList(rows)
  function* entries(){
    const lines=[['组别','出发顺序','号码','姓名','性别','单位','状态','文件名']]
    for(const [i,x] of rows.entries()){
      lines.push([x.group,x.order,x.bib,x.name,x.sex,x.team,({done:'已拍摄',absent:'缺席',pending:'待拍'})[x.status],paths[i]])
      if(paths[i])yield [paths[i],photo(x)]
    }
    yield ['检录统计表.xlsx',sheet(lines)]
  }
  res.writeHead(200,{'Content-Type':'application/zip','Content-Disposition':"attachment; filename=checkin.zip; filename*=UTF-8''"+encodeURIComponent('检录照片.zip')})
  await pipeline(Readable.from(zip(entries()),{objectMode:false}),res)
}
