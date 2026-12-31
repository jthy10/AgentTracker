using static AgentTracker.Tests.Setup;

namespace AgentTracker.Tests;

public class AutoResumeTests
{
    private readonly string _file = Path.Combine(Folder(), "resume.json");
    private int _starts;
    private Outcome _outcome;

    private AutoResume Make(bool on = true)
    {
        var r = new AutoResume(_file, (_, _) => { _starts++; return Task.FromResult(_outcome); });
        if (on) r.Enabled = true;
        return r;
    }

    private static LimitStop Stopped(DateTime resets, string model = "claude-opus-5-6", string id = "chat") => new(id, "Title", @"C:\work", model, "auto", resets.AddHours(-1), resets);
    private static LimitsView Reading(DateTime at, params LimitView[] windows) => new(LimitState.Ok, at, windows);
    private static readonly LimitView Room = new(Limits.SessionLabel, 5, DateTime.UtcNow.AddHours(4));

    [Fact]
    public void WaitsThreeMinutesAndGivesUpAfterSixHours()
    {
        var (r, now) = (Make(), DateTime.UtcNow);
        var s = Stopped(now);
        Assert.Null(r.Due([s], now.AddMinutes(2)));
        Assert.Same(s, r.Due([s], now.AddMinutes(3)));
        Assert.Null(r.Due([s], now.AddHours(6)));
        r.Enabled = false;
        Assert.Null(r.Due([s], now.AddMinutes(3)));
    }

    [Fact]
    public async Task ResumesOnceEvenAfterARestart()
    {
        var s = Stopped(DateTime.UtcNow.AddMinutes(-10));
        var r = Make();
        await r.Resume(s, default);
        Assert.Equal("Continued", r.Describe(s));
        Assert.Null(r.Due([s], DateTime.UtcNow.AddHours(1)));
        Assert.Null(Make(false).Due([s], DateTime.UtcNow.AddHours(1)));
    }

    [Fact]
    public async Task TriesASureFailureThreeTimes()
    {
        var s = Stopped(DateTime.UtcNow.AddMinutes(-10));
        var r = Make();
        _outcome = new("no network");
        for (int i = 1; i <= 3; i++)
        {
            Assert.Same(s, r.Due([s], DateTime.UtcNow.AddMinutes(11)));
            await r.Resume(s, default);
            Assert.Null(r.Due([s], DateTime.UtcNow));   // not again right away
        }
        Assert.Null(r.Due([s], DateTime.UtcNow.AddHours(1)));
        Assert.Equal("Couldn't resume", r.Describe(s));
        Assert.Contains("no network", r.Problem);
    }

    [Fact]
    public async Task NeverRepeatsAStartThatMayHaveWorked()
    {
        var s = Stopped(DateTime.UtcNow.AddMinutes(-10));
        var r = Make();
        _outcome = new("too slow", true);
        await r.Resume(s, default);
        Assert.Null(r.Due([s], DateTime.UtcNow.AddHours(1)));
        Assert.Equal("May have resumed", r.Describe(s));
    }

    [Fact]
    public async Task ACrashWhileStartingIsNotCalledASuccess()
    {
        var s = Stopped(DateTime.UtcNow.AddMinutes(-10));
        AutoResume? after = null;
        var r = new AutoResume(_file, (_, _) => { after = Make(false); return Task.FromResult(default(Outcome)); }) { Enabled = true };
        await r.Resume(s, default);
        Assert.Equal("May have resumed", after!.Describe(s));   // what a restart would find halfway
        Assert.Null(after.Due([s], DateTime.UtcNow.AddHours(1)));
    }

    [Fact]
    public async Task AtMostThreeTimesADay()
    {
        var r = Make();
        for (int i = 0; i < 3; i++) await r.Resume(Stopped(DateTime.UtcNow.AddMinutes(-10 - i)), default);
        var next = Stopped(DateTime.UtcNow.AddMinutes(-20));
        Assert.Null(r.Due([next], DateTime.UtcNow));
        Assert.NotNull(r.Due([next with { SessionId = "other" }], DateTime.UtcNow));
    }

    [Fact]
    public void AnotherModelsLimitDoesNotHoldAChatUp()
    {
        var (r, now) = (Make(), DateTime.UtcNow);
        var s = Stopped(now.AddMinutes(-10));
        Assert.True(r.Ready(Reading(now, Room, new("Weekly Fable", 100, now.AddDays(3), "Fable")), s, now));
        Assert.False(r.Ready(Reading(now, Room, new("Weekly Opus", 100, now.AddDays(3), "Opus")), s, now));
    }

    [Fact]
    public void WaitsForAFullWeeklyLimitInsteadOfGivingUp()
    {
        var (r, now) = (Make(), DateTime.UtcNow);
        var (s, weekly) = (Stopped(now.AddMinutes(-10)), now.AddDays(3));
        Assert.False(r.Ready(Reading(now, Room, new("Weekly limit", 100, weekly)), s, now));
        Assert.Null(r.Due([s], now.AddHours(1)));
        Assert.StartsWith("Resumes ", r.Describe(s));
        // Still known after a restart.
        Assert.Same(s, Make(false).Due([s], weekly.AddMinutes(4)));
        // A reading from before that reset proves nothing.
        Assert.False(r.Ready(Reading(weekly.AddMinutes(-1), Room), s, weekly));
        Assert.True(r.Ready(Reading(weekly.AddMinutes(4), Room), s, weekly.AddMinutes(4)));
    }

    [Fact]
    public void NeedsAFreshReading()
    {
        var (r, now) = (Make(), DateTime.UtcNow);
        var s = Stopped(now);
        Assert.False(r.Ready(Reading(now.AddMinutes(-1), Room), s, now));
        Assert.False(r.Ready(Reading(now.AddMinutes(1), Room) with { State = LimitState.Unavailable }, s, now));
    }

    [Fact]
    public void AnOldWaitingChatIsFoundAgainAfterARestart()
    {
        Clear();
        var stopped = DateTime.UtcNow.AddDays(-4);
        var f = Path.Combine(Projects, "waiting.jsonl");
        File.WriteAllLines(f, [User(stopped, "Go"), Limit(stopped.AddMinutes(1))]);
        File.SetLastWriteTimeUtc(f, stopped);

        Assert.Empty(new Tracker(Make()).Poll().Stops);
        var r = Make();
        r.Remember([Stopped(DateTime.UtcNow.AddDays(1), id: "waiting")], [], DateTime.UtcNow);
        var tracker = new Tracker(Make(false));
        Assert.Equal("waiting", Assert.Single(tracker.Poll().Stops).SessionId);
        // One that couldn't be read is not forgotten; one that moved on is.
        r.Remember([], ["waiting"], DateTime.UtcNow);
        Assert.True(r.IsPending("waiting"));
        r.Remember([], [], DateTime.UtcNow);
        Assert.False(Make(false).IsPending("waiting"));
        Clear();
    }

    [Fact]
    public async Task AFailedStartFromAnOlderVersionIsLeftAlone()
    {
        var s = Stopped(DateTime.UtcNow.AddMinutes(-10));
        await File.WriteAllTextAsync(_file, $$"""{"Enabled":true,"Attempts":{"{{s.Key}}":{"SessionId":"chat","At":"{{Stamp(DateTime.UtcNow.AddMinutes(-5))}}","Ok":false} } }""");
        var r = Make(false);
        Assert.True(r.Enabled);
        Assert.Null(r.Due([s], DateTime.UtcNow.AddHours(1)));
    }

    [Fact]
    public async Task NothingStartsWhenItCannotBeWrittenDown()
    {
        var r = Make();
        File.Delete(_file);
        Directory.CreateDirectory(_file);
        await r.Resume(Stopped(DateTime.UtcNow.AddMinutes(-10)), default);
        Assert.Equal(0, _starts);
        Assert.NotNull(r.Problem);
    }
}
