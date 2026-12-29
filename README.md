<div align="center">

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/banner-dark.svg" />
  <source media="(prefers-color-scheme: light)" srcset="docs/banner-light.svg" />
  <img src="docs/banner-dark.svg" alt="Hakata: a desktop text translator for your own OpenAI-compatible API" width="100%" />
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
  <a href="https://docs.gethakata.com">Docs</a> ·
  <a href="#features">Features</a> ·
  <a href="#providers">Providers</a> ·
  <a href="#your-data-stays-yours">Privacy</a> ·
  <a href="#keyboard-shortcuts">Shortcuts</a>
</p>

<br />

<img src="docs/screenshot-dark.png" alt="Hakata, dark theme" width="100%" />

</div>

## Features

- **Quick Translate** - press a hotkey or copy the same text twice, and the translation appears in a small popup.
- **Context for short phrases** - make the chat or email you are answering the context, and your replies come out with the right meaning, gender and tone.
- **Your models** - cheap next to expensive: each quality tier can use its own provider and model.
- **Alternatives & Word Insights** - other phrasings with reasons, and word variants you can click into the text.
- **Back-translation** - check the meaning, with the differences highlighted.
- **Glossary & presets** - keep your terms consistent and switch styles with <kbd>Ctrl</kbd>+<kbd>1</kbd>…<kbd>9</kbd>.
- **155 languages** - with auto-detect and your own routing rules.
- **Voice** - dictate, or listen to the result.
- **History & costs** - searchable history, token counts and a running total.
- **Profiles** - separate history, settings and keys, switched without a restart.

Long texts are translated in parts, other scripts get a Latin transliteration, and the interface speaks seven languages. Everything else is in the [docs](https://docs.gethakata.com).

## Installation

You need Windows 10 or newer, Linux (X11 or Wayland) or macOS 15 or newer, and an OpenAI-compatible API, cloud or local.

### Windows

Download `Hakata-win-Setup.exe` (updates itself) or the portable zip from the [latest release](https://github.com/hakata-project/hakata/releases/latest). No .NET or admin rights needed.

### Linux

Download `Hakata.AppImage` from the [latest release](https://github.com/hakata-project/hakata/releases/latest) and run it. It updates itself. Speech needs `libasound2` and `libsndfile1`.

```bash
chmod +x Hakata.AppImage && ./Hakata.AppImage
```

KDE Plasma needs no setup. On GNOME 49 and 50 Wayland, press **Install integration** in Settings → Quick Translate, then log out and back in. For other desktops, see [Wayland setup](https://docs.gethakata.com/docs/quick-translate/wayland-and-macos).

### macOS

Download `Hakata-osx-arm64-Setup.pkg` (Apple Silicon) or `Hakata-osx-x64-Setup.pkg` (Intel) from the [latest release](https://github.com/hakata-project/hakata/releases/latest). Portable zips are there too. Builds are ad-hoc signed, so on first launch you may need to allow the app in System Settings → Privacy & Security.

### Beta versions and source

New features come out first in **Hakata Midnight**: turn it on in Settings → About. It can have bugs, and going back to stable can lose some settings, so copy your [data folder](https://docs.gethakata.com/docs/reference/cli-and-environment) first.

```bash
git clone https://github.com/hakata-project/hakata.git
cd hakata
dotnet run --project src/hakata
```

## Providers

On the first run a wizard helps you add a provider and pick models. Any `/chat/completions` server works, and a local one needs no API key. Hakata is tested with these:

| provider | base URL | model |
| --- | --- | --- |
| OpenAI | `https://api.openai.com/v1` | `gpt-5.4-mini` |
| OpenRouter | `https://openrouter.ai/api/v1` | `google/gemini-3.8-flash` |
| Gemini | `https://generativelanguage.googleapis.com/v1beta/openai` | `gemini-4-helium` |
| DeepSeek | `https://api.deepseek.com/v1` | `deepseek-flash` |
| Ollama (local) | `http://localhost:11434/v1` | `translategemma:4b` |
| LM Studio (local) | `http://localhost:1234/v1` | `google/gemma-4-e4b` |

## Your data stays yours

- **Local by default.** Settings, history and audio stay on your computer. Besides your provider, Hakata contacts only GitHub, for updates and release notes, and you can turn that off.
- **Encrypted on disk.** Settings, API keys, history and cached audio use AES-256-GCM. The key is protected by Windows or the macOS Keychain; on Linux it is a file only your user can read. You can add a password.
- **Logs stay on your machine.** At the *Maximum* level they include your texts, unencrypted.

Encryption does not stop a program already running under your account. Details: [encryption and privacy](https://docs.gethakata.com/docs/security-and-updates/encryption-and-privacy).

## Keyboard shortcuts

| Shortcut | Action |
| --- | --- |
| <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>T</kbd> | Open Quick Translate (global) |
| <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>J</kbd> | Use the selected text as context (global; on Wayland, set it in Settings first) |
| <kbd>Ctrl</kbd>+<kbd>Enter</kbd> | Translate |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>Enter</kbd> | Paste the translation from Quick Translate into the app |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>C</kbd> | Copy the translation |
| <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>S</kbd> | Swap languages |

On macOS, press <kbd>Cmd</kbd> instead of <kbd>Ctrl</kbd>; the two global hotkeys use <kbd>Ctrl</kbd>+<kbd>Option</kbd>. See [all shortcuts](https://docs.gethakata.com/docs/reference/keyboard-shortcuts).

## Contributing

A star on GitHub helps other people find Hakata. Issues and pull requests are welcome; for a translation that went wrong, include the provider, model, language pair and text. Before sending a pull request, run `dotnet test tests/Hakata.Tests`.

Pull requests require the [Contributor License Agreement](CLA.md): you keep your copyright, public source releases stay open source, and the maintainer may also offer the code under other licenses.

## License

[AGPLv3](LICENSE) © 2026 [regularentropy](https://github.com/regularentropy) ([website](https://regularentropy.github.io/))

<details>
<summary>Third-party components and data</summary>

Avalonia, CommunityToolkit.Mvvm, Material.Icons.Avalonia, Markdown.Avalonia, Microsoft.EntityFrameworkCore.Sqlite, Microsoft.Extensions.DependencyInjection and NAudio are MIT; SQLite itself is public domain. The language detection tables are derived from [Tatoeba](https://tatoeba.org) sentences (CC BY 2.0 FR). The word forms that decide which glossary rules a text needs are derived from [Wikidata lexemes](https://www.wikidata.org/wiki/Wikidata:Lexicographical_data) (CC0).

</details>
