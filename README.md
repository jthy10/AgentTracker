# Agent Tracker

A small Windows desktop app that shows what your Claude Code and Codex chats are doing right now: each prompt,
its sub-tasks, percent complete, time left, time worked, tokens used, your plan limits, and your lifetime token use.

<img src="docs/screenshot.png" width="430" alt="Agent Tracker with a Claude chat and a Codex chat running, their sub-tasks, and usage limits at the top (example data)">

## Install

Download `AgentTracker.exe` from the [latest release](https://github.com/jthy10/AgentTracker/releases/latest), put it in a
folder of its own, and run it. It needs 64-bit Windows 10 or 11 and nothing else.

The file isn't code-signed, so Windows may show a "Windows protected your PC" notice the first time.

It is one native program of about 5 MB that draws its own window, uses around 10 MB of memory, and rests while your chats do.

To build it yourself you need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and the
[Visual Studio Build Tools](https://visualstudio.microsoft.com/downloads/#build-tools-for-visual-studio-2022) with "Desktop development with C++":

Run this in **Developer PowerShell for VS**. In a plain PowerShell the build can stop with `'vswhere.exe' is not recognized`;
adding `C:\Program Files (x86)\Microsoft Visual Studio\Installer` to `PATH` fixes that.

```powershell
git clone https://github.com/jthy10/AgentTracker.git
cd AgentTracker
dotnet publish AgentTracker.csproj -c Release -o app
.\app\AgentTracker.exe
```

## What the numbers mean

| | |
|---|---|
| **Complete** | Finished sub-tasks, plus an estimated share of the one running. |
| **Time left** | A guess from the pace of this prompt so far. Expect it to be off by 2x fairly often. |
| **Worked** | Time the agent was active, without the gaps between turns or the time it waited for your answer. Waits for an approval are left out only while Agent Tracker is open to see them. |
| **Tokens** | New input plus output, subagents included. Cached input is shown separately because it is much larger and much cheaper. |
| **In context** | How much the model had in view on its latest reply. |
| **Limits** | Your plan limits (5-hour and weekly, or only weekly if your plan has no 5-hour one), checked every five minutes while a chat is working and every fifteen otherwise. |

Sub-tasks come from the task list that Claude Code keeps in the Claude desktop app, and from Codex's own plans. A prompt without one still
shows its time and tokens. Chats from the last 48 hours are listed; you can change that in the settings.
Chats that need you come first.

The refresh button at the top, next to the gear, reads your chats, token counts and Claude limits right away. It is blue while it
works, usually a few seconds. Codex limits still change only with Codex's next reply.

## Claude and Codex together or apart

Both share one list at first. In the settings, **In separate tabs** gives each its own tab at the top, with its own limits
and token counts.

Codex support reads the files in `.codex`, whichever Codex app wrote them. A few things differ from Claude:

- Its limits are the ones Codex noted with its last reply, so they can be old if you use Codex elsewhere too.
- Codex doesn't write down when it is waiting for your approval, so such a chat still shows as working.
- Continuing after a limit and starting sessions are for Claude only.

## Lifetime token usage

The chart button at the top, or a click on the token lines, shows today, the last 7 and 30 days, your lifetime total and
each model's share.

- It starts with every chat still on this PC. Claude Code deletes old chats, so use from before the oldest one can't be
  counted. From then on the count is kept, even after a chat is deleted.
- Copies are counted once: forked chats and subagents that start with their parent's history don't add it again.
- The count is in `usage.log` and `usage.json` next to the program. They hold times, model names, token counts and the
  paths of chat files, never any text from your chats. Keep them if you move the program.
- Use on other PCs or on the web, and requests that aren't saved as a chat, are not included.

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
- Each stop is resumed once, a chat at most three times a day, and never more than six hours after the limit that holds it
  up has reset. If your weekly limit is full too, the chat waits for that one, also when you restart Agent Tracker meanwhile.
- Limits for other models don't hold a chat up. A start that failed is tried up to three times; one that may have worked is
  not repeated.
- It doesn't run while an API key is set for Claude Code (such as `ANTHROPIC_API_KEY`), because that would be billed.
- It keeps the chat's permission mode, except that "bypass permissions" becomes "auto". In "manual" it will wait for you
  at the first approval.
- The folder must be one you have trusted in Claude Code.
- Spending caps and usage credits are never touched. With usage credits on, Claude may carry on past a limit using
  credits, and then there is no stop to resume from.

## Start a new 5-hour session after each reset

A 5-hour session starts with your first message, not at a fixed time. Turn this on and Agent Tracker sends one tiny
message whenever no session is running, so the clock is already ticking when you sit down and the next reset comes sooner.
It is off until you turn it on, and Agent Tracker has to stay open with the PC awake.

- The message goes to Haiku through `claude -p` with no tools and no project files, and isn't saved as a chat. It uses
  about 1,000 tokens, up to five times a day, and counts toward your weekly limit.
- It is sent only after a fresh check shows no session running. After a failure it waits 30 minutes.
- It doesn't run while an API key is set for Claude Code, because the message would be billed.
- It pauses when a weekly limit is nearly used up (98%), so it doesn't spend usage credits.
- It gives you earlier resets, not a bigger weekly limit.
- Some plans have weekly limits only. On those the switch is hidden and nothing is sent.

## Settings

The gear at the top opens the settings; the gear or Esc closes them.

- **Claude and Codex chats:** in one list, or in separate tabs.
- **Window:** keep it on top, or open it when you sign in to Windows. While chats continue or sessions start by themselves,
  closing the window only hides it and the app goes on from its icon near the clock. Right-click the icon to exit, or turn
  this off to make closing always exit.
- **Alerts:** show a notification that names the chat, flash the taskbar button or play a sound when a chat finishes, needs
  you or hits a limit. All start off.
- **Finished chats:** list the last 24 hours, 2 days or 7 days.
- **Updates:** turn the automatic check off. The button at the bottom still works.
- **Accounts:** sign in to Claude or Codex, or switch accounts. The buttons open the official sign-in (`claude auth login`
  or `codex login`) in your browser. You can also log out of either one on this PC; it asks first, then runs the official
  `claude auth logout` or `codex logout`.

## Updates

Agent Tracker checks this repository's releases when it opens and every six hours. When there is a newer one, the button at
the bottom changes to **Update** with "Update available" under it. Clicking it downloads the release, checks it against the
SHA-256 that GitHub lists, replaces the program and reopens it. Nothing is installed until you click.

## Privacy

Agent Tracker reads the files Claude Code and Codex already keep in your user folder (`.claude`, `.claude.json` and `.codex`).
It never changes them itself and never reads your login token. **Log out** asks the official `claude` or `codex` program to remove your sign-in, and signing in happens in those programs too. Its only network requests of its own go to GitHub, to look for and
download updates, and carry nothing about you or your chats. The limits check,
auto-resume and session starter run the official `claude` program, which contacts Anthropic as usual.

These files are not a documented format, so a Claude Code update may break something. The token usage panel says so when chats can't be read as
expected. Please open an issue if that happens, with the report from `AgentTracker.exe --report report.txt` and `errors.log` from
the program's folder if there is one. Neither holds text from your chats, chat titles or paths.

## Development

| File | Job |
|---|---|
| `JsonlTail.cs` | Reads only what was added to a transcript |
| `Transcript.cs` | Turns one transcript into prompts, sub-tasks, working time and tokens |
| `CodexTranscript.cs` | The same for one Codex chat |
| `CodexFinder.cs` | Finds Codex chats, their names and their subagents |
| `Calls.cs` | Reads the token use of single replies |
| `UsageLedger.cs` | Keeps the lifetime token count |
| `Tracker.cs` | Finds chats, works out their state, estimates time left |
| `Limits.cs` | Plan limits |
| `AutoResume.cs` | Decides when a chat may continue after a limit |
| `SessionStarter.cs` | Decides when to start a new 5-hour session |
| `Settings.cs` | The choices in the settings panel |
| `Updater.cs` | Finds and installs new releases |
| `ClaudeCli.cs` | Finds and runs the official `claude` program |
| `CodexCli.cs` | The same for the official `codex` program |
| `Log.cs` | The error log, and noticing when the chat files have changed |
| `Web.cs` | Downloads over HTTPS |
| `Json.cs` | The formats of this app's own small files |
| `MainWindow.cs` | What the window does, and the work that runs beside it |
| `Window.cs`, `Tray.cs` | The window and the icon near the clock, straight on Windows |
| `View.cs`, `Canvas.cs`, `Words.cs` | Layout, drawing, and how numbers and times are written |
| `Accessible.cs` | What screen readers see |
| `Native.cs` | The parts of Windows that are called directly |
| `Program.cs`, `Report.cs`, `Demo.cs` | The start, the developer report and made-up chats for screenshots |
| `tests/` | Tests; run them with `dotnet test tests` |

`AgentTracker.exe --report out.txt [days]` writes what the tracker sees, and how accurate past estimates were.
It leaves out titles, prompts and paths; add `--with-text` to include them, for your own eyes only.
`AgentTracker.exe --shot out.bmp --demo` renders the window with made-up chats; add `--settings` or `--usage` for
those panels, `--separate` for tabs and `--codex` for the Codex tab.

To release, raise `<Version>` in `AgentTracker.csproj`, commit, and push a matching tag such as `v1.8.0`. GitHub tests and builds
that commit and drafts the release; publishing the draft offers it to everyone.

[ZstdSharp](https://github.com/oleg-st/ZstdSharp) (MIT) reads the chats that Codex has compressed.

## License

[MIT](LICENSE). Not affiliated with Anthropic.
