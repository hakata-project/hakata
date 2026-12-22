// Runs integrations/kwin-script/contents/code/main.js against a stand-in for the KWin 6 scripting API.
// Usage: node main.test.js <path to main.js>. KWinScriptTests runs it as part of the test suite.
const assert = require('assert');
const fs = require('fs');
const vm = require('vm');

const source = fs.readFileSync(process.argv[2], 'utf8');

class Output {
    constructor(x, y, width, height) {
        this.geometry = {x, y, width, height};
    }
}

class Signal {
    constructor() {
        this.handlers = [];
    }
    connect(handler) {
        this.handlers.push(handler);
    }
    emit(...args) {
        this.handlers.slice().forEach(handler => handler(...args));
    }
}

let windowCount = 0;

function createWindow(appId, caption) {
    windowCount++;
    const prefix = windowCount.toString(16).padStart(8, '0');
    let geometry = {x: 0, y: 0, width: 600, height: 300};
    return {
        frameGeometryChanged: new Signal(),
        interactiveMoveResizeFinished: new Signal(),
        closed: new Signal(),
        get frameGeometry() {
            return geometry;
        },
        set frameGeometry(value) { // KWin changes the geometry at once and then tells everyone, also the script that did it
            const isChanged = ['x', 'y', 'width', 'height'].some(key => geometry[key] !== value[key]);
            geometry = value;
            if (isChanged)
                this.frameGeometryChanged.emit();
        },
        move: false,
        resize: false,
        tile: null,
        resourceClass: appId,
        desktopFileName: appId,
        caption: caption,
        internalId: `{${prefix}-abcd-4ABC-8000-000000000000}`,
        keepAbove: false,
        minimized: false,
        fullScreen: false,
        output: 'first',
        onAllDesktops: true,
        desktops: [],
    };
}

// First 16 hex digits of the UUID, as Hakata expects them.
function idOf(w) {
    return w.internalId.slice(1, 19).replace(/-/g, '').toLowerCase();
}

const app = createWindow('firefox', 'Page');
const other = createWindow('kate', 'Document');
let popup = createWindow('hakata', 'Quick Translate');
const toast = createWindow('hakata', 'Hakata status');

const sideBySide = [new Output(0, 0, 1920, 1080), new Output(1920, 0, 1280, 1024)];
let screens = sideBySide;
let unloaded = []; // scripts that asked KWin to unload them

// Runs one command and returns what the script reported, plus the window that is active afterwards.
function run(command, {
    active = null, cursor = {x: 100, y: 100}, focusIsSlow = false, desktop = {},
} = {}) {
    const reports = [];
    const messages = [];
    const workspace = {
        windowList: () => [app, other, popup, toast],
        screens: screens,
        activeScreen: screens[0],
        cursorPos: cursor,
        currentDesktop: desktop,
        get activeWindow() {
            return active;
        },
        set activeWindow(w) {
            if (!focusIsSlow)
                active = w;
        },
        clientArea(option, output, virtualDesktop) {
            // KWin 6 has no overload that takes a point.
            if (!(output instanceof Output) || virtualDesktop !== desktop)
                throw new TypeError('Could not convert argument');
            const g = output.geometry;
            return {x: g.x, y: g.y, width: g.width, height: g.height - 40}; // 40 px panel
        },
    };
    function callDBus(service, path, iface, method, ...args) {
        if (method === 'TakeCommand')
            args[0](...command);
        else if (method === 'unloadScript')
            unloaded.push(args[0]);
        else if (service === 'org.kde.plasmashell')
            messages.push([path, iface, method, ...args]);
        else
            reports.push([method, ...args]);
    }

    vm.runInNewContext(source, {workspace, callDBus, print: () => {}});
    assert.strictEqual(reports.length, 1, 'every command gets exactly one answer');
    return {report: reports[0], active: active, messages: messages};
}

const DONE = ['ReportResult', true];
const NOT_DONE = ['ReportResult', false];

// Puts the popup next to the pointer. The script stays loaded and follows it from then on.
function place(pointer, height = 300) {
    popup = createWindow('hakata', 'Quick Translate');
    popup.frameGeometry = {x: 0, y: 0, width: 600, height: height};
    assert.deepStrictEqual(run(['place', 'Quick Translate', 12, 18, 'plugin'], {cursor: pointer}).report, DONE);
}

const left = () => popup.frameGeometry.x;
const top = () => popup.frameGeometry.y;
const bottom = () => popup.frameGeometry.y + popup.frameGeometry.height;

// Placement next to the pointer, kept inside the work area of the screen with the pointer.
place({x: 1900, y: 1060});
assert.strictEqual(left(), 1920 - 600);
assert.strictEqual(bottom(), 1080 - 40);
assert.strictEqual(popup.keepAbove, false);
place({x: 2000, y: 10});
assert.strictEqual(left(), 2012);
assert.strictEqual(top(), 28);
assert.deepStrictEqual(run(['place', 'No such window', 12, 18]).report, NOT_DONE);

// Where KWin itself puts a window that changes its own height.
const keepsTopLeft = () => ({}); // up to Plasma 6.7
const keepsCenter = (geo, height) => ({y: Math.max(0, geo.y - (height - geo.height) / 2)}); // since Plasma 6.8
const avoidsPanel = (geo, height) => ({x: geo.x + 70, y: geo.y - height}); // 6.8 next to panels and other screens

function drag(change) {
    popup.move = true;
    popup.frameGeometry = {...popup.frameGeometry, ...change};
    popup.move = false;
    popup.interactiveMoveResizeFinished.emit();
}

for (const newPosition of [keepsTopLeft, keepsCenter, avoidsPanel]) {
    const resize = height => {
        const geo = popup.frameGeometry;
        popup.frameGeometry = {...geo, ...newPosition(geo, height), height: height};
    };

    // No room below the pointer: the popup goes above it and stays there with every height.
    place({x: 300, y: 900});
    assert.strictEqual(bottom(), 900 - 12);
    for (const height of [500, 400, 640]) {
        resize(height);
        assert.strictEqual(bottom(), 900 - 12);
        assert.strictEqual(left(), 312);
    }

    // Room below at first: the popup stays there until it no longer fits.
    place({x: 300, y: 700}, 250);
    assert.strictEqual(top(), 700 + 18);
    resize(300);
    assert.strictEqual(top(), 700 + 18);
    for (const height of [400, 200]) { // it does not jump back when the text gets shorter
        resize(height);
        assert.strictEqual(bottom(), 700 - 12);
    }

    // No room above either: it stays at the bottom edge and does not jump to the top.
    place({x: 300, y: 500});
    for (const height of [540, 600, 700, 720]) {
        resize(height);
        assert.strictEqual(bottom(), 1080 - 40);
    }

    // Close to the top edge.
    place({x: 300, y: 20}, 250);
    for (const height of [500, 400, 600]) {
        resize(height);
        assert.strictEqual(top(), 20 + 18);
    }

    // Moved by the user, also straight up: it only has to stay on the screen from then on.
    for (const moved of [{x: 700, y: 100}, {y: 587}, {y: 100}]) {
        place({x: 300, y: 900});
        drag(moved);
        assert.strictEqual(top(), moved.y);
        const x = left();
        for (const height of [320, 340, 310]) {
            resize(height);
            assert.strictEqual(top(), moved.y);
            assert.strictEqual(left(), x);
        }
        popup.frameGeometry = {...popup.frameGeometry, height: 980};
        assert.strictEqual(bottom(), 1080 - 40);
    }

    // The text grows during a drag: the script does not pull the popup out of the user's hand.
    place({x: 300, y: 900});
    popup.move = true;
    popup.frameGeometry = {...popup.frameGeometry, y: 650};
    resize(400);
    assert.notStrictEqual(bottom(), 900 - 12);
    popup.move = false;
    popup.interactiveMoveResizeFinished.emit();
    assert.notStrictEqual(bottom(), 900 - 12);

    // Dragged off the screen on purpose: it is not pulled back before its size changes.
    place({x: 300, y: 900});
    drag({y: 1000});
    assert.strictEqual(top(), 1000);

    // Resized or tiled by the user.
    place({x: 300, y: 900});
    drag({height: 500, y: 200});
    resize(510);
    assert.notStrictEqual(bottom(), 900 - 12);
    place({x: 300, y: 900});
    popup.tile = {};
    popup.frameGeometry = {x: 0, y: 0, width: 960, height: 1040};
    assert.strictEqual(top(), 0);
    assert.strictEqual(left(), 0);
}

// Screens above each other: a popup near the top of the lower one stays there, although KWin 6.8 grows it upwards.
screens = [new Output(0, 0, 1920, 1080), new Output(0, 1080, 1920, 1080)];
place({x: 300, y: 1500});
drag({y: 1120});
popup.frameGeometry = {...popup.frameGeometry, y: 1020, height: 500};
assert.strictEqual(top(), 1120);
screens = sideBySide;

// The status toast stays above the window that gets the focus back, and its end stays on the screen when its text gets
// longer.
unloaded = [];
toast.frameGeometry = {x: 0, y: 0, width: 150, height: 34};
run(['place', 'Hakata status', 12, 18, 'toast-plugin'], {cursor: {x: 1750, y: 500}});
assert.strictEqual(toast.keepAbove, true);
assert.strictEqual(toast.frameGeometry.x, 1762);
toast.frameGeometry = {...toast.frameGeometry, width: 300};
assert.strictEqual(toast.frameGeometry.x, 1920 - 300);
toast.closed.emit();
assert.deepStrictEqual(unloaded, ['toast-plugin']);

// Pin.
popup = createWindow('hakata', 'Quick Translate');
run(['pin', 'Quick Translate', 0, 0]);
assert.strictEqual(popup.keepAbove, true);
run(['unpin', 'Quick Translate', 0, 0]);
assert.strictEqual(popup.keepAbove, false);

// Active window.
assert.deepStrictEqual(run(['active', '', 0, 0], {active: app}).report, ['ReportActiveWindow', idOf(app), false, 'firefox']);
assert.deepStrictEqual(run(['active', '', 0, 0], {active: popup}).report, ['ReportActiveWindow', idOf(popup), true, 'hakata']);
assert.deepStrictEqual(run(['active', '', 0, 0]).report, ['ReportActiveWindow', '', false, '']);
const x11App = {...createWindow('Gimp', 'Image'), desktopFileName: ''};
assert.strictEqual(run(['active', '', 0, 0], {active: x11App}).report[3], 'Gimp');

// "leave-toast" takes the focus from the toast only.
let result = run(['leave-toast', idOf(app), 0, 0], {active: toast});
assert.deepStrictEqual(result.report, DONE);
assert.strictEqual(result.active, app);
for (const userWindow of [other, popup]) {
    result = run(['leave-toast', idOf(app), 0, 0], {active: userWindow});
    assert.deepStrictEqual(result.report, NOT_DONE);
    assert.strictEqual(result.active, userWindow);
}
assert.deepStrictEqual(run(['leave-toast', idOf(app), 0, 0], {active: app}).report, DONE);

// A window that the user minimized stays minimized, although KWin gave the focus to the toast.
app.minimized = true;
result = run(['leave-toast', idOf(app), 0, 0], {active: toast});
assert.deepStrictEqual(result.report, NOT_DONE);
assert.strictEqual(result.active, toast);
app.minimized = false;

// "activate" takes it from any window, and never claims a focus that is not there yet.
result = run(['activate', idOf(app), 0, 0], {active: other});
assert.deepStrictEqual(result.report, DONE);
assert.strictEqual(result.active, app);
assert.deepStrictEqual(run(['activate', idOf(app), 0, 0], {active: other, focusIsSlow: true}).report, NOT_DONE);
assert.deepStrictEqual(run(['activate', '00000000deadbeef', 0, 0], {active: other}).report, NOT_DONE);

// "message" repeats the toast's text whenever a fullscreen window on the same screen may cover the toast.
function messagesFor(options) {
    const {report, messages} = run(['message', 'Pasted', 0, 0], options);
    assert.deepStrictEqual(report, messages.length > 0 ? DONE : NOT_DONE);
    return messages;
}
assert.deepStrictEqual(messagesFor({active: app}), []);
app.fullScreen = true;
assert.deepStrictEqual(messagesFor({active: app}),
    [['/org/kde/osdService', 'org.kde.osdService', 'showText', 'preferences-desktop-locale', 'Pasted']]);
assert.strictEqual(messagesFor({active: other}).length, 1); // for example a dialog of the fullscreen app

app.minimized = true;
assert.strictEqual(messagesFor({active: other}).length, 0);
app.minimized = false;

toast.output = 'second';
assert.strictEqual(messagesFor({active: app}).length, 0);
app.output = 'second'; // a video there, while the user works on the first screen
assert.strictEqual(messagesFor({active: other}).length, 1);

const [desktop1, desktop2] = [{}, {}];
app.onAllDesktops = false;
app.desktops = [desktop2];
assert.strictEqual(messagesFor({active: other, desktop: desktop1}).length, 0);
assert.strictEqual(messagesFor({active: other, desktop: desktop2}).length, 1);
app.onAllDesktops = true;
app.output = toast.output = 'first';
app.fullScreen = false;

assert.deepStrictEqual(run(['', '', 0, 0]).report, NOT_DONE);
