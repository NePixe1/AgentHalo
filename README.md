<a id="readme-top"></a>

<p align="center">
  <img src="assets/halo/hero-en.jpg" alt="Agent Halo — Eight agents. One light. Connor in profile with a blue status light on his right temple." width="100%">
</p>

<p align="center">
  <strong><a href="https://github.com/NePixe1/AgentHalo/releases/latest">Download Agent Halo</a></strong>　·　<a href="#install">Install</a>　·　<a href="#supported-agents">Supported agents</a>　·　<a href="README.zh-CN.md">简体中文</a>
</p>

<p align="center">Inspired by the light on Connor’s temple in <em>Detroit: Become Human</em>. Now on your desktop.</p>

<p align="center">
  <img src="assets/halo/desktop-en.svg" alt="Seven status lights for thinking, working, approval, interruption, completion, standby and offline." width="100%">
</p>

## See who needs you

Codex edits files while Claude Code runs tests. When Claude Code asks for permission, the halo [switches to it](https://github.com/NePixe1/AgentHalo/pull/36) and **pulses purple twice**. Your editor stays in focus.

- **Hover** to see the active agent, session, context, or remaining usage.
- **Double-click** to bring its app or terminal to the front.
- **When work finishes**, the halo flashes green twice, then breathes until you acknowledge it.

## Supported agents

| Platform | Supported agents | Requirement |
| --- | --- | --- |
| Windows | Codex, Claude Code, Grok Build, Pi, OpenCode, WorkBuddy, DeepSeek Harness; Antigravity desktop (opt-in) | Windows 10 or 11; .NET Framework 4.8 (usually preinstalled) |
| macOS | Codex, Claude Code, Grok Build, Pi; Antigravity (`agy`), OpenCode, and WorkBuddy (default off) | macOS 13 or later |

Right-click the halo and choose **Monitored Agents** to select your tools. The [Windows integration for eight agents](https://github.com/NePixe1/AgentHalo/pull/36) adds DeepSeek Harness, Antigravity desktop and automatic switching on approval requests.

## Install

Download the [latest GitHub release](https://github.com/NePixe1/AgentHalo/releases/latest).

### Windows

1. Download `AgentHalo-Windows-v*.zip`.
2. Extract the whole archive (do not run from inside the ZIP).
3. Double-click `AgentHalo.exe`. The halo appears near the upper-right of the primary display.

For the Antigravity desktop app, enable **Antigravity** in the tray's **Monitored Agents** menu. Agent Halo adds its own group to `~/.gemini/config/hooks.json` and reads local conversation state for the status light. With Antigravity selected, the panel shows separate five-hour and weekly limits for Gemini and Claude / GPT from the running desktop app. Unavailable limits show no data.

### macOS

1. Download `AgentHalo-macOS-*.dmg`.
2. Open the DMG and drag Agent Halo to Applications.
3. If macOS blocks the first launch, open System Settings > Privacy & Security,
   click Open Anyway, and confirm.
4. Launch it from Applications. Agent Halo is a menu bar app and does not show a Dock icon.

Official accounts do not need an OpenAI API key. When available, usage refresh reuses the provider login you already use.

## Quick usage

- **Drag** the halo to move it; it snaps lightly to screen edges.
- **Hover** for status and usage or session details. Click an icon at the top of the panel to switch between enabled agents.
- **Double-click** the halo to bring the focused agent’s app or terminal forward. If no host window is available, focus stays where it is.
- **Right-click** to choose **Monitored Agents** and the **Current Agent**, or access state previews, temporary pause, startup, always-on-top behavior, halo size (`75% / 100% / 125%`), **Reset Position**, and quit. At least one agent remains enabled; pause clears on the next launch.
- After a display change, an off-screen halo recovers to the primary display. On macOS, it can also return to its remembered display when that display reconnects.

## Status colors

| Color | Meaning |
| --- | --- |
| Amber (slow breathing) | Thinking / planning |
| Blue (fast breathing) | Running a command, search, edit, or tool |
| Green double flash → soft breath | Task finished and is waiting to be acknowledged |
| Purple double pulse | Waiting for approval, confirmation, or input |
| Red double flash | A failure or interruption that blocked the task |
| Stable green | The focused agent is running with no active task |
| Dim white | No monitored activity |

## Privacy

- Lifecycle and session content stay **on your machine**; chat and session bodies are not uploaded.
- Agent Halo does **not** read or store OpenAI API keys, and never displays keys or private endpoint details.
- Optional usage checks use credentials you already signed in with and call official provider endpoints.
- For Codex usage refresh, OAuth tokens are not stored in Agent Halo's cache. Its usage snapshot contains only an account hash, percentages, and reset times.

Implementation-level paths, hooks, and cache layout are documented in [AGENTS.md](AGENTS.md).

## Troubleshooting

### Windows SmartScreen

Personal Windows builds are not commercially code-signed, so SmartScreen may warn. Only run archives from a source you trust, and confirm the hash in `SHA256.txt`:

```powershell
Get-FileHash .\AgentHalo.exe -Algorithm SHA256
```

The reported hash must exactly match the value in `SHA256.txt`.

### Duplicate Grok Build hooks on macOS

Grok Build may also load Claude Code hooks from `~/.claude/settings.json` (compatibility mode). That can make the same Agent Halo status hook appear twice in a Grok session (`agent-halo-status` and `settings`). Behavior stays correct; the extra run is only redundant.

To keep only the Grok-native path, set in `~/.grok/config.toml`:

```toml
[compat.claude]
hooks = false
```

This disables Claude hook import only (not skills, rules, MCP, or Claude Code itself). Restart the Grok session for the change to take effect. Any *other* hooks kept only in `~/.claude/settings.json` will also stop running under Grok.

## Build from source

Prefer a [GitHub release](https://github.com/NePixe1/AgentHalo/releases/latest) for everyday use. Build from source when you want the latest tree, a local change, or to verify a packaging path yourself.

Clone the repository first, then run the platform steps from the **repo root**.

### macOS

**Requirements:** macOS 13 or later, and Xcode or the Command Line Tools (so `swift` is available).

```bash
# Build, package, run checks, and launch
bash ./scripts/run-macos.sh --verify

# Package only (no launch)
bash ./scripts/build-macos.sh
```

- App bundle: `outputs/AgentHalo-macOS/AgentHalo.app`
- Optional DMG after a successful package build: `bash ./scripts/create-dmg.sh`

Quit a running local build with the menu bar item, or:

```bash
pkill -x AgentHaloMac
```

### Windows

**Requirements:** Windows 10 or 11, and .NET Framework 4.8 so the C# compiler exists at:

`%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe`

```powershell
.\scripts\build-windows.ps1
```

- Output: `outputs\AgentHalo\AgentHalo.exe`
- Optional self-test after build:

```powershell
.\outputs\AgentHalo\AgentHalo.exe --self-test $env:TEMP\agent-halo-self-test.txt
```

Unsigned personal builds may trigger SmartScreen; release archives ship `SHA256.txt` for verification.

## Contributing

Architecture, shared-contract changes, diagnostics, and contributor checks are documented in **[AGENTS.md](AGENTS.md)**.

## License

This project is licensed under the [MIT License](LICENSE).

<p align="center">
  <a href="https://github.com/NePixe1/AgentHalo/releases">
  <img src="https://img.shields.io/github/downloads/NePixe1/AgentHalo/latest/total?style=flat&label=Downloads%20%40latest&labelColor=444&logo=github&logoColor=white&cacheSeconds=600" alt="Latest downloads">
  <img src="https://img.shields.io/github/downloads/NePixe1/AgentHalo/total?label=Total%20Downloads" alt="Total downloads">
  </a>
  <img src="https://img.shields.io/badge/license-MIT-14B8A6?style=flat" alt="MIT License"/>
</p>
