using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ObstacleTimer.Core;

namespace ObstacleTimer.Desktop;

public sealed record CompetitionInformation(
    string Name, string Venue, string Codex, DateOnly? Date, TimeOnly? StartTime, DateOnly? EndDate,
    string TechnicalDelegate, string ChiefOfCompetition, string Referee,
    string Weather, decimal? AirTemperature, decimal? SnowTemperature, string SnowCondition,
    bool SkiCross, bool SnowboardCross, bool SnowboardMixedTeam, int Quota = 16, bool SmallFinal = false, int FirstSeedCount = 0)
{
    public bool ReverseSecondRun { get; init; }
    public string CourseName { get; init; } = "";
    public decimal? LengthMetres { get; init; }
    public decimal? StartAltitude { get; init; }
    public decimal? FinishAltitude { get; init; }
    public int? GateCount { get; init; }

    public static CompetitionInformation Empty { get; } =
        new("", "", "", null, null, null, "", "", "", "", null, null, "", false, false, false);

    public void Validate()
    {
        if (LengthMetres <= 0 || GateCount <= 0 || StartAltitude < FinishAltitude)
            throw new DomainException("赛道长度、旗门数须为正数，起点海拔不能低于终点");
        if (FirstSeedCount < 0) throw new DomainException("第一种子组人数不能为负数");
        if (Quota is not (16 or 32)) throw new DomainException("晋级人数应为 16 或 32");
        if (string.IsNullOrWhiteSpace(Name))
            throw new DomainException("请填写赛事名称");
        if (Date is null && (StartTime is not null || EndDate is not null))
            throw new DomainException("填写开赛时间或结束日期前，请先选择比赛日期");
        if (EndDate < Date)
            throw new DomainException("结束日期不能早于比赛日期");
    }

    public static string Create(string library, CompetitionInformation information)
    {
        information.Validate();
        string folder = string.Concat(information.Name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        folder = folder[..Math.Min(folder.Length, 40)].Trim(' ', '.');
        string directory = Path.Combine(library, $"{information.Date ?? DateOnly.FromDateTime(DateTime.Today):yyyyMMdd}-{folder}-{Wire.Id()}");
        using var workspace = new Store(directory);
        workspace.SaveCompetitionInformation(information);
        return directory;
    }

    public static string ResolveDatabase(string file)
    {
        string path = Path.GetFullPath(file);
        if (!Path.GetFileName(path).Equals("timing.sqlite", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            throw new DomainException("请选择原赛事目录中的 timing.sqlite 文件");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type='table' AND name IN ('athletes', 'runs', 'events')
            """;
        if ((long)cmd.ExecuteScalar()! != 3)
            throw new DomainException("所选文件不是计时系统的赛事数据库");
        return Path.GetDirectoryName(path)!;
    }
}

public sealed partial class Store
{
    public CompetitionInformation ReadCompetitionInformation()
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT json FROM competition_information WHERE id='current'";
        return cmd.ExecuteScalar() is string json
            ? JsonSerializer.Deserialize<CompetitionInformation>(json, Wire.Json)
                ?? throw new DomainException("赛事基本信息无法读取")
            : CompetitionInformation.Empty;
    }

    public void SaveCompetitionInformation(CompetitionInformation information)
    {
        information.Validate();
        using var transaction = db.BeginTransaction();
        Upsert("competition_information", "current", JsonSerializer.Serialize(information, Wire.Json), transaction);
        Log("competitionInformationSaved", information, transaction);
        transaction.Commit();
    }
}

public sealed partial class TimingHub
{
    public CompetitionInformation ReadCompetitionInformation()
    {
        lock (gate) return store.ReadCompetitionInformation();
    }

    public void SaveCompetitionInformation(CompetitionInformation information)
    {
        lock (gate)
        {
            var old = store.ReadCompetitionInformation();
            if (Engine.Teams.Count>0 && (!information.SnowboardMixedTeam || !information.SnowboardCross))
                throw new DomainException("已有混合团体报名，请保留单板混合团体项目");
            if (Engine.Divisions.Count>0 && (old.ReverseSecondRun!=information.ReverseSecondRun || old.FirstSeedCount!=information.FirstSeedCount || old.Quota!=information.Quota || old.SmallFinal!=information.SmallFinal || old.SkiCross!=information.SkiCross || old.SnowboardCross!=information.SnowboardCross))
                throw new DomainException("已确认抽签，不能修改项目、第二轮顺序、晋级人数或小决赛设置");
            store.SaveCompetitionInformation(information);
            Cloud?.Changed();
        }
    }

    internal void EnsureCompetitionCanSwitch()
    {
        lock (gate)
        {
            if (Engine.ActiveHeat != null)
                throw new DomainException("请先结束或取消当前计时组次，再切换赛事");
            if (Engine.OnlinePhone != null &&
                (Engine.Heats.Any(heat => !heat.Deleted && (heat.RecordingLive ||
                    heat.StopRecordingRequested && !heat.RecordingSaveConfirmed)) ||
                 FreshStatus(nativeQueue, Wire.NowUs(), QueueStatusMaxAgeUs) is { Length: > 0 }))
                throw new DomainException("手机录像尚未结束或上传队列有未完成文件，请先处理再切换赛事");
        }
    }
}
