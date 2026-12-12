using System.IO.Compression;
using ObstacleTimer.Core;
using ObstacleTimer.Desktop;

internal static class RosterTests
{
    public static async Task Run(Action<bool,string> check,Action<Action,string> reject)
    {
        static RosterGroup[] Read(string bib="002",string group="2")
        {
            using var stream=new MemoryStream();
            using (var zip=new ZipArchive(stream,ZipArchiveMode.Create,true))
            {
                void Add(string path,string xml)
                {
                    using var writer=new StreamWriter(zip.CreateEntry(path).Open());
                    writer.Write(xml);
                }
                Add("xl/sharedStrings.xml","<sst><si><t>姓名</t></si><si><t>甲</t></si></sst>");
                Add("xl/styles.xml","<styleSheet><numFmts><numFmt numFmtId='164' formatCode='000'/></numFmts><cellXfs><xf numFmtId='0'/><xf numFmtId='164'/></cellXfs></styleSheet>");
                Add("xl/worksheets/sheet1.xml",$"""
                    <worksheet><sheetData>
                    <row r="1"><c r="A1" t="inlineStr"><is><t>号码</t></is></c><c r="B1" t="s"><v>0</v></c><c r="D1" t="str"><v>组次</v></c></row>
                    <row r="2"><c r="A2" s="1"><v>1</v></c><c r="B2" t="s"><v>1</v></c><c r="D2"><v>1</v></c></row>
                    <row r="3"/>
                    <row r="4"><c r="A4" t="str"><v>{bib}</v></c><c r="B4" t="str"><v>乙</v></c><c r="D4" t="str"><v>{group}</v></c></row>
                    </sheetData></worksheet>
                    """);
            }
            stream.Position=0;
            return ExcelRoster.Read(stream);
        }
        var list=Read();
        check(list.Length==2 && list[0].Entries.Single().Bib=="001" && list[1].Entries.Single().Name=="乙","Excel groups preserve formatted numbers, sparse rows and shared strings");
        check(Read(group:"第01组").Single().Entries.Length==2,"canonical group names merge across rows");
        reject(()=>Read("001"),"duplicate bib rejected across groups");
        reject(()=>Read(group:""),"missing group is not inferred");
        string folder=Path.Combine(Path.GetTempPath(),"roster-"+Wire.Id());
        await using var hub=new TimingHub(folder,TestPorts.Pair(),true);
        hub.AddAthlete("002","乙","");
        reject(()=>hub.ImportRoster(Read().Select(g=>g with { Entries=g.Entries.Select(e=>e with { Name="冲突" }).ToArray() }).ToArray()),"existing athlete conflict blocks import");
        check(hub.Engine.Athletes.Count==1,"late roster conflict rolls back earlier rows");
        var imported=hub.ImportRoster(list);
        check(hub.ImportRoster(list).SequenceEqual(imported)&&hub.Engine.Athletes.Count==2&&hub.Engine.Heats.Count==0,"roster is idempotent and does not start heats");
        hub.Engine.OnlinePhone="test";hub.Engine.TimyOnline=true;
        var profile=new TimingProfile(10000,RoundingMode.Cut,true);
        var heat=hub.PrepareHeat([imported[0].Id],list[0].Name,profile);
        hub.ArmHeat(heat.Id);
        hub.Inject("0001 C0 12:00:00.0000 00");
        heat.RecordingStopped=true;heat.RecordingSaveConfirmed=true;
        reject(()=>hub.PrepareNextGroup(heat.Id,heat.Version,[imported[1].Id],heat.Name,profile),"invalid next group leaves current heat open");
        check(hub.Engine.ActiveHeat?.Id==heat.Id,"active heat restored on failed transition");
        var next=hub.PrepareNextGroup(heat.Id,hub.Engine.ActiveHeat!.Version,[imported[1].Id],list[1].Name,profile);
        check(hub.Engine.GetHeat(heat.Id).ClosedWithPending&&hub.Engine.ActiveHeat?.Id==next.Id,"next group preserves pending results");
    }
}
