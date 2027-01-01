using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ObstacleTimer.Live;

// The local SQLite store already persists all results. Keep only the link,
// operator consent and last acknowledged upload here, outside exported events.
public sealed class Publication
{
    sealed record State(Guid Id, bool Enabled, DateTimeOffset? LastUpload, bool ShowNames=false, bool ShowTeams=false);
    readonly string file;
    readonly object gate = new();
    volatile State state;
    public Guid Id => state.Id;
    public Guid PersistentId()
    {
        lock(gate)
        {
            if(!File.Exists(file)) Save(state);
            return state.Id;
        }
    }
    public bool Enabled => state.Enabled;
    public bool ShowNames => state.ShowNames;
    public bool ShowTeams => state.ShowNames && state.ShowTeams;
    public void SetShowNames(bool value)
    {
        lock (gate)
        {
            if(value && !state.Enabled) throw new InvalidOperationException("请先开启同步");
            Save(state with { ShowNames = value, ShowTeams = value });
        }
    }
    public DateTimeOffset? LastUpload => state.LastUpload;

    public Publication(string directory, string? settingsRoot = null)
    {
        var db = new FileInfo(Path.Combine(directory, "timing.sqlite"));
        if (!db.Exists) throw new IOException("找不到赛事数据库");
        var identity = db.FullName.ToUpperInvariant() + "|" + db.CreationTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        file = Path.Combine(settingsRoot ?? Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "ObstacleTimer", "Live"), name + ".json");
        try
        {
            state = JsonSerializer.Deserialize<State>(File.ReadAllText(file)) ?? throw new JsonException();
            if (state.Id == Guid.Empty) throw new JsonException();
        }
        catch (FileNotFoundException) { state = new(Guid.NewGuid(), false, null); }
        catch (DirectoryNotFoundException) { state = new(Guid.NewGuid(), false, null); }
        catch (JsonException) { throw new IOException("观赛配置损坏，已阻止自动发布"); }
    }

    public void SetEnabled(bool enabled,bool? showNames=null)
    {
        lock (gate) Save(state with { Enabled = enabled, ShowNames = enabled && (showNames ?? state.ShowNames),
            ShowTeams = enabled && (showNames ?? state.ShowTeams) });
    }

    internal void Acknowledge(DateTimeOffset time)
    {
        lock (gate) Save(state with { LastUpload = time });
    }

    void Save(State next)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(next));
        File.Move(temp, file, true);
        state = next;
    }
}
