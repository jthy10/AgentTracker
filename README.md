# Agent Tracker

A small Windows desktop app that shows what your Claude Code chats are doing right now: each prompt,
its sub-tasks, percent complete, time left, time worked, tokens used, and your plan limits.

<img src="docs/screenshot.png" width="430" alt="Agent Tracker with two running chats, their sub-tasks, and usage limits at the top (example data)">

## Install

Download `AgentTracker.exe` from the [latest release](https://github.com/jthy10/AgentTracker/releases/latest), put it in a
folder of its own, and run it. It needs 64-bit Windows 10 or 11 and nothing else.

The file isn't code-signed, so Windows may show a "Windows protected your PC" notice the first time.

To build it yourself you need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0):

```powershell
git clone https://github.com/jthy10/AgentTracker.git
cd AgentTracker
dotnet publish -c Release -o app
.\app\AgentTracker.exe
```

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

## Continue chats when limits reset

Turn this on under the limits, and chats that a usage limit cut off continue by themselves about three minutes after it
resets. It is off until you turn it on, and Agent Tracker has to stay open with the PC awake.

- It uses Claude Code's own background resume (`claude --bg --resume`). Follow or stop those chats with `claude agents`.
- If the chat is still open in the Claude app, Claude Code continues in a **copy** and leaves the original as it was.
  Don't continue the original too, or both will work on the same files.
- The three minutes let Claude Code's own auto-continue go first. A chat that has already moved on is left alone.
- Each stop is resumed once, a chat at most three times a day, and never more than six hours after the reset.
- It keeps the chat's permission mode, except that "bypass permissions" becomes "auto". In "manual" it will wait for you
  at the first approval.
- The folder must be one you have trusted in Claude Code.
- Spending caps and usage credits are never touched. With usage credits on, Claude may carry on past a limit using
  credits, and then there is no stop to resume from.

## Privacy

Agent Tracker reads the files Claude Code already keeps in your user folder (`.claude` and `.claude.json`).
It never changes them, never reads your login token, and makes no network requests of its own. The limits check and
auto-resume run the official `claude` program, which contacts Anthropic as usual.

These files are not a documented format, so a Claude Code update may break something. Please open an issue if it does.

## Development

| File | Job |
|---|---|
| `JsonlTail.cs` | Reads only what was added to a transcript |
| `Transcript.cs` | Turns one transcript into prompts, sub-tasks, working time and tokens |
| `Tracker.cs` | Finds chats, works out their state, estimates time left |
| `Limits.cs` | Plan limits |
| `AutoResume.cs` | Decides when a chat may continue after a limit |
| `ClaudeCli.cs` | Finds and runs the official `claude` program |
| `ViewModels.cs`, `MainWindow.xaml` | The window |

`AgentTracker.exe --report out.txt` writes everything the tracker sees, and how accurate past estimates were.
`AgentTracker.exe --shot out.png --demo` renders the window with made-up chats.

## License

[MIT](LICENSE). Not affiliated with Anthropic.
