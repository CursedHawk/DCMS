import type { MediaFolder } from './api';

export interface TreeRow {
  folder: MediaFolder;
  depth: number;
  hasChildren: boolean;
}

/** Folders by the one they are in. A folder whose parent is not there counts as top-level, never as lost. */
function byParent(folders: readonly MediaFolder[]): Map<string | null, MediaFolder[]> {
  const known = new Set(folders.map((f) => f.id));
  const map = new Map<string | null, MediaFolder[]>();
  for (const f of folders) {
    const parent = f.parentId && known.has(f.parentId) ? f.parentId : null;
    map.set(parent, [...(map.get(parent) ?? []), f]);
  }
  return map;
}

/** The folders directly in `parentId` (`null` = top level). */
export function childFolders(folders: readonly MediaFolder[], parentId: string | null): MediaFolder[] {
  return byParent(folders).get(parentId) ?? [];
}

/** The tree from top to bottom, one row per folder; what a closed one holds is left out. */
export function treeRows(folders: readonly MediaFolder[], isOpen: (id: string) => boolean = () => true): TreeRow[] {
  const map = byParent(folders);
  const rows: TreeRow[] = [];
  const walk = (parentId: string | null, depth: number) => {
    for (const folder of map.get(parentId) ?? []) {
      const hasChildren = map.has(folder.id);
      rows.push({ folder, depth, hasChildren });
      if (hasChildren && isOpen(folder.id)) walk(folder.id, depth + 1);
    }
  };
  walk(null, 0);
  return rows;
}

/** From the top level down to the folder itself. */
export function folderPath(folders: readonly MediaFolder[], id: string | null | undefined): MediaFolder[] {
  const path: MediaFolder[] = [];
  let at = folders.find((f) => f.id === id);
  while (at && !path.includes(at)) {
    path.unshift(at);
    const { parentId } = at;
    at = folders.find((f) => f.id === parentId);
  }
  return path;
}

/** Whether a folder can go into `parentId`: not where it already is, nor into itself or anything it holds. */
export function canMoveFolder(folders: readonly MediaFolder[], id: string, parentId: string | null): boolean {
  const folder = folders.find((f) => f.id === id);
  if (!folder || (folder.parentId ?? null) === parentId) return false;
  return !folderPath(folders, parentId).some((f) => f.id === id);
}
