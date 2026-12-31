namespace AgentTracker;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Developer switches: --report <file> [days] writes what the tracker sees plus an estimate check, without any text
        // from the chats unless --with-text is added.
        // --shot <file.bmp> renders the window to a picture. Both exit when done.
        // Add --demo to use made-up chats, --earlier to unfold every chat, --settings or --usage for those panels,
        // and with --demo also --separate for tabs and --codex for the second one.
        if (args is ["--report", var report, ..]) { File.WriteAllText(report, Report.Build(args.Skip(2).Select(a => int.TryParse(a, out var n) ? n : 0).FirstOrDefault(n => n > 0, 2), args.Contains("--with-text"))); return; }
        if (args is ["--shot", var shot, ..]) { new MainWindow(shot, args).Run(); return; }

        Log.Open(AppContext.BaseDirectory);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => { if (e.ExceptionObject is Exception x) Log.Error("Crashed", x); };
        Updater.Finish(args is ["--updated", var old] && int.TryParse(old, out var id) ? id : null);

        // A developer can run a second copy beside the installed one by giving it a name of its own.
        var name = "AgentTracker" + Environment.GetEnvironmentVariable("AGENTTRACKER_INSTANCE");
        using var single = new Mutex(true, @"Local\" + name, out var first);
        if (!first) { MainWindow.ShowOther(name); return; }
        new MainWindow(null, args, name).Run();
    }
}
