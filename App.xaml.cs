using System.IO;
using System.Windows;

namespace AgentTracker;

public partial class App : Application
{
    private Mutex? _single;
    private EventWaitHandle? _show;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Developer switches: --report <file> writes what the tracker sees plus an estimate check,
        // --shot <file> renders the window to a PNG. Both exit when done.
        // Add --demo to use made-up chats and --earlier to unfold every chat.
        if (e.Args is ["--report", var report]) { File.WriteAllText(report, AgentTracker.Report.Build()); Shutdown(); return; }
        if (e.Args is ["--shot", var shot, ..]) { new MainWindow(shot, e.Args).Show(); return; }

        if (Environment.ProcessPath is { } exe)
            Updater.Finish(exe, e.Args is ["--updated", var old] && int.TryParse(old, out var id) ? id : null);

        _single = new Mutex(true, @"Local\AgentTracker", out var first);
        _show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AgentTracker.Show");
        if (!first) { _show.Set(); Shutdown(); return; }

        var w = new MainWindow();
        ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => Dispatcher.BeginInvoke(w.BringForward), null, -1, false);
        w.Show();
    }
}
