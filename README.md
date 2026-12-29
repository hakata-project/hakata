<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/banner-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="docs/banner-light.svg" />
  <img src="docs/banner-dark.svg" alt="Hakata — Desktop text translator for your own OpenAI-compatible API" width="100%" />
</picture>

<br />

[![Build](https://img.shields.io/github/actions/workflow/status/hakata-project/hakata/build-self-contained.yml?style=flat-square&label=build&labelColor=18181B)](https://github.com/hakata-project/hakata/actions/workflows/build-self-contained.yml)
[![Release](https://img.shields.io/github/v/release/hakata-project/hakata?style=flat-square&label=release&color=F5C518&labelColor=18181B)](https://github.com/hakata-project/hakata/releases)
[![.NET 10](https://img.shields.io/badge/.NET-10-F5C518?style=flat-square&labelColor=18181B)](https://dotnet.microsoft.com/)
[![License: AGPLv3](https://img.shields.io/badge/license-AGPLv3-27272A?style=flat-square&labelColor=18181B)](LICENSE)

<p>
  <strong>A desktop text translator that runs on your own provider: any OpenAI-compatible API, your key, your bill.</strong>
  <br />
  No forced subscriptions, no per-word pricing, no sending your text to a service you didn't choose.
  <br />
  Point Hakata at the endpoint you already pay for and translate on your own terms.
</p>

<p>
  <a href="https://gethakata.com"><strong>Website</strong></a> ·
  <a href="#installation"><strong>Download</strong></a> ·
  <a href="#features">Features</a> ·
  <a href="#providers">Providers</a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="#your-data-stays-yours">Privacy</a> ·
  <a href="#keyboard-shortcuts">Shortcuts</a>
</p>

<br />

<img src="docs/screenshot-dark.png" alt="Hakata, dark theme" width="100%" />

</div>

## Features

- **Quick Translate & tray** - a lightweight overlay triggered by a global hotkey or double-copy, with instant local language detection, its own provider, model and effort routing in a dedicated settings tab, and a system tray icon. On Linux, X11 sessions (for example Linux Mint Cinnamon) and native Wayland sessions are supported: the global hotkey and double Ctrl+C work on X11, while Wayland uses the Global Shortcuts portal and clipboard data-control (or bind a compositor shortcut to `hakata --quick-translate`).
- **Multiple providers** - every slot picks its own `provider · model`, cheap next to expensive, with optional HTTP proxy and custom headers.
- **Model routing** - a model and reasoning effort per tier, a cross-provider session model switcher in the header, plus formality, style, context, fidelity (`temperature`) and `max_tokens` options.
- **155 languages** - searchable pickers with favorite stars, *Detect Language* as the source, a swap button.
- **Context for short phrases** - in Quick Translate, turn the selected text (a chat, an email, a page, a UI) into context: the phrases you translate next get the right meaning, gender and tone, and an answer in your own language goes to the language of the context.
- **Auto-detect language routing** - with *Detect Language* as the source, rules map the detected language to a target (exact match or a `*` wildcard), separately for the main window and Quick Translate.
- **Alternatives & Word Insights** - other phrasings with reasons, plus inline underlined nuance variants across the main workspace and Quick Translate with optional auto-run, configurable limits, explanation language and an optional model of their own. Hovering an underlined word previews variants in the text, a click inserts exactly what is shown, and the model adjusts the phrase on request.
- **Back-translation & editing** - back-translate results with version diff highlighting, edit outputs directly and apply one-click variant substitutions.
- **Glossary** - per-language-pair and case-sensitivity rules to keep domain terms consistent.
- **Presets** - name a wording setup and recall it with <kbd>Ctrl</kbd>+<kbd>1</kbd>…<kbd>9</kbd>.
- **Long-text chunking** - context-aware splitting for long texts.
- **Transliteration** - a Latin-letter line under Cyrillic, Arabic, CJK and other non-Latin scripts.
- **Voice** - dictate instead of typing, or have the finished text read back to you.
- **History** - every translation, searchable and filterable, with starring and bulk delete.
- **Cost tracking** - tokens in and out, a price per model and a running total.
- **Profiles** - separate data folders with history, settings and keys, switchable without restart.
- **Multi-language UI** - the interface itself in English, German, Spanish, French, Japanese, Russian and Chinese, switchable live in Settings → Display.

## Requirements

- **An OpenAI-compatible endpoint** - OpenAI, OpenRouter, Gemini, DeepSeek, a local Ollama or LM Studio, which this build is tested against, or any other `/chat/completions` server you point it at.
- **Windows 10 or newer**, **Linux** (AppImage, X11 and native Wayland), or **macOS 15 or newer** (Apple Silicon and Intel) for prebuilt downloads.
- **Windows, Linux, or macOS for speech.** On Linux the app reaches PulseAudio and PipeWire through ALSA and needs `libasound2` and `libsndfile1` installed; macOS uses CoreAudio natively.

## Installation

### Windows

1. Download the latest [release](https://github.com/hakata-project/hakata/releases/latest) (`Hakata-win-Setup.exe` for automatic updates, or the portable zip).
2. Run `Hakata-win-Setup.exe` (or unzip and run `hakata.exe`). Self-contained: no .NET installation, no admin rights.

### Linux (AppImage)

1. Download `Hakata.AppImage` from the latest [release](https://github.com/hakata-project/hakata/releases/latest).
2. Make it executable and run it (`chmod +x Hakata.AppImage && ./Hakata.AppImage`). Self-contained and self-updating.

#### Wayland (KDE Plasma, GNOME)

Hakata runs natively on Wayland. Global hotkeys, double Ctrl+C and paste into other apps work out of the box on KDE Plasma; on other desktops you can bind a shortcut to `hakata --quick-translate`.

On KDE Plasma 6, pinning the popup and opening it next to your cursor need no setup either. Pinning adds a window rule to your Plasma settings that keeps the popup above fullscreen windows.

On **GNOME 49 and 50**, open Settings → Quick Translate, press **Install integration**, then log out and back in. This adds a small GNOME extension that ships with Hakata. It keeps the pinned popup on top, opens it next to your cursor, and enables double Ctrl+C and paste into other apps.

### macOS

1. Download `Hakata-osx-arm64-Setup.pkg` (Apple Silicon) or `Hakata-osx-x64-Setup.pkg` (Intel) from the latest [release](https://github.com/hakata-project/hakata/releases/latest) — or the matching `-Portable.zip` archive.
2. Install and run `Hakata`. Self-contained: no .NET installation required. Builds are ad-hoc signed, so you may need to allow the app in System Settings → Privacy & Security on first launch.

### Beta versions (Hakata Midnight)

New features come out first as Hakata Midnight. Turn on **Receive Hakata Midnight** in Settings → About to get it. It can have bugs, and it uses the same settings and history as the stable version. To go back, turn the switch off and press **Return to the stable version**, or just wait for the next stable release. Going back can lose some settings, so copy your data folder first if they matter to you.

### From source

```bash
git clone https://github.com/hakata-project/hakata.git
cd hakata
dotnet run --project src/hakata
```

## Providers

Anything that speaks `/chat/completions` works. These are the ones Hakata is actually tested against:

| provider | base URL | model |
| --- | --- | --- |
| OpenAI | `https://api.openai.com/v1` | `gpt-5.4-mini` |
| OpenRouter | `https://openrouter.ai/api/v1` | `google/gemini-3.8-flash` |
| Gemini | `https://generativelanguage.googleapis.com/v1beta/openai` | `gemini-4-helium` |
| DeepSeek | `https://api.deepseek.com/v1` | `deepseek-flash` |
| Ollama (local) | `http://localhost:11434/v1` | `translategemma:4b` |
| LM Studio (local) | `http://localhost:1234/v1` | `google/gemma-4-e4b` |

## Quick start

On the first run a three-step onboarding wizard walks you through adding a provider, picking models and setting preferences. Afterwards:

1. Open **Settings** with <kbd>Ctrl</kbd>+<kbd>,</kbd> (<kbd>Cmd</kbd>+<kbd>,</kbd> on macOS) and fill in a base URL, an API key and a model - or point it at a local server and leave the key empty.
2. Choose the language pair, or leave the source on *Detect Language*.
3. Type, paste or drop a text and press **Translate**.

## Your data stays yours

- **Local by default.** Settings, history and cached audio live in `%AppData%\hakata\profiles\default\` on Windows, `~/.config/hakata/profiles/default/` on Linux and `~/Library/Application Support/hakata/profiles/default/` on macOS; `HAKATA_HOME` moves them. Besides your provider, Hakata only contacts GitHub: it checks for updates at launch and loads the release notes once after an update. Both are on by default. In Settings → About you can turn off only the notes, or the check and the notes together.
- **History is encrypted at rest.** On Windows a key bound to your account (DPAPI) unlocks it, and on macOS the key is sealed in Keychain with AES-256-GCM (falling back to owner-only `0600` file permissions if Keychain is locked or unavailable); on Linux the key is a file only your user can read. Settings → Security can wrap it in a password, which is also how you move the folder to another machine.
- **Keys and cached audio are encrypted the same way.** An audio file is named after a keyed hash of its text, so it reveals nothing about what was said.
- **Logs stay on your machine.** They are in the `logs` folder of the profile; Settings → About → *Open logs* shows it. `hakata.log` records starts, updates, warnings and errors, with the model and the address of a request that failed, but not the texts you translate; only the first 160 characters of a provider's error message are copied as they came. `requests.log` appears only at the *Maximum* level and holds the requests to models and their answers (no audio), with your texts, unencrypted even in a password-protected profile. API keys are cut out of both. A file past 5 MB is kept once as `.old`. The *Off* level stops both; files already written stay until you delete them.
- **What it does not protect against:** something already running as you, on an unlocked machine. Full-disk encryption is the tool for that.

## Profiles

A profile is its own data folder: history, settings and keys. Settings → Profiles creates, renames and deletes them; **Switch** loads one in the current window without a restart, *Open in new instance* runs a second one next to it, and *Set as default* decides what a plain launch opens.

Hakata runs one instance per profile; a second launch brings the running window forward.

## Keyboard shortcuts

| Shortcut | Action |
| --- | --- |
| <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>T</kbd> | Open Quick Translate (default global hotkey) |
| <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>J</kbd> | Take the selected text as context for Quick Translate; with nothing selected, go on to the next reply (default global hotkey; off on Wayland until you choose one in Settings) |
| <kbd>Ctrl</kbd>+<kbd>Enter</kbd> | Translate, from anywhere |
| <kbd>Ctrl</kbd>+<kbd>K</kbd> | Focus the source box |
| <kbd>Ctrl</kbd>+<kbd>N</kbd> | New translation |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>V</kbd> | Paste into the source box |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>C</kbd> | Copy the translation |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>S</kbd> | Swap languages |
| <kbd>Ctrl</kbd>+<kbd>B</kbd> | Toggle the history sidebar |
| <kbd>Ctrl</kbd>+<kbd>1</kbd>…<kbd>9</kbd> | Jump to preset 1–9 (numpad works too) |
| <kbd>Ctrl</kbd>+<kbd>P</kbd> | Next preset |
| <kbd>Ctrl</kbd>+<kbd>,</kbd> | Settings |
| <kbd>Delete</kbd> | Delete the selected history entry |
| <kbd>Ctrl</kbd>+Click | Re-render audio (bypass the cache) |
| <kbd>Alt</kbd>+<kbd>S</kbd> / <kbd>Ctrl</kbd>+<kbd>L</kbd> | Star a row / clear search in pickers |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>Q</kbd> | Open Quick Translate popup |
| <kbd>Ctrl</kbd>+<kbd>K</kbd> in Quick Translate | Use the source text as context for the next translations, or write a context when there is no text; with a context, typed text waits for <kbd>Ctrl</kbd>+<kbd>Enter</kbd> |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>K</kbd> in Quick Translate | Add the source text to the context (the **+ Context** button) |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>Enter</kbd> in Quick Translate | Paste the translation into the app, or copy it when there is no app to paste into |
| <kbd>Ctrl</kbd>+<kbd>I</kbd> | Key nuances |
| <kbd>Esc</kbd> | Cancel the run, recording, or playback |

On macOS, press <kbd>Cmd</kbd> instead of <kbd>Ctrl</kbd>. The exceptions are the two global hotkeys: <kbd>Ctrl</kbd>+<kbd>Option</kbd>+<kbd>T</kbd> and <kbd>Ctrl</kbd>+<kbd>Option</kbd>+<kbd>J</kbd>.

## Contributing

If Hakata is useful to you, a star on GitHub helps other people find it.

Issues and pull requests are welcome on [GitHub](https://github.com/hakata-project/hakata). For a translation that went wrong, include the provider, model, language pair and text. Before sending a pull request, run the tests: `dotnet test tests/Hakata.Tests`.

Pull requests require agreeing to the short [Contributor License Agreement](CLA.md): you keep full copyright to your code and public source releases stay under an OSI-approved open-source license, while giving the project flexibility for future refactoring, app store builds, and dual licensing.

## License

[AGPLv3](LICENSE) © 2026 [regularentropy](https://github.com/regularentropy) ([website](https://regularentropy.github.io/))

Third-party components keep their own licenses: Avalonia, CommunityToolkit.Mvvm, Material.Icons.Avalonia, Markdown.Avalonia, Microsoft.EntityFrameworkCore.Sqlite, Microsoft.Extensions.DependencyInjection and NAudio are MIT; SQLite itself is public domain. The language detection tables are derived from [Tatoeba](https://tatoeba.org) sentences (CC BY 2.0 FR). The word forms that decide which glossary rules a text needs are derived from [Wikidata lexemes](https://www.wikidata.org/wiki/Wikidata:Lexicographical_data) (CC0).
