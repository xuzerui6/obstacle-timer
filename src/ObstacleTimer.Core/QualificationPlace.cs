namespace ObstacleTimer.Core;

public enum QualificationStatus { Qualified, CutoffTie, Outside }

public sealed record QualificationPlace(RaceRun Run, int Rank, QualificationStatus Status)
{
    public static QualificationPlace[] Calculate(IEnumerable<Heat> heats, IEnumerable<RaceRun> runs, int places)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(places);
        var ids = heats.Where(h => !h.Deleted && h.Phase == HeatPhase.Qualification)
            .Select(h => h.Id).ToHashSet();
        var scores = runs.Where(r => r.HeatId != null && ids.Contains(r.HeatId)
                && r.TimingMethod == "timy-device" && RaceEngine.RankOf(r, []) != null)
            .Select(r => (Run: r, Score: r.Profile!.Round(r.ElapsedUs!.Value)))
            .OrderBy(x => x.Score)
            .DistinctBy(x => x.Run.Athlete.Bib)
            .GroupBy(x => x.Score);
        var result = new List<QualificationPlace>();
        foreach (var group in scores)
        {
            int rank = result.Count + 1;
            var status = rank > places ? QualificationStatus.Outside
                : result.Count + group.Count() > places ? QualificationStatus.CutoffTie
                : QualificationStatus.Qualified;
            foreach (var entry in group)
                result.Add(new(entry.Run, rank, status));
        }
        return result.ToArray();
    }
}
