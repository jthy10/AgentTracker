# Agent Tracker

A small Windows desktop app that shows what your Claude Code chats are doing right now: each prompt,
its sub-tasks, percent complete, time left, time worked, tokens used, and your plan limits.

<img src="docs/screenshot.png" width="430" alt="Agent Tracker with two running chats, their sub-tasks, and usage limits at the top (example data)">

## Install

You need Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/jthy10/AgentTracker.git
cd AgentTracker
dotnet publish -c Release -o app
.\app\AgentTracker.exe
```

To keep it handy, make a desktop shortcut to `app\AgentTracker.exe`. Close the app before rebuilding.

## What the numbers mean

| | |
|---|---|
| **Complete** | Finished sub-tasks, plus an estimated share of the one running. |
| **Time left** | A guess from the pace of this prompt so far. Expect it to be off by 2x fairly often. |
| **Worked** | Time the agent was active, without the gaps between turns. |
| **Tokens** | New input plus output, subagents included. Cached input is shown separately because it is much larger and much cheaper. |
| **In context** | How much the model had in view on its latest reply. |
| **Limits** | Your 5-hour and weekly plan limits, checked every five minutes. |

Sub-tasks come from the task list that Claude Code keeps in the Claude desktop app. A prompt without one still
shows its time and tokens. Chats from the last 48 hours are listed.

## Usage limits

Limits come from Claude Code's own `/usage` report, which spends no tokens. If you only use the desktop app,
Claude Code may need its own sign-in first: the app shows a **Sign in** button that opens the official one.

## Privacy

Agent Tracker reads the files Claude Code already keeps in your user folder (`.claude` and `.claude.json`).
It never changes them, never reads your login token, and makes no network requests of its own. The limits check
runs the official `claude` program, which contacts Anthropic as usual.

These files are not a documented format, so a Claude Code update may break something. Please open an issue if it does.

## Development

| File | Job |
|---|---|
| `JsonlTail.cs` | Reads only what was added to a transcript |
| `Transcript.cs` | Turns one transcript into prompts, sub-tasks, working time and tokens |
| `Tracker.cs` | Finds chats, works out their state, estimates time left |
| `Limits.cs` | Plan limits |
| `ViewModels.cs`, `MainWindow.xaml` | The window |

`AgentTracker.exe --report out.txt` writes everything the tracker sees, and how accurate past estimates were.
`AgentTracker.exe --shot out.png --demo` renders the window with made-up chats.

## License

[MIT](LICENSE). Not affiliated with Anthropic.
