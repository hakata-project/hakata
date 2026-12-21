// Hakata KWin 6 Bridge (KPackage KWin/Script).
//
// Reads a single pending window command from Hakata's session D-Bus object
// (io.github.regularentropy.Hakata.KWinHost.TakeCommand) and applies it to
// Hakata's own window only. Never modifies windows of other applications.

const HOST_SERVICE = 'io.github.regularentropy.Hakata.KWinHost';
const HOST_PATH = '/io/github/regularentropy/Hakata/KWinHost';
const HOST_INTERFACE = 'io.github.regularentropy.Hakata.KWinHost';
const HAKATA_APP_ID = 'hakata';

function matchHakataWindow(title) {
    const list = workspace.windowList();
    const matches = [];
    for (let i = 0; i < list.length; i++) {
        const w = list[i];
        if (!w || w.specialWindow)
            continue;
        const rc = String(w.resourceClass || '').toLowerCase();
        const df = String(w.desktopFileName || '').toLowerCase();
        if (rc !== HAKATA_APP_ID && df !== HAKATA_APP_ID)
            continue;
        if (title === '' || String(w.caption || '') === title)
            matches.push(w);
    }
    return matches.length === 1 ? matches[0] : null;
}

function clampToWorkArea(geo, refPoint) {
    let tx = geo.x;
    let ty = geo.y;
    try {
        // 2 = KWin.MaximizeArea (usable work area excluding panels).
        const area = workspace.clientArea(2, refPoint, workspace.currentDesktop);
        if (area && area.width > 0 && area.height > 0) {
            const maxX = area.x + Math.max(0, area.width - geo.width);
            const maxY = area.y + Math.max(0, area.height - geo.height);
            tx = Math.min(Math.max(tx, area.x), maxX);
            ty = Math.min(Math.max(ty, area.y), maxY);
        }
    } catch (_e) {
    }
    return {x: tx, y: ty};
}

function moveWindowTo(win, targetX, targetY, refPoint) {
    const geo = Object.assign({}, win.frameGeometry);
    geo.x = targetX;
    geo.y = targetY;
    const clamped = clampToWorkArea(geo, refPoint);
    geo.x = clamped.x;
    geo.y = clamped.y;
    // KWin 6 exposes frameGeometry as a value type: reassign the whole rect.
    win.frameGeometry = geo;
}

function applyCommand(action, title, x, y) {
    if (!action)
        return false;
    const win = matchHakataWindow(title || '');
    if (!win)
        return false;

    if (action === 'pin') {
        win.keepAbove = true;
    } else if (action === 'unpin') {
        win.keepAbove = false;
    } else if (action === 'move') {
        moveWindowTo(win, x, y, {x: x, y: y});
    } else if (action === 'place') {
        const p = workspace.cursorPos;
        if (!p)
            return false;
        moveWindowTo(win, Math.round(p.x + x), Math.round(p.y + y), p);
    } else {
        return false;
    }
    return true;
}

callDBus(HOST_SERVICE, HOST_PATH, HOST_INTERFACE, 'TakeCommand', function (action, title, x, y) {
    let ok = false;
    try {
        ok = applyCommand(action, title, x, y);
    } catch (e) {
        print('hakata-kwin-bridge: ' + e);
    }
    // Tell Hakata whether its window was found, so it can retry while the window is not mapped yet.
    callDBus(HOST_SERVICE, HOST_PATH, HOST_INTERFACE, 'ReportResult', ok);
});
