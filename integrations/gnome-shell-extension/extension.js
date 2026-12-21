// Hakata Shell Bridge - GNOME Shell extension (GNOME 49/50, ES modules).
//
// Exposes io.github.regularentropy.Hakata.Shell on the session bus.
// See README.md for the interface, window-matching rules and security notes.

import Clutter from 'gi://Clutter';
import Gio from 'gi://Gio';
import GLib from 'gi://GLib';
import Meta from 'gi://Meta';
import Mtk from 'gi://Mtk';
import St from 'gi://St';

import {Extension} from 'resource:///org/gnome/shell/extensions/extension.js';

const BUS_NAME = 'io.github.regularentropy.Hakata.Shell';
const OBJECT_PATH = '/io/github/regularentropy/Hakata/Shell';

// Must equal LinuxDesktopMetadata.AppId in Hakata.
const HAKATA_APP_ID = 'hakata';

// Minimum interval between two SendPaste calls (microseconds).
const PASTE_MIN_INTERVAL_US = 250 * 1000;

// PlaceNearPointer: give up waiting for the window to be mapped after this long.
// Must stay below the client's D-Bus call timeout (2 s in Hakata).
const PLACE_TIMEOUT_MS = 1500;
// Safety poll while waiting (signals are the primary trigger).
const PLACE_POLL_MS = 50;
// After moving, check once whether Mutter kept the position.
const PLACE_VERIFY_MS = 150;

const IFACE_XML = `
<node>
  <interface name="${BUS_NAME}">
    <method name="SetAbove">
      <arg type="s" direction="in" name="title"/>
      <arg type="b" direction="in" name="above"/>
      <arg type="b" direction="out" name="ok"/>
    </method>
    <method name="GetPointerPosition">
      <arg type="i" direction="out" name="x"/>
      <arg type="i" direction="out" name="y"/>
    </method>
    <method name="MoveWindow">
      <arg type="s" direction="in" name="title"/>
      <arg type="i" direction="in" name="x"/>
      <arg type="i" direction="in" name="y"/>
      <arg type="b" direction="out" name="ok"/>
    </method>
    <method name="PlaceNearPointer">
      <arg type="s" direction="in" name="title"/>
      <arg type="i" direction="in" name="dx"/>
      <arg type="i" direction="in" name="dy"/>
      <arg type="b" direction="out" name="ok"/>
    </method>
    <method name="GetSelectionText">
      <arg type="s" direction="in" name="selection"/>
      <arg type="s" direction="out" name="text"/>
    </method>
    <method name="SendPaste">
      <arg type="b" direction="out" name="ok"/>
    </method>
    <signal name="SelectionChanged">
      <arg type="s" name="selection"/>
    </signal>
    <property name="Version" type="u" access="read"/>
  </interface>
</node>`;

class HakataBridge {
    constructor() {
        this._dbus = null;
        this._ownerId = 0;
        this._selection = null;
        this._selectionHandlerId = 0;
        this._virtualDevice = null;
        this._lastPaste = 0;
        // Windows that already produced their first frame (i.e. Mutter has
        // done its initial placement). Windows that existed at enable() count.
        this._framed = new WeakSet();
        this._frameHandlers = new Map(); // MetaWindowActor -> handler id
        this._shownHandlers = new Map(); // MetaWindow -> handler id
        this._windowCreatedId = 0;
        this._pending = new Set();
        this._timeouts = new Set();
    }

    // ---- lifecycle -------------------------------------------------------

    start() {
        this._dbus = Gio.DBusExportedObject.wrapJSObject(IFACE_XML, this);

        for (const actor of global.get_window_actors()) {
            if (actor.meta_window)
                this._framed.add(actor.meta_window);
        }
        this._windowCreatedId = global.display.connect(
            'window-created', this._onWindowCreated.bind(this));

        this._selection = global.display.get_selection();
        this._selectionHandlerId = this._selection.connect(
            'owner-changed', this._onOwnerChanged.bind(this));

        this._ownerId = Gio.bus_own_name(
            Gio.BusType.SESSION,
            BUS_NAME,
            Gio.BusNameOwnerFlags.DO_NOT_QUEUE,
            connection => {
                // Bus acquired: export the object before the name is announced.
                if (this._dbus)
                    this._dbus.export(connection, OBJECT_PATH);
            },
            null,
            () => console.warn(`${BUS_NAME}: could not own the bus name (already taken?)`));
    }

    stop() {
        if (this._windowCreatedId) {
            global.display.disconnect(this._windowCreatedId);
            this._windowCreatedId = 0;
        }
        for (const [actor, id] of this._frameHandlers) {
            try { actor.disconnect(id); } catch (_e) { /* actor already gone */ }
        }
        this._frameHandlers.clear();
        for (const [win, id] of this._shownHandlers) {
            try { win.disconnect(id); } catch (_e) { /* window already gone */ }
        }
        this._shownHandlers.clear();
        for (const id of this._timeouts)
            GLib.source_remove(id);
        this._timeouts.clear();
        for (const p of [...this._pending])
            this._finishPending(p, false, 'extension disabled');
        if (this._ownerId) {
            Gio.bus_unown_name(this._ownerId);
            this._ownerId = 0;
        }
        if (this._dbus) {
            this._dbus.unexport();
            this._dbus = null;
        }
        if (this._selection) {
            if (this._selectionHandlerId)
                this._selection.disconnect(this._selectionHandlerId);
            this._selectionHandlerId = 0;
            this._selection = null;
        }
        if (this._virtualDevice) {
            this._virtualDevice.run_dispose();
            this._virtualDevice = null;
        }
    }

    // ---- window helpers --------------------------------------------------

    // A window belongs to Hakata if its Wayland app_id / GTK application id /
    // WM_CLASS equals HAKATA_APP_ID (case-insensitive) and it is a normal
    // toplevel. Only such windows can ever be touched through this service.
    _isHakataWindow(win) {
        if (win.is_override_redirect())
            return false;
        const type = win.get_window_type();
        if (type !== Meta.WindowType.NORMAL &&
            type !== Meta.WindowType.DIALOG &&
            type !== Meta.WindowType.UTILITY)
            return false;
        const ids = [win.get_gtk_application_id(), win.get_wm_class(), win.get_sandboxed_app_id()];
        return ids.some(id => id && id.toLowerCase() === HAKATA_APP_ID);
    }

    _describe(win) {
        return `title="${win.get_title()}" gtk_app_id=${win.get_gtk_application_id()} ` +
            `wm_class=${win.get_wm_class()} sandboxed=${win.get_sandboxed_app_id()} ` +
            `type=${win.get_window_type()}`;
    }

    _logCandidates(title) {
        const hakata = global.get_window_actors()
            .map(actor => actor.meta_window)
            .filter(win => win && this._isHakataWindow(win));
        console.log(`${BUS_NAME}: no unique match for title "${title}"; ` +
            `${hakata.length} Hakata window(s): ` +
            (hakata.map(w => `[${this._describe(w)}]`).join(' ') || '(none; app id/wm_class is not "hakata" or window not mapped yet)'));
    }

    // title === '' -> the Hakata window, only if exactly one exists.
    // title !== '' -> the Hakata window whose title equals `title` exactly,
    //                 only if exactly one matches.
    _findWindow(title) {
        const matches = global.get_window_actors()
            .map(actor => actor.meta_window)
            .filter(win => win && this._isHakataWindow(win) &&
                (title === '' || win.get_title() === title));
        if (matches.length !== 1) {
            console.warn(`${BUS_NAME}: ${matches.length} windows match title "${title}"`);
            return null;
        }
        return matches[0];
    }

    // ---- D-Bus methods ---------------------------------------------------

    SetAbove(title, above) {
        const win = this._findWindow(title);
        if (!win)
            return false;
        if (above)
            win.make_above();
        else
            win.unmake_above();
        return true;
    }

    GetPointerPosition() {
        const [x, y] = global.get_pointer();
        return [x, y];
    }

    MoveWindow(title, x, y) {
        const win = this._findWindow(title);
        if (!win)
            return false;

        // Keep the whole frame inside the work area of the monitor that
        // currently contains the pointer.
        [x, y] = this._clampToWorkArea(win, x, y);
        win.move_frame(true, x, y);
        return true;
    }

    // PlaceNearPointer(title, dx, dy): waits until the Hakata window with this
    // exact title has produced its first frame (Mutter's initial placement is
    // done by then), then moves it to the pointer position read at that moment
    // plus (dx, dy), clamped into the monitor work area. Replies false when
    // the window is ambiguous / never shows up within PLACE_TIMEOUT_MS.
    PlaceNearPointerAsync([title, dx, dy], invocation) {
        const p = {title, dx, dy, invocation, timeoutId: 0, pollId: 0, done: false};
        this._pending.add(p);
        if (this._tryPlace(p))
            return;
        console.log(`${BUS_NAME}: PlaceNearPointer "${title}": waiting for window to be mapped`);
        p.pollId = this._addTimeout(PLACE_POLL_MS, () => {
            if (p.done)
                return GLib.SOURCE_REMOVE;
            if (this._tryPlace(p)) {
                p.pollId = 0;
                return GLib.SOURCE_REMOVE;
            }
            return GLib.SOURCE_CONTINUE;
        });
        p.timeoutId = this._addTimeout(PLACE_TIMEOUT_MS, () => {
            p.timeoutId = 0;
            if (p.done)
                return GLib.SOURCE_REMOVE;
            // Last resort: the window exists but first-frame was never seen.
            const wins = this._matching(p.title);
            if (wins.length === 1) {
                console.log(`${BUS_NAME}: PlaceNearPointer timeout, placing without first-frame`);
                this._placeNow(p, wins[0]);
            } else {
                this._logCandidates(p.title);
                this._finishPending(p, false, 'timeout');
            }
            return GLib.SOURCE_REMOVE;
        });
    }

    _matching(title) {
        return global.get_window_actors()
            .map(actor => actor.meta_window)
            .filter(win => win && this._isHakataWindow(win) &&
                (title === '' || win.get_title() === title));
    }

    // Returns true when the request was answered.
    _tryPlace(p) {
        const wins = this._matching(p.title);
        if (wins.length > 1) {
            this._logCandidates(p.title);
            this._finishPending(p, false, 'ambiguous');
            return true;
        }
        if (wins.length === 1 && this._framed.has(wins[0])) {
            this._placeNow(p, wins[0]);
            return true;
        }
        return false;
    }

    _placeNow(p, win) {
        try {
            const [px, py] = global.get_pointer();
            const [x, y] = this._clampToWorkArea(win, px + p.dx, py + p.dy);
            win.move_frame(true, x, y);
            console.log(`${BUS_NAME}: PlaceNearPointer pointer=(${px},${py}) -> frame (${x},${y})`);
            this._finishPending(p, true, 'placed');
            // Verify Mutter kept it; re-apply once if not.
            this._addTimeout(PLACE_VERIFY_MS, () => {
                try {
                    const r = win.get_frame_rect();
                    if (r.x !== x || r.y !== y) {
                        console.log(`${BUS_NAME}: frame moved to (${r.x},${r.y}) after placement; re-applying (${x},${y})`);
                        win.move_frame(true, x, y);
                    }
                } catch (_e) { /* window destroyed */ }
                return GLib.SOURCE_REMOVE;
            });
        } catch (e) {
            console.warn(`${BUS_NAME}: PlaceNearPointer failed: ${e.message}`);
            this._finishPending(p, false, 'error');
        }
    }

    _finishPending(p, ok, reason) {
        if (p.done)
            return;
        p.done = true;
        this._pending.delete(p);
        if (p.timeoutId) {
            this._removeTimeout(p.timeoutId);
            p.timeoutId = 0;
        }
        if (p.pollId) {
            this._removeTimeout(p.pollId);
            p.pollId = 0;
        }
        if (!ok)
            console.log(`${BUS_NAME}: PlaceNearPointer "${p.title}" -> false (${reason})`);
        try {
            p.invocation.return_value(GLib.Variant.new('(b)', [ok]));
        } catch (_e) { /* caller gone */ }
    }

    // GLib timeout tracked for cleanup. `keep` timeouts are removed explicitly
    // by the owner; others are untracked when they fire.
    _addTimeout(ms, fn, keep = false) {
        let id = 0;
        id = GLib.timeout_add(GLib.PRIORITY_DEFAULT, ms, () => {
            const r = fn();
            if (r === GLib.SOURCE_REMOVE)
                this._timeouts.delete(id);
            return r;
        });
        this._timeouts.add(id);
        return id;
    }

    _removeTimeout(id) {
        if (this._timeouts.delete(id))
            GLib.source_remove(id);
    }

    _onWindowCreated(_display, win) {
        const actor = win.get_compositor_private();
        if (!actor) {
            // No actor yet: retry once the actor exists (the 'shown' signal
            // fires before the first frame is painted); the poll/timeout
            // paths remain the safety net.
            const shownId = win.connect('shown', () => {
                win.disconnect(shownId);
                this._shownHandlers.delete(win);
                this._onWindowCreated(null, win);
            });
            this._shownHandlers.set(win, shownId);
            return;
        }
        const id = actor.connect('first-frame', () => {
            actor.disconnect(id);
            this._frameHandlers.delete(actor);
            this._framed.add(win);
            for (const p of [...this._pending])
                this._tryPlace(p);
        });
        this._frameHandlers.set(actor, id);
    }

    _clampToWorkArea(win, x, y) {
        const frame = win.get_frame_rect();
        const workspace = global.workspace_manager.get_active_workspace();
        let monitor = global.display.get_monitor_index_for_rect(
            new Mtk.Rectangle({x, y, width: 1, height: 1}));
        if (monitor < 0)
            monitor = global.display.get_current_monitor();
        const area = workspace.get_work_area_for_monitor(monitor);
        const maxX = area.x + Math.max(0, area.width - frame.width);
        const maxY = area.y + Math.max(0, area.height - frame.height);
        return [Math.min(Math.max(x, area.x), maxX), Math.min(Math.max(y, area.y), maxY)];
    }

    // selection: "clipboard" | "primary". Async reply, so GJS passes an invocation.
    GetSelectionTextAsync([selection], invocation) {
        let type;
        if (selection === 'clipboard')
            type = St.ClipboardType.CLIPBOARD;
        else if (selection === 'primary')
            type = St.ClipboardType.PRIMARY;
        else {
            invocation.return_dbus_error(
                'org.freedesktop.DBus.Error.InvalidArgs',
                'selection must be "clipboard" or "primary"');
            return;
        }
        St.Clipboard.get_default().get_text(type, (_clipboard, text) => {
            invocation.return_value(GLib.Variant.new('(s)', [text ?? '']));
        });
    }

    SendPaste() {
        const now = GLib.get_monotonic_time();
        if (now - this._lastPaste < PASTE_MIN_INTERVAL_US)
            return false;
        this._lastPaste = now;

        if (!this._virtualDevice) {
            const seat = global.stage.context.get_backend().get_default_seat();
            this._virtualDevice = seat.create_virtual_device(
                Clutter.InputDeviceType.KEYBOARD_DEVICE);
        }
        const dev = this._virtualDevice;
        const t = () => GLib.get_monotonic_time();
        dev.notify_keyval(t(), Clutter.KEY_Control_L, Clutter.KeyState.PRESSED);
        dev.notify_keyval(t(), Clutter.KEY_v, Clutter.KeyState.PRESSED);
        dev.notify_keyval(t(), Clutter.KEY_v, Clutter.KeyState.RELEASED);
        dev.notify_keyval(t(), Clutter.KEY_Control_L, Clutter.KeyState.RELEASED);
        return true;
    }

    get Version() {
        return 2;
    }

    // ---- signal ----------------------------------------------------------

    _onOwnerChanged(_selection, selectionType, _source) {
        let name;
        if (selectionType === Meta.SelectionType.SELECTION_CLIPBOARD)
            name = 'clipboard';
        else if (selectionType === Meta.SelectionType.SELECTION_PRIMARY)
            name = 'primary';
        else
            return;
        this._dbus?.emit_signal('SelectionChanged', GLib.Variant.new('(s)', [name]));
    }
}

export default class HakataShellBridgeExtension extends Extension {
    enable() {
        this._bridge = new HakataBridge();
        this._bridge.start();
    }

    disable() {
        this._bridge?.stop();
        this._bridge = null;
    }
}
