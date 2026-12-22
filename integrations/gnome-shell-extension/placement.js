// Placement rules without any GNOME Shell imports, so that plain Node.js can test them.

const POINTER_GAP = 12; // between the pointer and a window above it

// Keeps a window of this size inside the area.
export function clampToArea(x, y, size, area) {
    const maxX = area.x + Math.max(0, area.width - size.width);
    const maxY = area.y + Math.max(0, area.height - size.height);
    return [Math.min(Math.max(x, area.x), maxX), Math.min(Math.max(y, area.y), maxY)];
}

// Below the pointer, or above it when there is only room there, so that the
// selected text stays visible. A window that is above stays above.
export function placeAtPointer(pointer, offset, size, area, wasAbove) {
    const below = pointer.y + offset.y;
    const above = pointer.y - POINTER_GAP - size.height;
    const fitsBelow = below + size.height <= area.y + area.height;
    const isAbove = wasAbove || (!fitsBelow && above >= area.y);
    const [x, y] = clampToArea(pointer.x + offset.x, isAbove ? above : below, size, area);
    return {x, y, isAbove};
}
