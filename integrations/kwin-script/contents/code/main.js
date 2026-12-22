// Hakata KWin 6 Bridge (KPackage KWin/Script).
//
// Reads a single pending window command from Hakata's session D-Bus object
// (io.github.regularentropy.Hakata.KWinHost.TakeCommand) and applies it.
// Only Hakata's own windows are moved or pinned. Other windows are never changed,
// they can only be given the focus back before Hakata pastes into them.

const HOST_SERVICE = 'io.github.regularentropy.Hakata.KWinHost';
const HOST_PATH = '/io/github/regularentropy/Hakata/KWinHost';
const HOST_INTERFACE = 'io.github.regularentropy.Hakata.KWinHost';
const HAKATA_APP_ID = 'hakata';
const POINTER_GAP = 12; // between the pointer and a window above it
const TOAST_TITLE = 'Hakata status'; // QuickStatusToastWindow.WindowTitle

function isHakataWindow(w) {
    const rc = String(w.resourceClass || '').toLowerCase();
    const df = String(w.desktopFileName || '').toLowerCase();
    return rc === HAKATA_APP_ID || df === HAKATA_APP_ID;
}

function isToast(w) {
    return isHakataWindow(w) && String(w.caption || '') === TOAST_TITLE;
}

// First 16 hex digits of the window's UUID: Hakata keeps window ids as 64-bit numbers.
function windowId(w) {
    const uuid = /([0-9a-f]{8})-([0-9a-f]{4})-([0-9a-f]{4})/i.exec(String(w.internalId));
    return uuid ? (uuid[1] + uuid[2] + uuid[3]).toLowerCase() : '';
}

function isActiveWindow(id) {
    const active = workspace.activeWindow;
    return !!active && windowId(active) === id;
}

function findWindowById(id) {
    const list = workspace.windowList();
    for (let i = 0; i < list.length; i++) {
        if (list[i] && windowId(list[i]) === id)
            return list[i];
    }
    return null;
}

// Returns true when the window has the focus afterwards.
function focusWindow(id, onlyFromToast) {
    if (isActiveWindow(id))
        return true;

    const active = workspace.activeWindow;
    if (onlyFromToast && active && !isToast(active))
        return false; // the user has moved on to another window

    const target = findWindowById(id);
    if (!target)
        return false;
    if (onlyFromToast && target.minimized)
        return false; // minimized by the user: KWin then gives the focus to the toast, and activating would restore it
    workspace.activeWindow = target;
    return isActiveWindow(id);
}

function matchHakataWindow(title) {
    const list = workspace.windowList();
    const matches = [];
    for (let i = 0; i < list.length; i++) {
        const w = list[i];
        if (!w || w.specialWindow)
            continue;
        if (!isHakataWindow(w))
            continue;
        if (title === '' || String(w.caption || '') === title)
            matches.push(w);
    }
    return matches.length === 1 ? matches[0] : null;
}

function screenAt(point) {
    const screens = workspace.screens;
    for (let i = 0; i < screens.length; i++) {
        const g = screens[i].geometry;
        if (point.x >= g.x && point.x < g.x + g.width && point.y >= g.y && point.y < g.y + g.height)
            return screens[i];
    }
    return workspace.activeScreen;
}

// The screen without its panels.
function workAreaAt(point) {
    return workspace.clientArea(2, screenAt(point), workspace.currentDesktop); // 2 = KWin.MaximizeArea
}

// Keeps the window inside the work area of the screen with refPoint.
function moveWindowTo(win, x, y, refPoint) {
    const area = workAreaAt(refPoint);
    const geo = Object.assign({}, win.frameGeometry);
    const maxX = area.x + Math.max(0, area.width - geo.width);
    const maxY = area.y + Math.max(0, area.height - geo.height);
    geo.x = Math.min(Math.max(x, area.x), maxX);
    geo.y = Math.min(Math.max(y, area.y), maxY);
    // KWin 6 exposes frameGeometry as a value type: reassign the whole rect.
    win.frameGeometry = geo;
}

function copyGeometry(win) {
    const geo = win.frameGeometry;
    return {x: geo.x, y: geo.y, width: geo.width, height: geo.height};
}

function isSameSize(a, b) {
    return a.width === b.width && a.height === b.height;
}

function topCenter(geo) {
    return {x: geo.x + geo.width / 2, y: geo.y};
}

// Puts a window below the pointer, or above it when there is no room below, so that the selected text stays visible.
// Keeps it there while its size changes (KWin itself moves a growing window), until the user moves or resizes it.
// This script stays loaded for that long and then unloads itself.
function followPointer(win, dx, dy, pluginName) {
    const pointer = {x: workspace.cursorPos.x, y: workspace.cursorPos.y};
    let isAbove = false;
    let size = copyGeometry(win);
    let positionFromUser = null;

    function hasRoomBelow() {
        const area = workAreaAt(pointer);
        return Math.round(pointer.y + dy) + size.height <= area.y + area.height;
    }

    function topAbovePointer() {
        return Math.round(pointer.y - POINTER_GAP - size.height);
    }

    function moveToPointer() {
        const y = isAbove ? topAbovePointer() : Math.round(pointer.y + dy);
        moveWindowTo(win, Math.round(pointer.x + dx), y, pointer);
    }

    win.frameGeometryChanged.connect(() => {
        const geo = copyGeometry(win);
        if (win.move || win.resize || isSameSize(geo, size))
            return;

        size = geo;
        if (win.tile)
            positionFromUser = {x: geo.x, y: geo.y}; // snapped to an edge of the screen
        if (positionFromUser) {
            // Only keeps it on the screen, the one where the user has put it.
            const wanted = {x: positionFromUser.x, y: positionFromUser.y, width: geo.width};
            moveWindowTo(win, wanted.x, wanted.y, topCenter(wanted));
            positionFromUser = {x: win.frameGeometry.x, y: win.frameGeometry.y};
            return;
        }
        if (!isAbove)
            isAbove = !hasRoomBelow() && topAbovePointer() >= workAreaAt(pointer).y;
        moveToPointer();
    });
    win.interactiveMoveResizeFinished.connect(() => {
        size = copyGeometry(win);
        positionFromUser = {x: size.x, y: size.y};
    });
    win.closed.connect(() => {
        callDBus('org.kde.KWin', '/Scripting', 'org.kde.kwin.Scripting', 'unloadScript', pluginName);
    });

    isAbove = !hasRoomBelow();
    moveToPointer();
}

function isOnCurrentDesktop(w) {
    return w.onAllDesktops || w.desktops.indexOf(workspace.currentDesktop) >= 0;
}

// KWin often keeps a fullscreen window above Hakata's toast, even with keepAbove. When exactly depends on the active
// window, its screen and its dialogs, so any fullscreen window on the toast's screen counts: seeing the text twice
// is better than not at all.
function canToastBeCovered() {
    const list = workspace.windowList();
    const toast = list.find(isToast);
    return !!toast &&
        list.some(w => w.fullScreen && !w.minimized && w.output === toast.output && isOnCurrentDesktop(w));
}

// Plasma's own on-screen messages (the ones for the volume keys) are shown above fullscreen windows.
function showOverFullScreen(text) {
    if (!canToastBeCovered())
        return false;
    callDBus('org.kde.plasmashell', '/org/kde/osdService', 'org.kde.osdService', 'showText',
        'preferences-desktop-locale', text);
    return true;
}

// target: window id for "activate" and "leave-toast", text for "message", title of a Hakata window for everything else.
function applyCommand(action, target, x, y, pluginName) {
    if (!action)
        return false;
    if (action === 'activate')
        return focusWindow(target, false);
    if (action === 'leave-toast')
        return focusWindow(target, true);
    if (action === 'message')
        return showOverFullScreen(target);

    const win = matchHakataWindow(target || '');
    if (!win)
        return false;

    if (action === 'place') {
        if (isToast(win))
            win.keepAbove = true; // it gives the focus back, and KWin raises the window that gets it
        followPointer(win, x, y, pluginName);
    } else if (action === 'pin') {
        win.keepAbove = true;
    } else if (action === 'unpin') {
        win.keepAbove = false;
    } else if (action === 'move') {
        moveWindowTo(win, x, y, {x: x, y: y});
    } else {
        return false;
    }
    return true;
}

function reportActiveWindow() {
    const active = workspace.activeWindow;
    const id = active ? windowId(active) : '';
    const isHakata = !!active && isHakataWindow(active);
    const appId = active ? String(active.desktopFileName || active.resourceClass || '') : '';
    callDBus(HOST_SERVICE, HOST_PATH, HOST_INTERFACE, 'ReportActiveWindow', id, isHakata, appId);
}

callDBus(HOST_SERVICE, HOST_PATH, HOST_INTERFACE, 'TakeCommand', function (action, target, x, y, pluginName) {
    let ok = false;
    try {
        if (action === 'active') {
            reportActiveWindow();
            return;
        }
        ok = applyCommand(action, target, x, y, pluginName);
    } catch (e) {
        print('hakata-kwin-bridge: ' + e);
    }
    // Tell Hakata whether its window was found, so it can retry while the window is not mapped yet.
    callDBus(HOST_SERVICE, HOST_PATH, HOST_INTERFACE, 'ReportResult', ok);
});
