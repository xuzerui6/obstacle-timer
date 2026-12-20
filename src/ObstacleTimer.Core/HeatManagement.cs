using System.Globalization;
using System.Text.RegularExpressions;

namespace ObstacleTimer.Core;

public sealed partial class RaceEngine
{
    private static string CanonicalHeatName(string name)
    {
        name = name.Trim();
        if (name.Length == 0 || name.Length > 80 || name.Any(char.IsControl))
            throw new DomainException("组名请填写1到80个字，也可以直接填写组号");
        var number = Regex.Match(name, @"^(?:第\s*)?([0-9]+)(?:\s*组)?$");
        if (number.Success)
        {
            if (!int.TryParse(number.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int value) || value is < 1 or > 999999)
                throw new DomainException("组号请填写1到999999");
            return $"第 {value} 组";
        }
        return Regex.Replace(name, @"\s+", " ");
    }

    private static string HeatNameKey(string name)
    {
        try { return CanonicalHeatName(name); }
        catch (DomainException) { return name.Trim(); } // Existing legacy names must not block new groups.
    }

    private void UniqueHeatName(string name, string? except = null)
    {
        if (Heats.Any(h => !h.Deleted && h.Id != except &&
            string.Equals(HeatNameKey(h.Name), name, StringComparison.OrdinalIgnoreCase)))
            throw new DomainException("这个组号或组名已存在，请填写其他名称");
    }

    private string PrepareHeatName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            var used = Heats.Where(h => !h.Deleted).Select(h => HeatNameKey(h.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int number = 1;
            while (number <= 999999 && used.Contains($"第 {number} 组")) number++;
            if (number > 999999) throw new DomainException("请填写自定义组名");
            name = $"第 {number} 组";
        }
        name = CanonicalHeatName(name);
        UniqueHeatName(name);
        return name;
    }

    public void RenameHeat(string id, int version, string name)
    {
        var heat = EditableHeat(id, version);
        name = CanonicalHeatName(name);
        if (heat.Name == name) return;
        // Renaming never hides results, so post-heat review may still rename;
        // only deletion is protected for closed heats with confirmed scores.
        UniqueHeatName(name, id);
        string previous = heat.Name;
        heat.Name = name; heat.Version++;
        Audit(heat, "heatRenamed", $"修改组名：{previous} → {name}");
    }

    public void DeleteHeat(string id, int version)
    {
        var heat = GetHeat(id);
        if (heat.Deleted) return;
        if (heat.Mixed!=null || Divisions.Any(d=>d.Qualifiers.Contains(id)||d.Matches.Any(m=>m.HeatId==id)))
            throw new DomainException("此组关联已确认出发单或对阵表，不能删除");
        _ = EditableHeat(id, version);
        // Soft delete stays available after closure (original workflow):
        // results, recordings and history are retained and restorable.
        if (heat.RecordingLive || heat.State is HeatState.Armed or HeatState.Running || heat.AcceptingFinishes && !heat.Interrupted)
            throw new DomainException("本组正在发令、计时或录像，请先结束本组并停止手机录像，再删除");
        heat.State = HeatState.Closed; heat.AcceptingFinishes = false;
        heat.StopRecordingRequested = true; heat.RecordingStopped = true;
        heat.Deleted = true; heat.DeletedAt = DateTimeOffset.UtcNow; heat.Version++;
        foreach (var run in Members(heat)) run.HeatDeleted = true;
        Audit(heat, "heatDeleted", $"删除组次：{heat.Name}；成绩、录像和历史保留，可在已删除组次中恢复");
    }

    public sealed record PurgedHeat(string HeatId, string[] RunIds, string[] ImpulseIds);

    public static readonly TimeSpan DeletedHeatRetention = TimeSpan.FromDays(30);

    // Permanently removes soft-deleted heats whose retention window expired.
    // Legacy deletions without a timestamp start their window at first scan.
    public List<PurgedHeat> PurgeExpiredDeletedHeats(DateTimeOffset now)
    {
        var purged = new List<PurgedHeat>();
        foreach (var heat in Heats.Where(h => h.Deleted).ToList())
        {
            if (heat.DeletedAt == null) { heat.DeletedAt = now; continue; }
            if (now - heat.DeletedAt.Value < DeletedHeatRetention) continue;
            var runs = Members(heat).ToList();
            var impulseIds = new HashSet<string>();
            if (heat.Start != null) impulseIds.Add(heat.Start.EventId);
            foreach (var finish in heat.Finishes) impulseIds.Add(finish.Impulse.EventId);
            var retained = new HashSet<string>(Heats.Where(h => h.Id != heat.Id)
                .SelectMany(h => h.Finishes.Select(f => f.Impulse.EventId)
                    .Concat(h.Start == null ? [] : new[] { h.Start.EventId })));
            impulseIds.ExceptWith(retained);
            Heats.Remove(heat);
            Runs.RemoveAll(r => runs.Contains(r));
            BindingHistory.RemoveAll(b => b.HeatId == heat.Id);
            DeviceImpulses.RemoveAll(i => impulseIds.Contains(i.EventId));
            purged.Add(new PurgedHeat(heat.Id, runs.Select(r => r.Id).ToArray(), impulseIds.ToArray()));
        }
        return purged;
    }

    public void RestoreHeat(string id, int version, string name)
    {
        var heat = GetHeat(id);
        if (!heat.Deleted) return;
        if (heat.Version != version) throw new DomainException("组次已改变，请刷新后重试");
        name = CanonicalHeatName(name);
        UniqueHeatName(name, id);
        string previous = heat.Name;
        heat.Name = name; heat.Deleted = false; heat.DeletedAt = null;
        // Restore history without making a finished group receive new START/STOP events.
        heat.State = HeatState.Closed; heat.AcceptingFinishes = false; heat.Version++;
        foreach (var run in Members(heat)) run.HeatDeleted = false;
        Audit(heat, "heatRestored", $"恢复组次：{previous} → {name}；保留原成绩与原片");
    }
}
