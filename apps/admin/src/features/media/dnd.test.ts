import type { DragEvent } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { desktopDrop, dragPayload, rangeOf } from './dnd';

const drag = (types: string[], files: File[] = []) =>
  ({ preventDefault: vi.fn(), dataTransfer: { types, files, dropEffect: 'none' } }) as unknown as DragEvent;

describe('what a drag carries', () => {
  it('is the whole selection when the dragged file is part of it, and only that file when not', () => {
    expect(dragPayload('a', new Set(['a', 'b']))).toEqual(['a', 'b']);
    expect(dragPayload('c', new Set(['a', 'b']))).toEqual(['c']);
  });
});

describe('a Shift selection', () => {
  const ids = ['a', 'b', 'c', 'd'];
  it('reaches from the last file picked, in either direction', () => {
    expect(rangeOf(ids, 'b', 'd')).toEqual(['b', 'c', 'd']);
    expect(rangeOf(ids, 'd', 'b')).toEqual(['b', 'c', 'd']);
  });
  it('is the one file when there is nothing to reach from', () => {
    expect(rangeOf(ids, null, 'c')).toEqual(['c']);
    expect(rangeOf(ids, 'gone', 'c')).toEqual(['c']);
  });
});

describe('a drag from the desktop', () => {
  it('is taken when it carries files', () => {
    const onFiles = vi.fn();
    const file = new File(['x'], 'x.png');
    const over = drag(['Files']);
    const handlers = desktopDrop(onFiles, vi.fn());
    handlers.onDragOver(over);
    expect(over.preventDefault).toHaveBeenCalled();
    handlers.onDrop(drag(['Files'], [file]));
    expect(onFiles).toHaveBeenCalledWith([file]);
  });

  it('is left alone when it is text or a link', () => {
    const onFiles = vi.fn();
    const over = drag(['text/plain']);
    const handlers = desktopDrop(onFiles, vi.fn());
    handlers.onDragOver(over);
    handlers.onDrop(over);
    expect(over.preventDefault).not.toHaveBeenCalled();
    expect(onFiles).not.toHaveBeenCalled();
  });
});
