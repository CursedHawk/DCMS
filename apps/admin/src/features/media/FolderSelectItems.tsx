import { SelectItem } from '@dcms/ui';
import type { MediaFolder } from './api';
import { treeRows } from './tree';

/** The folder tree as the options of a `Select`, each indented under the one it is in. */
export function FolderSelectItems({ folders }: { folders: readonly MediaFolder[] }) {
  return treeRows(folders).map(({ folder, depth }) => (
    <SelectItem key={folder.id} value={folder.id}>
      <span style={{ paddingLeft: `${Math.min(depth, 8) * 0.75}rem` }}>{folder.name}</span>
    </SelectItem>
  ));
}
