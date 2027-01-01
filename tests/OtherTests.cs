using static AgentTracker.Tests.Setup;

namespace AgentTracker.Tests;

public class OtherTests
{
    private static DateTime Utc(int y, int mo, int d, int h, int mi = 0) => new(y, mo, d, h, mi, 0, DateTimeKind.Utc);

    [Fact]
    public void ReadsResetTimes()
    {
        var now = Utc(2026, 12, 31, 20);
        Assert.Equal(Utc(2027, 1, 6, 1), Limits.ResetTime("Jan 6, 1am", "UTC", now));
        Assert.Equal(Utc(2027, 1, 6, 1), Limits.ResetTime("Jan 6, 2027, 1am", "UTC", now));
        Assert.Equal(Utc(2027, 1, 1, 5, 40), Limits.ResetTime("5:40am", "UTC", now));
        Assert.Equal(Utc(2026, 12, 31, 22), Limits.ResetTime("3pm", "America/Denver", now));
        Assert.Equal(Utc(2026, 7, 1, 21), Limits.ResetTime("3pm", "America/Denver", Utc(2026, 7, 1, 12)));   // summer time
        Assert.Null(Limits.ResetTime("soon", "UTC", now));
    }

    [Theory]
    [InlineData("Current week (all models)", null)]
    [InlineData("Current session", null)]
    [InlineData("Current week (Sonnet only)", "Sonnet")]
    [InlineData("Current week (Fable)", "Fable")]
    public void KnowsWhichModelALimitIsFor(string printed, string? model) => Assert.Equal(model, Limits.OnlyFor(printed));

    [Fact]
    public async Task StarterWaitsAfterAFailureAndForTheWeeklyLimit()
    {
        var file = Path.Combine(Folder(), "session.json");
        string? error = null;
        var s = new SessionStarter(file, _ => Task.FromResult(error)) { Enabled = true };
        var now = DateTime.UtcNow;
        LimitsView Weekly(double percent, string? model = null) => new(LimitState.Ok, now, [new("Weekly limit", percent, now.AddDays(2), model)]);

        Assert.Equal(StarterMove.Start, s.Next(Weekly(10), now));
        Assert.Equal(StarterMove.Wait, s.Next(Weekly(98), now));
        Assert.Equal(StarterMove.Start, s.Next(Weekly(100, "Fable"), now));   // the message goes to Haiku
        Assert.Equal(StarterMove.CheckLimits, s.Next(Weekly(10) with { AsOf = now.AddMinutes(-5) }, now));
        Assert.Equal(StarterMove.Wait, s.Next(new(LimitState.Ok, now, [new(Limits.SessionLabel, 1, now.AddHours(2)), .. Weekly(10).Windows]), now));

        error = "no network";
        await s.Start(default);
        Assert.Equal(StarterMove.Wait, s.Next(Weekly(10), now.AddMinutes(20)));
        Assert.Equal(StarterMove.Start, s.Next(Weekly(10) with { AsOf = now.AddMinutes(31) }, now.AddMinutes(31)));
    }

    [Theory]
    [InlineData("null", "", true)]
    [InlineData("""{"utilization":0,"resets_at":null}""", """{"kind":"session","percent":0,"resets_at":null},""", false)]
    [InlineData("""{"utilization":0,"resets_at":null}""", "", false)]
    public void APlanWithoutA5HourLimitStartsNoSessions(string fiveHour, string session, bool none)
    {
        using var doc = System.Text.Json.JsonDocument.Parse($$$$"""
            {"cachedUsageUtilization":{"fetchedAtMs":1798769226729,"utilization":{"five_hour":{{{{fiveHour}}}},
            "limits":[{{{{session}}}}{"kind":"weekly_all","percent":8,"resets_at":"2027-01-06T06:00:00+00:00"}]}}}
            """);
        var read = Limits.FromCache(doc.RootElement)!;
        Assert.Equal(none, read.NoSession);
        var s = new SessionStarter(Path.Combine(Folder(), "session.json"), _ => Task.FromResult<string?>(null)) { Enabled = true };
        Assert.Equal(none ? StarterMove.Wait : StarterMove.Start, s.Next(read, read.AsOf!.Value));
    }

    [Fact]
    public void KnowsFromThePrintedReportThatThereIsNo5HourLimit()
    {
        LimitView week = new("Weekly limit", 8, null), session = new(Limits.SessionLabel, 0, null);
        Assert.True(Limits.FromReport(DateTime.UtcNow, [week]).NoSession);
        Assert.False(Limits.FromReport(DateTime.UtcNow, [session, week]).NoSession);
    }

    [Fact]
    public void NothingStartsOnAnApiKey()
    {
        const string key = "ANTHROPIC_API_KEY";
        var before = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "test");
            Assert.Equal(key, ClaudeCli.BilledBy());
        }
        finally { Environment.SetEnvironmentVariable(key, before); }
    }

    [Fact]
    public void FindsNewerReleasesOnly()
    {
        static string Release(string tag, string url = "https://github.com/jthy10/AgentTracker/releases/download/v9.0.0/AgentTracker.exe") =>
            $$"""{"tag_name":"{{tag}}","assets":[{"name":"AgentTracker.exe","browser_download_url":"{{url}}","digest":"sha256:ab"}]}""";
        Assert.Equal(new(9, 0, 0), Updater.Newer(Release("v9.0.0"), new(1, 8, 0))!.Version);
        Assert.Null(Updater.Newer(Release("v1.8.0"), new(1, 8, 0)));
        Assert.Null(Updater.Newer(Release("v9.0.0", "https://example.com/AgentTracker.exe"), new(1, 8, 0)));
    }

    [Fact]
    public void LogLeavesPathsOut()
    {
        var folder = Folder();
        Log.Open(folder);
        Log.Error("Test", new IOException(@"The process cannot access the file 'C:\Users\someone\secret project\a.jsonl' because it is in use."));
        Log.Error("Test", new IOException(@"Can't open D:\some one\x.txt"));
        var text = File.ReadAllText(Path.Combine(folder, "errors.log"));
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("some", text);
        Assert.Contains("because it is in use", text);
    }

    [Fact]
    public void WarnsWhenTokenCountsDisappear()
    {
        Assert.Null(Health.Judge(0, 5, 3));
        Assert.Null(Health.Judge(0, 500, 30));
        Assert.NotNull(Health.Judge(0, 5, 20));
        Assert.NotNull(Health.Judge(1, 500, 0));
    }

    [Fact]
    public void ReportHoldsNoTextUnlessAsked()
    {
        Clear();
        var now = DateTime.UtcNow.AddMinutes(-5);
        File.WriteAllLines(Path.Combine(Projects, "r.jsonl"), [User(now, "Private words"), Reply(now.AddMinutes(1), "a", 1, 1)]);
        var before = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", "");
            Assert.DoesNotContain("Private", Report.Build(2, false));
            Assert.Contains("Private", Report.Build(2, true));
        }
        finally { Environment.SetEnvironmentVariable("PATH", before); Clear(); }
    }

    [Fact]
    public void ChatsThatNeedThePersonComeFirst() =>
        Assert.Equal([RunState.NeedsYou, RunState.Working, RunState.Limited, RunState.Done], new[] { RunState.Done, RunState.Limited, RunState.Working, RunState.NeedsYou }.OrderBy(Tracker.Rank));

    [Fact]
    public unsafe void NotificationStructureHasTheSizeWindowsExpects() => Assert.Equal(976, sizeof(Native.NotifyIcon));
}
