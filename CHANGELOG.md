# Changelog

Versions follow [Semantic Versioning](https://semver.org).

## Unreleased

- New `scroll_at`: the mouse wheel over any point, for lists and side panels.
- Longer computer tasks: up to 20 steps (30 when thinking deeply).
- A look, act, check method for working the computer, in typed and voice modes.

- Web research is no longer saved as the owner's own facts.
- `file_read` reads only the owner's folders and treats the text as outside content.
- Background agents can no longer run macros or save lasting instructions.
- A new `.js` file and the Space key now need the usual permission.
- Agent teams no longer fail when the request that started them ends; stale "running" jobs are cleared.

- "Subah 6 baje", "raat 10 baje" and "कल सुबह 6 बजे" now mean the right half of the day.
- Words such as "markers", "novels" or "junk" are no longer read as month names.
- "Remind me tomorrow at 7" is set for tomorrow, not today.
- "Subah 6 baje alarm lagao" is understood.
- Late reminders say so in Hindi and Hinglish too, and a wake-up no longer reads out an empty reminder.
- Outside content can no longer overwrite a fact you repeated yourself.
- A database busy at the start of a transaction no longer disables later transactions.
- Background control now refuses protected apps, and sends no keys to a window showing a password field.
- "Click at a point" lands correctly with more than one monitor.
- Clicks, pastes and background actions are no longer reported as confirmed when nothing was checked.
- Typing keeps Tab characters, stops if you use the mouse or keyboard, and waits for held keys to be released.
- Shortcuts written as "control", "escape" or "return" work, and get the same safety checks.

## 0.9.0, December 2026

First public version.

- Talk or type in English, Hindi and Hinglish, with an optional wake word.
- Day planning, reminders, memory, research with sources, and visual explanations.
- Opens apps and files, controls media, and presses buttons in other windows, under a permission system with a full record and an emergency stop.
- Choice of AI: Gemini, OpenAI, Anthropic, OpenRouter, Groq, any OpenAI-format server, or an offline model.
- Offline voice, hearing and AI models, downloaded inside the app and checked before use.
- Installer for Windows 11 and Windows 10 (version 2004 or newer). Not yet tested on a real Windows 10 PC.
- An original eye design as an alternative to the default one.
