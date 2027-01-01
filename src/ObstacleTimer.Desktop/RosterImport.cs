using System.IO.Compression;
using System.Xml.Linq;
using System.Xml;
using Microsoft.VisualBasic.FileIO;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public static class RosterImport
{
    internal static string BibPool(string division) =>
        division.EndsWith("男子") ? "男子" : division.EndsWith("女子") ? "女子" : "未分组";

    internal static (string Pool,string Number) BibKey(Athlete a) =>
        (BibPool(a.Division),a.Bib.Trim().ToUpperInvariant());

    public static void SaveTemplate(string path)
    {
        using var template = typeof(RosterImport).Assembly.GetManifestResourceStream("RosterTemplate.xlsx")
            ?? throw new InvalidOperationException("程序缺少选手模板，请检查安装文件");
        using var file = File.Create(path);
        template.CopyTo(file);
    }

    public sealed record DivisionReview(int Row,string Name,string Listed,string Estimated);

    public static string[] EmptyDivisions(IEnumerable<Athlete> athletes)
    {
        var present=athletes.Select(a=>a.Division).ToHashSet();
        return (from age in new[]{"甲组","乙组","丙组"} from sex in new[]{"男子","女子"}
                where !present.Contains(age+sex) select age+sex).ToArray();
    }

    static IEnumerable<(int Line,string[] Cells)> ReadSheet(string path)
    {
        if (path.EndsWith(".csv",StringComparison.OrdinalIgnoreCase))
        {
            using var csv = new TextFieldParser(path);
            csv.SetDelimiters(",");
            while (!csv.EndOfData)
            {
                int rowNumber=(int)csv.LineNumber;
                yield return (rowNumber,csv.ReadFields()!);
            }
            yield break;
        }
        using var zip = ZipFile.OpenRead(path);
        XDocument Load(string key)
        {
            using var stream = (zip.GetEntry(key) ?? throw new DomainException("无法读取 Excel 工作表")).Open();
            using var reader = XmlReader.Create(stream,new XmlReaderSettings { MaxCharactersInDocument=32_000_000 });
            return XDocument.Load(reader);
        }
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        string Text(XElement node) => string.Concat(node.Descendants(ns+"t").Select(x=>x.Value));
        var strings = zip.GetEntry("xl/sharedStrings.xml")==null ? [] :
            Load("xl/sharedStrings.xml").Descendants(ns+"si").Select(Text).ToArray();
        var sheet = Load("xl/workbook.xml").Descendants(ns+"sheet").First();
        var id = sheet.Attributes().First(a=>a.Name.LocalName=="id").Value;
        var target = Load("xl/_rels/workbook.xml.rels").Root!.Elements().Single(x=>(string?)x.Attribute("Id")==id).Attribute("Target")!.Value;
        int sheetRow=0;
        foreach (var row in Load(target.StartsWith('/')?target[1..]:"xl/"+target).Descendants(ns+"row"))
        {
            var fields = new string[256];
            foreach (var c in row.Elements(ns+"c"))
            {
                int col=0;
                foreach (char ch in ((string?)c.Attribute("r") ?? "").TakeWhile(char.IsAsciiLetterUpper)) col=checked(col*26+ch-'A'+1);
                if (col is <1 or >256) continue;
                string value = c.Element(ns+"v")?.Value ?? "";
                fields[col-1] = (string?)c.Attribute("t") switch
                {
                    "s" => strings[int.Parse(value)], "inlineStr" => Text(c), _ => value
                };
            }
            sheetRow=(int?)row.Attribute("r")??sheetRow+1;
            yield return (sheetRow,fields);
        }
    }

    public static Athlete[] Read(string path, IEnumerable<Athlete> existing, int year, List<int>? ageWarnings=null, List<DivisionReview>? reviews=null)
    {
        var identities = existing.Select(a=>(a.Name,a.Team,a.Division)).ToHashSet();
        var bibs = existing.Select(BibKey).ToHashSet();
        var result = new List<Athlete>();
        var errors = new List<string>();
        string[]? header=null;
        string unit="";
        foreach (var (line,row) in ReadSheet(path))
        {
            var cells=row.Select(x=>x?.Trim()??"").ToArray();
            if (header==null)
            {
                var normalized=cells.Select(x=>string.Concat(x.Where(c=>!char.IsWhiteSpace(c)))).ToArray();
                if (normalized.Contains("姓名") || (normalized.Contains("运动员") && normalized.Contains("性别"))) header=normalized;
                else if (normalized.Any(c=>c.StartsWith("参赛单位")))
                    unit=string.Concat(normalized).Split("领队")[0].Replace("参赛单位","").Trim('：',':');
                continue;
            }
            string Field(params string[] names)
            {
                var index=Array.FindIndex(header,names.Contains);
                return index<0 || index>=cells.Length?"":cells[index];
            }
            string name=Field("姓名","运动员"), bib=Field("号码","号码牌","运动员号码","比赛号码","背心号","编号");
            string sex=Field("性别").Replace("子",""), group=Field("组别","年龄组").Replace("组","");
            string team=Field("参赛单位","单位","队伍","代表队"), date=Field("出生日期","出生年月日","出生年月");
            if (name+bib+sex+date+group=="") continue;
            void Error(string message) => errors.Add($"第 {line} 行 {name} {message}");
            if (name=="") Error("缺少姓名");
            if (sex is not ("男" or "女")) Error("性别请填男或女");
            int? birthYear=null;
            if (date!="")
            {
                if (int.TryParse(date,out int serial) && serial is >10000 and <80000)
                    date=DateTime.FromOADate(serial).ToString("yyyy-MM-dd");
                if (DateOnly.TryParse(date.Replace('.','-'),out var birth))
                {
                    birthYear=birth.Year;
                    string expected=birth < new DateOnly(year-18,7,1) ? "" :
                        birth < new DateOnly(year-16,7,1)?"甲":birth < new DateOnly(year-14,7,1)?"乙":"丙";
                    if (group=="") group=expected;
                    if (birth.Year>year+1) Error("出生日期超出赛季");
                    else if (expected!=group)
                    {
                        ageWarnings?.Add(line);
                        reviews?.Add(new(line,name,group+"组"+sex+"子",expected==""?"超出推算范围":expected+"组"));
                    }
                }
                else Error("出生日期无效");
            }
            if (group is not ("甲" or "乙" or "丙")) Error("组别请填甲、乙或丙");
            var athlete=new Athlete(Wire.Id(),bib,name,team==""?unit:team,group+"组"+sex+"子",Field("FIS编码","FIS代码","FISCode","FISCODE","FIS号"),birthYear);
            if (bib!="" && !bibs.Add(BibKey(athlete))) Error($"{sex}子号码 {bib} 重复");
            if (!identities.Add((athlete.Name,athlete.Team,athlete.Division)) && bib=="")
                Error("同小项同单位存在同名记录，核对重复并填写号码");
            result.Add(athlete);
        }
        if (errors.Count>0) throw new DomainException($"发现 {errors.Count} 项问题，未导入\n"+string.Join("\n",errors.Take(15)));
        if (result.Count==0) throw new DomainException("请在第一张表提供姓名、性别和组别或出生日期");
        var counters=new Dictionary<string,int>();
        for (int i=0;i<result.Count;i++)
        {
            if (result[i].Bib!="") continue;
            string pool=BibPool(result[i].Division);
            int next=counters.GetValueOrDefault(pool,1);
            while (!bibs.Add((pool,next.ToString()))) next++;
            result[i]=result[i] with { Bib=next.ToString() };
            counters[pool]=next+1;
        }
        return result.ToArray();
    }
}
