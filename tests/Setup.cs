using System.Runtime.CompilerServices;

[assembly: CollectionBehavior(DisableTestParallelization = true)]   // they share the made-up user folder

namespace AgentTracker.Tests;

/// <summary>Points the app at an empty folder of its own, so no test ever reads the chats of whoever runs it.</summary>
internal static class Setup
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "AgentTracker.Tests-" + Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void Run()
    {
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", Path.Combine(Root, "claude"));
        Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(Root, "codex"));
        Directory.CreateDirectory(Projects);
        Directory.CreateDirectory(Codex);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Directory.Delete(Root, true); } catch (IOException) { } };
    }

    public static string Projects => Path.Combine(Root, "claude", "projects", "C--work");
    public static string Codex => Path.Combine(Root, "codex", "sessions");

    /// <summary>A new empty folder.</summary>
    public static string Folder() => Directory.CreateDirectory(Path.Combine(Root, Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>Removes every chat.</summary>
    public static void Clear()
    {
        foreach (var f in Directory.EnumerateFiles(Projects).Concat(Directory.EnumerateFiles(Codex))) File.Delete(f);
    }

    public static string Stamp(DateTime at) => at.ToUniversalTime().ToString("O");

    public static string User(DateTime at, string text) =>
        $$"""{"type":"user","timestamp":"{{Stamp(at)}}","uuid":"{{Guid.NewGuid()}}","cwd":"C:\\work","message":{"role":"user","content":"{{text}}"} }""";

    public static string Reply(DateTime at, string id, long input, long output, string content = "[]") =>
        $$"""{"type":"assistant","timestamp":"{{Stamp(at)}}","message":{"id":"{{id}}","model":"claude-opus-5-6","content":{{content}},"usage":{"input_tokens":{{input}},"output_tokens":{{output}} } } }""";

    public static string Tool(DateTime at, string id, string name, string input) =>
        Reply(at, id, 1, 1, $$"""[{"type":"tool_use","name":"{{name}}","input":{{input}} }]""");

    public static string Result(DateTime at) =>
        $$"""{"type":"user","timestamp":"{{Stamp(at)}}","message":{"role":"user","content":[{"type":"tool_result","content":"ok"}]} }""";

    public static string Limit(DateTime at, string text = "You've hit your session limit") =>
        $$"""{"type":"assistant","timestamp":"{{Stamp(at)}}","isApiErrorMessage":true,"error":"rate_limit","message":{"id":"x","model":"<synthetic>","content":[{"type":"text","text":"{{text}}"}]} }""";
}
