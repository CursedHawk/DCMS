import { describe, expect, it } from 'vitest';
import type { MediaFolder } from './api';
import { canMoveFolder, childFolders, folderPath, treeRows } from './tree';

const folder = (id: string, parentId: string | null): MediaFolder => ({ id, name: id, parentId, createdAt: '', assetCount: 0 });
const folders = [folder('brand', null), folder('logos', 'brand'), folder('old', 'logos'), folder('press', null)];
const names = (rows: { folder: MediaFolder }[]) => rows.map((r) => r.folder.id);

describe('the folder tree', () => {
  it('lists every folder under the one it is in', () => {
    expect(treeRows(folders).map((r) => [r.folder.id, r.depth, r.hasChildren])).toEqual([
      ['brand', 0, true], ['logos', 1, true], ['old', 2, false], ['press', 0, false],
    ]);
    expect(names(treeRows(folders, (id) => id === 'brand'))).toEqual(['brand', 'logos', 'press']);
    expect(childFolders(folders, 'brand').map((f) => f.id)).toEqual(['logos']);
  });

  it('shows a folder whose parent is gone at the top level', () => {
    expect(names(treeRows([folder('stray', 'gone')]))).toEqual(['stray']);
  });

  it('knows the way to a folder, and survives a loop', () => {
    expect(folderPath(folders, 'old').map((f) => f.id)).toEqual(['brand', 'logos', 'old']);
    expect(folderPath(folders, null)).toEqual([]);
    expect(folderPath([folder('a', 'b'), folder('b', 'a')], 'a')).toHaveLength(2);
  });

  it('refuses a folder into itself, into what it holds, and where it already is', () => {
    expect(canMoveFolder(folders, 'brand', 'brand')).toBe(false);
    expect(canMoveFolder(folders, 'brand', 'old')).toBe(false);
    expect(canMoveFolder(folders, 'logos', 'brand')).toBe(false);
    expect(canMoveFolder(folders, 'press', null)).toBe(false);
    expect(canMoveFolder(folders, 'logos', null)).toBe(true);
    expect(canMoveFolder(folders, 'press', 'old')).toBe(true);
  });
});
