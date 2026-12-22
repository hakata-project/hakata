// Checks integrations/gnome-shell-extension/placement.js, which has no GNOME Shell imports.
// Usage: node placement.test.js <path to placement.js>. GnomeShellExtensionTests runs it as part of the test suite.
const assert = require('assert');
const fs = require('fs');

const offset = {x: 12, y: 18};
const screen = {x: 0, y: 32, width: 1280, height: 768}; // ends at y = 800

async function run() {
    const source = fs.readFileSync(process.argv[2], 'utf8');
    const {placeAtPointer, clampToArea} = await import(`data:text/javascript,${encodeURIComponent(source)}`);
    const place = (pointer, height, wasAbove = false, area = screen) =>
        placeAtPointer(pointer, offset, {width: 600, height}, area, wasAbove);

    // Room below: next to the pointer.
    assert.deepStrictEqual(place({x: 300, y: 200}, 270), {x: 312, y: 218, isAbove: false});

    // No room below: above the pointer, and the selected text stays visible while the popup grows.
    assert.deepStrictEqual(place({x: 300, y: 600}, 270), {x: 312, y: 318, isAbove: true});
    assert.deepStrictEqual(place({x: 300, y: 600}, 460, true), {x: 312, y: 128, isAbove: true});

    // It got too tall for the room below and goes above, then stays there even when it gets shorter.
    assert.strictEqual(place({x: 300, y: 500}, 280).isAbove, false);
    assert.strictEqual(place({x: 300, y: 500}, 300).isAbove, true);
    assert.strictEqual(place({x: 300, y: 500}, 250, true).isAbove, true);

    // No room on either side: at least the whole popup is on the screen.
    assert.deepStrictEqual(place({x: 300, y: 400}, 460), {x: 312, y: 340, isAbove: false});

    // Right edge, and a second screen with its own position.
    assert.strictEqual(place({x: 1200, y: 200}, 270).x, 680);
    const second = {x: 1280, y: 0, width: 1920, height: 1080};
    assert.deepStrictEqual(place({x: 1290, y: 1000}, 270, false, second), {x: 1302, y: 718, isAbove: true});

    // Taller than the screen: the top with the title bar stays reachable.
    assert.deepStrictEqual(clampToArea(0, 500, {width: 600, height: 900}, screen), [0, 32]);
}

run().catch(error => {
    console.error(error);
    process.exit(1);
});
