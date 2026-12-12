using System.IO;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed record RosterEntry(int Row, string Bib, string Name, string Team);
public sealed record RosterGroup(string Name, RosterEntry[] Entries)
{
    public string Label => $"{Name} · {Entries.Length} 人";
}

public static class ExcelRoster
{
    public static RosterGroup[] Read(Stream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, true);
        XElement? Part(string name)
        {
            var entry = zip.GetEntry(name);
            if (entry == null) return null;
            if (entry.Length > 16_000_000) throw new DomainException("工作表过大，请仅保留名单");
            using var data = entry.Open();
            using var xml = XmlReader.Create(data, new XmlReaderSettings {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 16_000_000 });
            return XElement.Load(xml);
        }
        var sheets = zip.Entries.Where(e => Regex.IsMatch(e.FullName, @"^xl/worksheets/[^/]+\.xml$")).ToArray();
        if (sheets.Length != 1) throw new DomainException("请使用仅含一张名单工作表的 .xlsx 文件");
        var sheet = Part(sheets[0].FullName)!;
        XNamespace ns = sheet.Name.Namespace;
        string Text(XElement? node) => node == null ? "" : string.Concat(node.Descendants(ns+"t")
            .Where(t => t.Parent?.Name != ns+"rPh").Select(t => t.Value)).Trim();
        var strings = Part("xl/sharedStrings.xml")?.Elements(ns+"si").Select(Text).ToArray() ?? [];
        var styles = Part("xl/styles.xml");
        var formats = styles?.Element(ns+"numFmts")?.Elements(ns+"numFmt")
            .ToDictionary(x => (int)x.Attribute("numFmtId")!, x => (string?)x.Attribute("formatCode") ?? "") ?? [];
        var masks = styles?.Element(ns+"cellXfs")?.Elements(ns+"xf")
            .Select(x => formats.GetValueOrDefault((int?)x.Attribute("numFmtId") ?? 0,"")).ToArray() ?? [];
        string Value(XElement cell)
        {
            var value = cell.Element(ns+"v")?.Value.Trim() ?? "";
            if (cell.Element(ns+"f") != null) throw new DomainException($"单元格 {cell.Attribute("r")?.Value} 请粘贴为值");
            switch ((string?)cell.Attribute("t"))
            {
                case "s": return int.TryParse(value, out var i) && i >= 0 && i < strings.Length
                    ? strings[i] : throw new DomainException("名单文字索引无效");
                case "inlineStr": return Text(cell.Element(ns+"is"));
                case "e": throw new DomainException("请修正 Excel 中的错误值");
                case null: case "n":
                    var mask = masks.ElementAtOrDefault((int?)cell.Attribute("s") ?? 0) ?? "";
                    if (Regex.IsMatch(value, @"^[0-9]+(?:\.0+)?$"))
                    {
                        value = value.Split('.')[0];
                        if (Regex.IsMatch(mask, "^0{2,32}$")) value = value.PadLeft(mask.Length,'0');
                    }
                    break;
            }
            return value;
        }
        Dictionary<string,string>? columns = null;
        var groups = new Dictionary<string,List<RosterEntry>>(StringComparer.OrdinalIgnoreCase);
        var bibs = new Dictionary<string,int>();
        foreach (var row in sheet.Element(ns+"sheetData")?.Elements(ns+"row") ?? [])
        {
            int line = (int?)row.Attribute("r") ?? 0;
            var cells = row.Elements(ns+"c").ToDictionary(
                x => Regex.Match((string?)x.Attribute("r") ?? "", "^[A-Z]+").Value);
            if (columns == null)
            {
                var headers = cells.Select(c => (c.Key, Header:Value(c.Value))).Where(c=>c.Header!="").ToArray();
                if (headers.Length == 0) continue;
                columns = new();
                foreach (var (key, title) in headers)
                {
                    string field = title switch { "组别" or "组号"=>"组次","编号" or "运动员号码"=>"号码","队伍"=>"单位",_=>title };
                    if (field is "组次" or "号码" or "姓名" or "单位" && !columns.TryAdd(field,key))
                        throw new DomainException($"重复表头 {field}");
                }
                if (!new[]{"组次","号码","姓名"}.All(columns.ContainsKey))
                    throw new DomainException("首行需要组次、号码、姓名三列，单位可选");
                continue;
            }
            string Get(string title) => columns.TryGetValue(title,out var col) && cells.TryGetValue(col,out var c) ? Value(c) : "";
            string group=Get("组次"), bib=Get("号码"), name=Get("姓名"), team=Get("单位");
            if (group+bib+name+team=="") continue;
            if (group=="" || bib=="" || name=="") throw new DomainException($"第 {line} 行缺少组次、号码或姓名");
            if (!bibs.TryAdd(bib,line)) throw new DomainException($"第 {bibs[bib]}、{line} 行号码 {bib} 重复");
            if (bibs.Count > 10000) throw new DomainException("单场名单限一万人");
            group = RaceEngine.CanonicalHeatName(group);
            if (!groups.TryGetValue(group,out var list)) groups[group] = list = [];
            list.Add(new(line,bib,name,team));
        }
        if (groups.Count == 0) throw new DomainException("没有找到参赛人员");
        return groups.Select(pair=>new RosterGroup(pair.Key,pair.Value.ToArray())).ToArray();
    }
}

public sealed partial class TimingHub
{
    public Athlete[] ImportRoster(RosterGroup[] roster) => Mutate("rosterImported", () =>
    {
        var known = Engine.Athletes.ToDictionary(a=>a.Bib);
        var result = new List<Athlete>();
        foreach(var row in roster.SelectMany(g=>g.Entries))
        {
            if (!known.TryGetValue(row.Bib,out var athlete))
            {
                athlete = new Athlete(Wire.Id(),row.Bib,row.Name,row.Team);
                known.Add(row.Bib,athlete);
                Engine.Athletes.Add(athlete);
            }
            else if (athlete.Name!=row.Name || row.Team!="" && athlete.Team!=row.Team)
                throw new DomainException($"第 {row.Row} 行 {row.Bib} 号与已有姓名或单位不符，未导入");
            result.Add(athlete);
        }
        return result.ToArray();
    });

    public Heat PrepareNextGroup(string oldId, int version, string[] ids, string name, TimingProfile profile)
        => Mutate("prepareNextGroup", () =>
    {
        var old = Engine.ActiveHeat;
        if (old?.Id!=oldId || old.Start==null || old.RecordingLive || !old.RecordingStopped || !old.RecordingSaveConfirmed)
            throw new DomainException("请先确认当前组录像已保存");
        Engine.CloseHeatForReview(oldId,version,"准备下一组，保留待复核记录");
        return Engine.PrepareHeat(ids,name,profile);
    });
}
