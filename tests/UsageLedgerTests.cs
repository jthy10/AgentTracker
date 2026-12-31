using static AgentTracker.Tests.Setup;

namespace AgentTracker.Tests;

public class UsageLedgerTests : IDisposable
{
    private readonly string _folder = Folder();
    private string Log => Path.Combine(_folder, "usage.log");
    private static string Chat => Path.Combine(Projects, "ledger.jsonl");

    public UsageLedgerTests() => Clear();
    public void Dispose() => Clear();

    private static long Total(UsageLedger l) => l.Refresh(Timeout.InfiniteTimeSpan, default)!.Sum(p => p.Lifetime.Fresh);

    /// <summary>A saved count of 30 whose chat has since been deleted, and a newer chat with 5.</summary>
    private void DeletedChat()
    {
        File.WriteAllLines(Chat, [Reply(DateTime.UtcNow, "a", 20, 10)]);
        Assert.Equal(30, Total(new(_folder)));
        File.Delete(Chat);
        File.WriteAllLines(Path.Combine(Projects, "newer.jsonl"), [Reply(DateTime.UtcNow, "b", 3, 2)]);
    }

    [Fact]
    public void KeepsCountingAfterAChatIsDeleted()
    {
        DeletedChat();
        Assert.Equal(35, Total(new(_folder)));
        Assert.Equal(35, Total(new(_folder)));
    }

    [Fact]
    public void ALockedLogIsNeverWrittenOver()
    {
        DeletedChat();
        var before = File.ReadAllBytes(Log);
        UsageLedger l;
        using (File.Open(Log, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            l = new(_folder);
            Assert.NotNull(l.Problem);
            Assert.Throws<IOException>(() => Total(l));
        }
        l.Save();
        Assert.Equal(before, File.ReadAllBytes(Log));
        // Goes on by itself once the file is free.
        Assert.Equal(35, Total(l));
        Assert.Null(l.Problem);
        Assert.Equal(35, Total(new(_folder)));
    }

    [Fact]
    public void ACutOffLineCostsNothingElse()
    {
        DeletedChat();
        using (var f = File.Open(Log, FileMode.Append)) f.Write([1, 2, 3, 4, 5]);
        Assert.Equal(35, Total(new(_folder)));
        Assert.Equal(35, Total(new(_folder)));
        Assert.Empty(Directory.GetFiles(_folder, "*.damaged-*"));
    }

    [Fact]
    public void ADamagedLogIsKeptAside()
    {
        DeletedChat();
        using (var f = File.Open(Log, FileMode.Append)) f.Write(Enumerable.Repeat((byte)0xFF, 10_000).ToArray());
        Assert.Equal(35, Total(new(_folder)));
        Assert.Single(Directory.GetFiles(_folder, "*.damaged-*"));
    }

    [Fact]
    public void ALogDeletedWhileRunningIsWrittenAgainWhole()
    {
        DeletedChat();
        var l = new UsageLedger(_folder);
        Total(l);
        File.Delete(Log);
        File.AppendAllLines(Path.Combine(Projects, "newer.jsonl"), [Reply(DateTime.UtcNow, "c", 1, 1)]);
        Assert.Equal(37, Total(l));
        l.Save();
        Assert.Equal(37, Total(new(_folder)));
    }

    [Fact]
    public void ARepeatedReplyCountsOnce()
    {
        File.WriteAllLines(Chat, [Reply(DateTime.UtcNow, "a", 20, 1), Reply(DateTime.UtcNow, "a", 20, 10)]);
        File.WriteAllLines(Path.Combine(Projects, "copy.jsonl"), [Reply(DateTime.UtcNow, "a", 20, 10)]);
        Assert.Equal(30, Total(new(_folder)));
    }
}
