import type { Locator } from '@playwright/test';

/** Middle of an element, scrolled into view and at rest: a dropped item glides to its place first. */
async function centre(locator: Locator) {
  await locator.hover();
  const box = await locator.boundingBox();
  if (!box) throw new Error('drag: element has no box');
  return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
}

/** Drags with the mouse, for everything built on dnd-kit (`SortableList`, `DragArea`). */
export async function pointerDrag(source: Locator, target: Locator, options: { drop?: boolean } = {}): Promise<void> {
  const { mouse } = source.page();
  // The target first: reaching it can scroll, which would leave the source's place out of date.
  await target.hover();
  const from = await centre(source);
  const to = await centre(target);
  await mouse.move(from.x, from.y);
  await mouse.down();
  // Past the distance that makes a press a drag, then on in steps: collisions are computed as it moves.
  await mouse.move(from.x + 8, from.y + 8, { steps: 4 });
  await mouse.move(to.x, to.y, { steps: 12 });
  // The target is found a frame after the last move.
  await source.page().waitForTimeout(150);
  if (options.drop === false) return;
  await mouse.up();
  // The drop is reported a frame or two later; under load the next click would come first.
  await source.page().waitForFunction(() => !document.querySelector('[data-dnd-dragging]'));
}

/** The same with a finger: held still first, which is what tells a drag from a scroll. */
export async function touchDrag(source: Locator, target: Locator): Promise<void> {
  const page = source.page();
  // The target first: reaching it can scroll, which would leave the source's place out of date.
  await target.hover();
  const from = await centre(source);
  const to = await centre(target);
  const cdp = await page.context().newCDPSession(page);
  const touch = (type: 'touchStart' | 'touchMove' | 'touchEnd', points: { x: number; y: number }[]) =>
    cdp.send('Input.dispatchTouchEvent', { type, touchPoints: points });
  await touch('touchStart', [from]);
  await page.waitForTimeout(350);
  for (let step = 1; step <= 12; step++) {
    await touch('touchMove', [{ x: from.x + ((to.x - from.x) * step) / 12, y: from.y + ((to.y - from.y) * step) / 12 }]);
  }
  await page.waitForTimeout(150);
  await touch('touchEnd', []);
}

/** Picks an item up by its handle, moves it `presses` steps with an arrow key and drops it. */
export async function keyboardDrag(handle: Locator, key: 'ArrowUp' | 'ArrowDown' | 'ArrowLeft' | 'ArrowRight', presses = 1): Promise<void> {
  const page = handle.page();
  // At rest first: nothing can be picked up while the last drop still glides to its place.
  await handle.hover();
  await handle.focus();
  await page.keyboard.press('Space');
  for (let i = 0; i < presses; i++) {
    await page.waitForTimeout(100);
    await page.keyboard.press(key);
  }
  await page.waitForTimeout(150);
  await page.keyboard.press('Space');
}
