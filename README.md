# JARVIS 1.0.0 • Windows x64

[हिंदी में उपयोग और बैकअप](docs/START-HI.txt) · [Release notes](docs/RELEASE-1.0.md)

Start in Settings → Dashboard to check microphone, CPU speech, local model and approval state. Use Private pause to close the core and overlay before sensitive work. Run scripts/package.ps1 on a Windows machine with the .NET 10 SDK to build the installer.

<div align="center">

# JARVIS

**Autonomous AI Desktop Assistant for Windows — Voice, Vision, Skills & Multi-Agent Runtime**

[![Licence: MIT](https://img.shields.io/badge/licence-MIT-blue)](LICENSE)
![Windows 10 and 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)
[![GitHub](https://img.shields.io/badge/Praginii-JARVIS-181717?logo=github)](https://github.com/Praginii/JARVIS)

![The JARVIS cockpit, with demo data](docs/images/cockpit.jpg)

</div>

JARVIS plans your day, remembers what you tell it, explains things with pictures, finds and opens files and apps, can press buttons for you, and shows it all in a glass cockpit over your desktop.

**Contents:** [What it does](#what-it-does) · [Install](#install) · [Give it an AI](#give-it-an-ai) · [Use it](#use-it) · [Privacy](#privacy) · [Build it yourself](#build-it-yourself) · [Known limits](#known-limits) · [Contributing](#contributing) · [Licence](#licence)

It is free and open source. You bring your own AI: an online service with your own key, or a model that runs on your graphics card.

> This is an early version made by one person with the help of AI. Expect rough edges.

## What it does

- **Talk or type** in English, Hindi or Hinglish with natural Gemini Live voice (plus local wake word `"Jarvis"` tuned for English & Indian/Hindi accents).
- **Calibrated PC control**: UIA targeting (`screen_look` + `press`), labeled `0..1000` grid (`vision_grid`) and zoomed crops (`vision_zoom`), look-before-click guard, smooth cursor glide (`move_cursor`, `click_at`, `drag_at`), and full keyboard shortcuts (`hotkey`, `fast_paste`, `pc_batch`).
- **Direct file & code tools**: `file_write`, `file_read`, `file_mkdir`, `file_move`, `file_find`, `file_open`, and safe Recycle-Bin `file_trash` (files & folders) with on-screen **Approve / Decline** popups, `Ctrl+Alt+Y`/`N`, and voice approval.
- **Persistent Memory & Self-Learning**: `MEMORY.md`, `SOUL.md`, daily `memory/YYYY-MM-DD.md` logs, and `SkillWorkshop` (`data/skills/*.md` playbooks, web research via `skill_learn_web`, and log-based `self_improve` with deduplication).
- **Multi-Agent Background Runtime**: `agent_spawn` and `agent_team` run specialized workers (`researcher`, `planner`, `analyst`, `coder`) in parallel without blocking voice or stealing your cursor.
- **Direct Settings & Opt-in Admin Mode**: Click the **Settings** gear icon right on the bottom dock (or Controls → **Open Settings**). Use **Permissions → Restart as Admin** (`scripts/run-as-admin.ps1`) whenever you want elevated Windows UAC privileges.
- **Plans your day & researches visually**: Deadlines, reminders, YouTube single-tab search/play, and rich glass-cockpit explanations.
- **Your choice of AI**: Gemini, ChatGPT, Claude, OpenRouter, Groq, any OpenAI-compatible server, or local GPU models.

| Research with its sources | Deep focus, the original eye |
|---|---|
| ![Research window, with demo data](docs/images/research.jpg) | ![Deep focus in gold, with demo data](docs/images/deep-focus.jpg) |

## Install

1. Download `JARVIS-Setup-0.9.0.exe` from your releases page (or build it yourself below) and run it. It needs 64-bit Windows 11, or Windows 10 version 2004 or newer, about 300 MB, and no administrator rights.
2. Windows may say **"Windows protected your PC"**, because the installer isn't signed with a paid certificate. Compare the file's SHA-256 with the one in `SHA256.txt` on the same page, then choose *More info*, *Run anyway*. If they differ, don't run it.

   ```powershell
   Get-FileHash .\JARVIS-Setup-0.9.0.exe
   ```
3. JARVIS opens, and its first page asks for an AI key.

   ![The first page of the settings](docs/images/first-steps.jpg)

To remove it: Windows Settings, Apps, JARVIS. Your data is kept unless you tick the box.

## Give it an AI

You need one of these. All are set under **Settings, AI**; type `settings` to JARVIS to open it.

| Service | Where to get a key | Cost |
|---|---|---|
| Google Gemini | https://aistudio.google.com/apikey | has a free tier; also gives JARVIS its natural voice |
| OpenAI (ChatGPT) | https://platform.openai.com/api-keys | paid by use |
| Anthropic (Claude) | https://platform.claude.com/settings/keys | paid by use |
| OpenRouter | https://openrouter.ai/settings/keys | some models are free |
| Groq | https://console.groq.com/keys | has a free tier |
| Another address | anything that speaks the OpenAI format, such as Ollama or LM Studio | your own |

Paste the key and press Enter. JARVIS checks it, picks a model, and you can choose another one. Keys are encrypted for your Windows account and are sent only to the service they belong to. **Never show a key in a video or a screenshot, and never put one in the source code.**

Without the internet: **Settings, Offline** downloads a voice, speech recognition and an AI model. The last two need an NVIDIA card and the free [Microsoft Visual C++ runtime](https://aka.ms/vs/17/release/vc_redist.x64.exe); that page tells you if yours is missing.

## Use it

| Press | To |
|---|---|
| `Ctrl+Alt+V` | talk; press again to stop |
| `Ctrl+Alt+Space` | type (`Ctrl+Alt+I` if another program uses that) |
| `Ctrl+Alt+H` | open or close the cockpit |
| `Ctrl+Alt+X` | dismiss everything and stop speaking |
| `Ctrl+Alt+Y` / `N` | yes or no when it asks for permission |
| `Ctrl+Alt+End` | emergency stop, until you type `resume` |

Things to try: "what's my plan today", "add a task: edit the video by Friday", "explain black holes visually", "open Notepad", "find my invoice", "remember that I film on Sundays". English, Hindi and Hinglish work.

## Privacy

Your memory, tasks and keys stay on your PC, in `%LOCALAPPDATA%\Jarvis`. What you ask goes to the AI service you chose. Mail, memory and earlier chats are kept from an online AI unless you allow it. There is no account and no tracking. The full list is in [docs/SECURITY.md](docs/SECURITY.md).

## Build it yourself

You need Windows 10 or 11, the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [Git for Windows](https://git-scm.com/download/win). In Git Bash:

```bash
git clone https://github.com/Praginii/JARVIS.git
cd JARVIS
bash scripts/get-models.sh small   # three small voice models, about 20 MB
./run.sh                           # builds and starts JARVIS
./test.sh                          # runs the tests
```

A copy built this way keeps its data in its own `data` folder. To make the installer, in PowerShell 7:

```powershell
./scripts/package.ps1
```

How it is put together: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md). Connecting Google, GitHub or a phone: [docs/INTEGRATIONS.md](docs/INTEGRATIONS.md).

## Known limits

- Developed and tested on one Windows 11 PC. Windows 10 is supported by the code but has not been tested on a real one yet; reports are welcome.
- Offline speech recognition supports a separate CPU Whisper model. The local language model has separate hardware requirements.
- The small and medium offline models are offered but have had no real testing; the large one has.
- Pressing buttons in other apps works best in ordinary Windows apps and sometimes misses.
- FFmpeg is needed for cutting silence and making subtitles, and isn't included.

## Contributing

Bug reports, ideas and pull requests are welcome. Start with [CONTRIBUTING.md](CONTRIBUTING.md). Report a security problem [privately](.github/SECURITY.md), not in an issue. Changes are listed in [CHANGELOG.md](CHANGELOG.md).

## Licence

Licensed under the [MIT License](LICENSE) — **Copyright (c) 2026 Praginii** (for JARVIS modifications, features, and additions) and upstream **MIT** copyright retained as required by law (see [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md)). Third-party libraries and inspirations are documented in [docs/THIRD_PARTY_LICENSES.md](docs/THIRD_PARTY_LICENSES.md).

The optional red eye patterns in `src/Jarvis.Spatial/Fx.hlsl` are excluded from the MIT license (personal use only); the built-in golden **Deep Focus** design in Settings → Behaviour is covered by MIT.
