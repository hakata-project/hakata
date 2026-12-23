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

- **385 languages** - searchable pickers with favorite stars, *Detect Language* as the source, a swap button.
- **Auto-detect language routing** - with *Detect Language* as the source, rules map the detected language to a target (exact match or a `*` wildcard), separately for the main window and Quick Translate.
- **Quick Translate & tray** - a lightweight overlay triggered by a global hotkey or double-copy, with instant local language detection, its own provider, model and effort routing in a dedicated settings tab, and a system tray icon.
- **Model routing** - a model and reasoning effort per tier, plus formality, style, context, fidelity (`temperature`) and `max_tokens` options.
- **Multiple providers** - every slot picks its own `provider · model`, cheap next to expensive, with optional HTTP proxy and custom headers.
- **Glossary** - per-language-pair and case-sensitivity rules to keep domain terms consistent.
- **Back-translation & editing** - back-translate results with version diff highlighting, edit outputs directly and apply one-click variant substitutions.
- **Alternatives** - other phrasings, each with a reason, plus nuance variants for unsure words.
- **Long-text chunking** - context-aware splitting for long texts.
- **Presets** - name a wording setup and recall it with <kbd>Ctrl</kbd>+<kbd>1</kbd>…<kbd>9</kbd>.
- **History** - every translation, searchable and filterable, with starring and bulk delete.
- **Cost tracking** - tokens in and out, a price per model and a running total.
- **Voice** - dictate instead of typing, or have the finished text read back to you.
- **Transliteration** - a Latin-letter line under Cyrillic, Arabic, CJK and other non-Latin scripts.
- **Profiles** - separate data folders with history, settings and keys, switchable without restart.
- **Multi-language UI** - the interface itself in English, German, Spanish, French, Japanese, Russian and Chinese, switchable live in Settings → Display.

## Requirements

- **An OpenAI-compatible endpoint** - Opper or OpenRouter, the two this build is tested against, or any other `/chat/completions` server you point it at.
- **Windows 10 or newer** for the prebuilt download. Linux has its own build; macOS runs from source.
- **Windows or Linux for speech.** On Linux the app reaches PulseAudio and PipeWire through ALSA and needs `libasound2` and `libsndfile1` installed; on macOS it runs, but speech reports itself unavailable.

## Installation

### Windows

1. Download the latest [release](https://github.com/hakata-project/hakata/releases/latest) (`Hakata-win-Setup.exe` for automatic updates, or the portable zip).
2. Run `Hakata-win-Setup.exe` (or unzip and run `hakata.exe`). Self-contained: no .NET installation, no admin rights.

### Linux (AppImage)

1. Download `Hakata-linux.AppImage` from the latest [release](https://github.com/hakata-project/hakata/releases/latest).
2. Make it executable and run it (`chmod +x Hakata-linux.AppImage && ./Hakata-linux.AppImage`). Self-contained and self-updating.

### From source

```bash
git clone https://github.com/hakata-project/hakata.git
cd hakata
dotnet run --project src/hakata
```

## Providers

Anything that speaks `/chat/completions` works. These two are the ones Hakata is actually tested against:

| provider | base URL | model |
| --- | --- | --- |
| Opper | `https://api.opper.ai/v3/compat` | `melious/glm-5.3-flash`, `melious/deepseek-v4.1-flash` |
| OpenRouter | `https://openrouter.ai/api/v1` | `google/gemini-3.8-flash` |

## Quick start

On the first run a three-step onboarding wizard walks you through adding a provider, picking models and setting preferences. Afterwards:

1. Open **Settings** with <kbd>Ctrl</kbd>+<kbd>,</kbd> and fill in a base URL, an API key and a model - or point it at a local server and leave the key empty.
2. Choose the language pair, or leave the source on *Detect Language*.
3. Type, paste or drop a text and press **Translate**.

## Your data stays yours

- **Local by default.** Settings, history and cached audio live in `%AppData%\hakata\profiles\default\` on Windows and `~/.config/hakata/profiles/default/` on Linux; `HAKATA_HOME` moves them. Besides your provider, the only request is the GitHub update check, on by default and one toggle away in Settings → About.
- **History is encrypted at rest.** On Windows a key bound to your account (DPAPI) unlocks it, so a copied history file is unreadable without it; elsewhere the key is a file only your user can read. Settings → Display can wrap it in a password, which is also how you move the folder to another machine.
- **Keys and cached audio are encrypted the same way.** An audio file is named after a keyed hash of its text, so it reveals nothing about what was said.
- **What it does not protect against:** something already running as you, on an unlocked machine. Full-disk encryption is the tool for that.

## Profiles

A profile is its own data folder: history, settings and keys. Settings → Profiles creates, renames and deletes them; **Switch** loads one in the current window without a restart, *Open in new instance* runs a second one next to it, and *Set as default* decides what a plain launch opens.

Hakata runs one instance per profile. A second launch brings the running window forward on Windows; elsewhere an exclusive lock keeps it to one.

## Keyboard shortcuts

| Shortcut | Action |
| --- | --- |
| <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>T</kbd> | Open Quick Translate (default global hotkey) |
| <kbd>Ctrl</kbd>+<kbd>Enter</kbd> | Translate, from anywhere |
| <kbd>Ctrl</kbd>+<kbd>K</kbd> | Focus the source box |
| <kbd>Ctrl</kbd>+<kbd>N</kbd> | New translation |
| <kbd>Ctrl</kbd>+<kbd>,</kbd> | Settings |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>V</kbd> | Paste |
| <kbd>Ctrl</kbd>+<kbd>1</kbd>…<kbd>9</kbd> | Jump to preset 1–9 (numpad works too) |
| <kbd>Ctrl</kbd>+<kbd>P</kbd> | Next preset |
| <kbd>Esc</kbd> | Cancel the run, or drop a recording |

## Contributing

Issues and pull requests are welcome on [GitHub](https://github.com/hakata-project/hakata). For a translation that went wrong, include the provider, model, language pair and text. Before sending a pull request, run the tests: `dotnet test tests/Hakata.Tests`.

Pull requests require agreeing to the short [Contributor License Agreement](CLA.md): you keep full copyright to your code and public source releases stay under an OSI-approved open-source license, while giving the project flexibility for future refactoring, app store builds, and dual licensing.

## License

[AGPLv3](LICENSE) © 2026 [regularentropy](https://github.com/regularentropy) ([website](https://regularentropy.github.io/))

Third-party components keep their own licenses: Avalonia, CommunityToolkit.Mvvm, Material.Icons.Avalonia, Markdown.Avalonia, Microsoft.EntityFrameworkCore.Sqlite, Microsoft.Extensions.DependencyInjection and NAudio are MIT; SQLite itself is public domain.
