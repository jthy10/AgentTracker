using System.Text;

namespace AgentTracker;

/// <summary>Developer check: everything the tracker sees, and how good its time estimates have been. Safe to put in a public issue unless asked for the text.</summary>
public static class Report
{
    public static string Build(int days, bool text)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Agent Tracker {Updater.Current}, Windows {Environment.OSVersion.Version}");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Transcript.KeepHistory = true;
        var tracker = new Tracker { Days = days };
        var (chats, stops, codexLimits) = tracker.Poll();
        sb.AppendLine($"first read: {clock.ElapsedMilliseconds} ms");
        clock.Restart(); tracker.Poll();
        sb.AppendLine($"next read: {clock.ElapsedMilliseconds} ms");
        clock.Restart();
        var ledger = new UsageLedger(null);
        foreach (var u in ledger.Refresh(Timeout.InfiniteTimeSpan, default)!)
        {
            sb.AppendLine($"{u.Provider} since {u.Since:g}: today {u.Today}, 7 days {u.Week}, 30 days {u.Month}, lifetime {u.Lifetime}");
            foreach (var m in u.Models) sb.AppendLine($"  {m.Model}: {m.Used}");
        }
        sb.AppendLine($"usage, first count: {clock.ElapsedMilliseconds} ms");
        clock.Restart(); ledger.Refresh(Timeout.InfiniteTimeSpan, default);
        sb.AppendLine($"usage, next count: {clock.ElapsedMilliseconds} ms");
        sb.AppendLine($"Codex limits: as of {codexLimits?.AsOf:g}, {string.Join(", ", codexLimits?.Windows ?? [])}");
        sb.AppendLine($"records skipped: {Health.Skipped}, replies with a token count: {Health.Counted}, without: {Health.Uncounted}");
        foreach (var s in stops) sb.AppendLine($"stopped by limit: {(text ? s : $"{s.Model}, {s.Mode}, at {s.At:g}, resets {s.ResetsAt:g}")}");
        var limits = new Limits();
        var l = Task.Run(() => limits.Refresh(default)).Result;
        sb.AppendLine($"limits: {l.State}, as of {l.AsOf:g}, {string.Join(", ", l.Windows)} {(text ? limits.Problem : Log.Clean(limits.Problem ?? ""))}");
        int number = 0;
        foreach (var c in chats)
        {
            sb.AppendLine($"\n# {c.Provider}: {(text ? $"{c.Title} [{c.Project}]" : $"chat {++number}")} {c.Model}, context {c.Context:N0}, {c.State}, last {c.LastActivity:g}");
            foreach (var p in c.Prompts.Take(3))
            {
                sb.AppendLine($"  > {(text ? p.Text[..Math.Min(70, p.Text.Length)] : "prompt")}\n    {p.State} {p.Percent:0}% eta={p.Eta:hh\\:mm\\:ss} worked={p.Worked:hh\\:mm\\:ss} {p.Used} from {p.Start:g}{(text ? " | " + p.Activity : "")}");
                foreach (var s in p.Steps) sb.AppendLine($"      [{s.Status}] {(text ? s.Text : "step")} {s.Worked:hh\\:mm\\:ss} {s.Used.Fresh:N0} tokens");
            }
        }

        // Replay finished prompts: after every plan update, how close was the estimate to what then happened?
        var typical = Tracker.TypicalStep(tracker.Transcripts);
        var ratios = new List<double>();
        foreach (var t in tracker.Transcripts)
            foreach (var p in t.Prompts.Where(p => p.Wrapped))
                foreach (var (at, steps) in p.History.Where(h => h.At < p.WrappedAt && h.Steps.Any(s => s.Status != StepStatus.Done)))
                {
                    var then = new Prompt { Id = "", Text = "", Start = p.Start, Steps = steps };
                    var est = Estimator.For(then, s => t.Worked(s.Start!.Value, s.End ?? at), t.Worked(p.Start, at), typical).Remaining;
                    var real = t.Worked(at, p.WrappedAt!.Value);
                    if (real.TotalSeconds > 5) ratios.Add(est / real);
                }
        ratios.Sort();
        if (ratios.Count > 0)
            sb.AppendLine($"\nestimate / actual over {ratios.Count} points (typical step {typical.TotalSeconds:0}s): " +
                $"median {ratios[ratios.Count / 2]:0.00}, middle half {ratios[ratios.Count / 4]:0.00} to {ratios[ratios.Count * 3 / 4]:0.00}, " +
                $"within 2x: {100.0 * ratios.Count(r => r is >= 0.5 and <= 2) / ratios.Count:0}%");
        return sb.ToString();
    }
}
