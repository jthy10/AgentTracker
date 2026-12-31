using static AgentTracker.Tests.Setup;

namespace AgentTracker.Tests;

public class TranscriptTests
{
    private static readonly DateTime T = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private static Transcript Read(params string[] lines)
    {
        var f = Path.Combine(Folder(), "chat.jsonl");
        File.WriteAllLines(f, lines);
        var t = new Transcript(f);
        t.Poll();
        return t;
    }

    private static CodexTranscript ReadCodex(params string[] lines)
    {
        var f = Path.Combine(Folder(), "chat.jsonl");
        File.WriteAllLines(f, lines);
        var t = new CodexTranscript(f);
        t.Poll();
        return t;
    }

    [Theory]
    [InlineData("""{"type":"assistant","timestamp":"2026-12-01T12:00:01Z","message":"text"}""")]
    [InlineData("""{"type":"assistant","timestamp":"2026-12-01T12:00:01Z","message":{"id":"\ud83d","model":"m","content":[],"usage":{}}}""")]
    [InlineData("""{"type":"user","timestamp":"2026-12-01T12:00:01Z","message":{"content":"cut \ud83d"}}""")]
    [InlineData("""{"type":"user","timestamp":"2026-12-01T12:00:01Z","message":{"content":[1]}}""")]
    [InlineData("""["type":"user"]""")]
    [InlineData("""["x",{"type":"user"}]""")]
    public void OddRecordIsSkippedAndTheRestIsRead(string odd)
    {
        var t = Read(User(T, "First"), odd, User(T.AddMinutes(1), "Second"));
        Assert.Equal("Second", t.Prompts[^1].Text);
    }

    [Theory]
    [InlineData("null", "1")]
    [InlineData("\"12\"", "1")]
    [InlineData("12", "1798700000000")]
    [InlineData("12", "9999999999999999")]
    public void OddCodexLimitsAreNotFatal(string percent, string resets)
    {
        var t = ReadCodex($$$"""{"timestamp":"{{{Stamp(T)}}}","type":"event_msg","payload":{"type":"token_count","rate_limits":{"primary":{"used_percent":{{{percent}}},"window_minutes":300,"resets_at":{{{resets}}} } } } }""",
            $$$"""{"timestamp":"{{{Stamp(T)}}}","type":"event_msg","payload":{"type":"user_message","message":"Hello"} }""");
        Assert.Equal("Hello", Assert.Single(t.Prompts).Text);
    }

    [Fact]
    public void WaitingForAnAnswerIsNotWork()
    {
        var t = Read(User(T, "Go"), Tool(T.AddMinutes(1), "a", "AskUserQuestion", "{}"), Result(T.AddMinutes(61)), Reply(T.AddMinutes(62), "b", 1, 1));
        Assert.Equal(TimeSpan.FromMinutes(2), t.Worked(T, T.AddMinutes(62)));
        // Also for a stretch that starts or ends in the middle of the wait.
        Assert.Equal(TimeSpan.FromMinutes(1), t.Worked(T.AddMinutes(30), T.AddMinutes(62)));
        Assert.Equal(TimeSpan.FromMinutes(1), t.Worked(T, T.AddMinutes(30)));
    }

    [Fact]
    public void WaitingForAnApprovalIsNotWork()
    {
        var t = Read(User(T, "Go"), Tool(T.AddMinutes(1), "a", "Bash", "{}"));
        t.Approval(true, T.AddMinutes(1));
        t.Approval(true, T.AddMinutes(5));
        t.Approval(false, T.AddMinutes(11));
        Assert.Equal(TimeSpan.FromMinutes(3), t.Worked(T, T.AddMinutes(13)));
    }

    [Fact]
    public void StepsWithTheSameWordsKeepTheirOwnState()
    {
        const string plan = """{"items":[{"content":"Run tests","status":"STATUS"},{"content":"Fix","status":"NEXT"},{"content":"Run tests","status":"pending"}]}""";
        var t = Read(User(T, "Go"),
            Tool(T.AddMinutes(1), "a", "mcp__x__update_plan", plan.Replace("STATUS", "in_progress").Replace("NEXT", "pending")),
            Tool(T.AddMinutes(2), "b", "mcp__x__update_plan", plan.Replace("STATUS", "completed").Replace("NEXT", "in_progress")),
            Tool(T.AddMinutes(3), "c", "mcp__x__update_plan", plan.Replace("STATUS", "completed").Replace("NEXT", "in_progress")));
        var steps = t.Prompts[^1].Steps;
        Assert.Equal([StepStatus.Done, StepStatus.Active, StepStatus.Pending], steps.Select(s => s.Status));
        Assert.Equal((T.AddMinutes(1), T.AddMinutes(2)), (steps[0].Start!.Value, steps[0].End!.Value));
    }

    [Fact]
    public void CountingTheSameHelpersAgainIsNoChange()
    {
        var chat = Read(User(T, "Go"), Reply(T.AddMinutes(1), "a", 10, 5));
        var helper = Read(Reply(T.AddMinutes(1), "h", 100, 50));
        chat.CountHelpers([helper]);
        var version = chat.Version;
        chat.CountHelpers([helper]);
        Assert.Equal(version, chat.Version);
        Assert.Equal(165, chat.Used(T, T.AddHours(1)).Fresh);
    }

    [Fact]
    public void LimitStopIsFound()
    {
        var t = Read(User(T, "Go"), Limit(T.AddMinutes(1), "You've hit your session limit · resets 5pm (UTC)"));
        Assert.Equal(T.AddHours(5), t.Limit!.Value.ResetsAt);
        Assert.False(t.TurnOpen);
    }
}
