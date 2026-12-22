# Hakata KWin Bridge (KDE Plasma 6 script)

Companion for Hakata on **KDE Plasma 6 (Wayland)**, shipped with the Linux builds and matching the layout of `integrations/gnome-shell-extension/`.

- Global hotkeys already use `org.freedesktop.portal.GlobalShortcuts`.
- Double `Ctrl+C` and selection capture already use Wayland `data-control`.
- Auto-paste uses `org.freedesktop.portal.RemoteDesktop` (`persist_mode = 2`).
- This script handles what KWin does not expose to regular `xdg-shell` apps: **pin (`keepAbove`)**, **placement near the cursor (`workspace.cursorPos` + `frameGeometry`)** and the **window focus (`workspace.activeWindow`)**, so that a translation is only pasted into the window it was requested from.

## How it works

Hakata exposes a minimal one-shot D-Bus method on the session bus:

- Bus name: `io.github.regularentropy.Hakata.KWinHost`
- Path: `/io/github/regularentropy/Hakata/KWinHost`
- Interface: `io.github.regularentropy.Hakata.KWinHost`
- Method: `TakeCommand() -> (ssiis)` returning `(action, target, x, y, pluginName)`:
  - `"pin"`, `"unpin"`, `"move"`: `target` is the title of a Hakata window.
  - `"place"`: puts the Hakata window with the title `target` below the pointer, or above it when there is no room below. The script then stays loaded and keeps the window there while its size changes, until the user moves or resizes it. It unloads itself (as `pluginName`) when the window is closed.
  - `"activate"`: gives the focus to the window with the id `target`.
  - `"leave-toast"`: the same, but only takes the focus from Hakata's status toast, never from a window the user has switched to.
  - `"message"`: shows the text `target` through Plasma's `org.kde.osdService` if there is a fullscreen window on the screen with the status toast, because KWin often keeps such a window above the toast.
  - `"active"`: asks for the active window.
  - `""`: nothing to do.
- Method: `ReportActiveWindow(sbs)`, the answer to `"active"`: window id (first 16 hex digits of `internalId`, empty when no window has focus), whether it is a Hakata window, and its app id (`desktopFileName` or `resourceClass`) for the name on the paste button.
- Method: `ReportResult(b)`, the answer to everything else: `false` means that the window was not found (not mapped yet) or did not get the focus, so Hakata retries. For `"message"` it means that no fullscreen window can cover the toast, so no message was needed.

For each command, Hakata queues it, loads `contents/code/main.js` via `org.kde.KWin /Scripting`, runs it, and unloads it immediately, except after `"place"`. The script only moves and pins Hakata's own windows (`resourceClass` or `desktopFileName` equal to `hakata`). Other windows can only be given the focus.

## Pinned popup above fullscreen windows

KWin keeps "always on top" windows below an active fullscreen window, and a script cannot change that. On Plasma 6.1 and later, when the user pins the popup for the first time, Hakata therefore adds a window rule for it with `kwriteconfig6` (group `hakata-quick-translate` in `~/.config/kwinrulesrc`) and lets KWin read its settings again. Other rules are not changed. The rule also covers the status toast, which would otherwise be hidden by a pinned popup. Both are then above menus and ordinary notifications too. To undo it, delete "Hakata: Quick Translate above fullscreen windows" in System Settings, Window Rules; the first pin after the next start of Hakata adds it again.

## Debugging

```sh
journalctl --user -f -u plasma-kwin_wayland.service
```
