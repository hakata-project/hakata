# Hakata Shell Bridge (GNOME Shell extension)

Optional companion for Hakata on **native Wayland + GNOME**. Mutter ignores
`Topmost`, and implements neither wlr-layer-shell nor data-control, so an
app cannot do these things itself. The extension runs inside the Shell and
exposes a small D-Bus service on the session bus:

- bus name `io.github.regularentropy.Hakata.Shell`
- object path `/io/github/regularentropy/Hakata/Shell`
- interface `io.github.regularentropy.Hakata.Shell`

Supported GNOME Shell: 49, 50 (`metadata.json`).

It ships with the Linux builds of Hakata. "Install integration" in Settings →
Quick Translate copies it to `~/.local/share/gnome-shell/extensions` and turns
it on (`GnomeShellExtension.cs`); "Remove" undoes that. An installed copy is
updated when Hakata starts. GNOME loads it at the next login. A symlink to
another directory is left alone.

## Interface

| Member | Signature | Notes |
| --- | --- | --- |
| `SetAbove(title, above)` | `(sb) -> b` | `make_above()` / `unmake_above()`. Returns `false` if no unique window matched. |
| `GetPointerPosition()` | `() -> ii` | Global pointer position (logical px). |
| `MoveWindow(title, x, y)` | `(sii) -> b` | `move_frame` to x, y (clamped into the work area of the pointer's monitor). |
| `PlaceNearPointer(title, dx, dy)` | `(sii) -> b` | Waits (max 1.5 s) until the window has produced its first frame, then moves it to pointer+(dx,dy), or above the pointer when there is no room below (`placement.js`). Since version 4 it stays there while its size changes, until the user moves or resizes it, and the status toast is kept above other windows. False if ambiguous/timeout. |
| `GetSelectionText(selection)` | `(s) -> s` | `selection` is `"clipboard"` or `"primary"`; text only (`""` if empty/non-text, or marked secret by a password manager via `x-kde-passwordManagerHint`). |
| `GetActiveWindow()` | `() -> tbs` | Id of the window the user works in (0 = none), whether it belongs to Hakata, and the name of the app's desktop file or, without one, its window class (since version 4; `tb` before). The status toast never counts. Since version 3. |
| `PasteText(text, windowId, activate, sensitive)` | `(stbb) -> b` | Sets the clipboard and presses Ctrl+V in exactly that window. If the user moved on: brings it back when `activate`, else returns `false` and leaves the clipboard alone. `sensitive` text is cleared from the clipboard after 1 s. Since version 3. |
| `SendPaste()` | `() -> b` | Ctrl+V to the focused window via a virtual keyboard, never to Hakata itself. Rate-limited to one per 250 ms (returns `false` if limited). |
| `SelectionChanged(selection)` | signal `s` | `"clipboard"` or `"primary"` owner changed. Carries no text. Not sent for text the Shell re-owns itself (e.g. after the source app quit). |
| `Version` | property `u` | Currently `4`. Hakata still works with version 2 and 3, without what was added later. |

Both paste methods first wait (max 1.2 s) until Ctrl/Alt/Shift/Super are released, and press the physical V key when
the current layout has no Latin "v". Hakata's status toast (title `Hakata status`) never keeps the keyboard focus.

### Which window is targeted

Only windows of Hakata can ever be affected. A window matches when its
Wayland `app_id` (GTK application id) / `WM_CLASS` / sandboxed app id equals
`hakata` (case-insensitive, = `LinuxDesktopMetadata.AppId`) **and** it is a
normal/dialog/utility toplevel. The Quick Translate window title is
localised (`Quick_Title` resource), so the title cannot be hard-coded here:
the caller passes the window's current title (its own `Window.Title`).

- `title != ""`: exact title match among Hakata windows.
- `title == ""`: matches only if Hakata has exactly one such window.
- 0 or more than 1 match: nothing happens, the method returns `false`.

## Install for development

```sh
ln -s "$PWD" ~/.local/share/gnome-shell/extensions/hakata-shell-bridge@regularentropy.github.io
# or copy the directory there instead of symlinking
```

The Shell only scans for new extensions at startup. On Wayland you cannot
restart it, so **log out and back in**, then:

```sh
gnome-extensions enable hakata-shell-bridge@regularentropy.github.io
gnome-extensions info hakata-shell-bridge@regularentropy.github.io
journalctl --user -f -g 'Hakata|hakata-shell' # or: journalctl -f /usr/bin/gnome-shell
```

For code changes, test in a nested session instead of logging out. Recent
GNOME (49+) uses the devkit: `dbus-run-session -- gnome-shell --devkit --wayland`
(needs `mutter-devkit`; older releases: `gnome-shell --nested --wayland`,
removed in 49). Check `gnome-shell --help` on your version.
Note the nested shell has its own session bus, so use `dbus-run-session`'s
bus address when calling it with `gdbus`.

Package: `gnome-extensions pack .` produces a zip for extensions.gnome.org.

## Manual testing

```sh
S=io.github.regularentropy.Hakata.Shell; P=/io/github/regularentropy/Hakata/Shell

gdbus call -e -d $S -o $P -m $S.GetPointerPosition
gdbus call -e -d $S -o $P -m $S.SetAbove "" true          # sole Hakata window
gdbus call -e -d $S -o $P -m $S.SetAbove "Quick Translate" false
gdbus call -e -d $S -o $P -m $S.MoveWindow "" 400 300
gdbus call -e -d $S -o $P -m $S.GetSelectionText clipboard
gdbus call -e -d $S -o $P -m $S.SendPaste
gdbus monitor -e -d $S -o $P                              # watch SelectionChanged

busctl --user call $S $P $S GetPointerPosition
busctl --user call $S $P $S SetAbove sb "" true
busctl --user call $S $P $S MoveWindow sii "" 400 300
busctl --user call $S $P $S GetSelectionText s clipboard
busctl --user call $S $P $S SendPaste
busctl --user monitor $S
```

## Security trade-off

The session bus has no per-method access control: **any process running as
your user can call this service**. Mitigations are limited to keeping the
surface small:

- Window methods can only touch Hakata's own windows.
- `SendPaste` and `PasteText` only send a fixed Ctrl+V (no arbitrary keys)
  and are rate-limited, but a malicious local process could still make a
  window paste your clipboard content or text of its choice.
- `GetSelectionText` lets any local process read the clipboard / primary
  selection. This is inherent to the feature; on GNOME, ordinary Wayland
  clients cannot otherwise do it silently in the background. Clipboard
  contents are never put in the `SelectionChanged` signal, only the fact
  that it changed, but signal observers learn *when* you copy.
- Sandboxed (Flatpak/Snap) apps cannot reach the name unless granted talk
  access, which is the intended boundary.

If you do not use Hakata's Wayland features, leave the extension disabled.
