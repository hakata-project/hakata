# Hakata KWin Bridge (KDE Plasma 6 script)

Optional companion for Hakata on **KDE Plasma 6 (Wayland)**, matching the layout of `integrations/gnome-shell-extension/`.

- Global hotkeys already use `org.freedesktop.portal.GlobalShortcuts`.
- Double `Ctrl+C` and selection capture already use Wayland `data-control`.
- Auto-paste uses `org.freedesktop.portal.RemoteDesktop` (`persist_mode = 2`).
- This script handles the two things KWin does not expose to regular `xdg-shell` apps: **pin (`keepAbove`)** and **placement near the cursor (`workspace.cursorPos` + `frameGeometry`)**.

## How it works

Hakata exposes a minimal one-shot D-Bus method on the session bus:

- Bus name: `io.github.regularentropy.Hakata.KWinHost`
- Path: `/io/github/regularentropy/Hakata/KWinHost`
- Interface: `io.github.regularentropy.Hakata.KWinHost`
- Method: `TakeCommand() -> (ssii)` returning `(action, title, x, y)` where `action` is `"pin"`, `"unpin"`, `"move"`, `"place"`, or `""`.
- Method: `ReportResult(b)` called by the script afterwards: `false` means Hakata's window was not found (not mapped yet), so Hakata retries.

When you pin or open Quick Translate, Hakata queues one command, loads `contents/code/main.js` via `org.kde.KWin /Scripting`, runs it, and unloads it immediately. The script only ever touches Hakata's own windows (`resourceClass` or `desktopFileName` equal to `hakata`).

## Install

```sh
# Option A: symlink for development
mkdir -p ~/.local/share/kwin/scripts
ln -s "$PWD" ~/.local/share/kwin/scripts/hakata-kwin-bridge

# Option B: package and install via kpackagetool6
zip -r hakata-kwin-bridge.kwinscript metadata.json contents/
kpackagetool6 --type KWin/Script -i hakata-kwin-bridge.kwinscript
```

## Debugging

```sh
journalctl --user -f -u plasma-kwin_wayland.service
```
