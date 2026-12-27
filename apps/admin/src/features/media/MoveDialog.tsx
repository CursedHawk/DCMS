import { Folder, Inbox } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import { Button, Dialog, DialogContent, DialogHeader, DialogTitle } from '@dcms/ui';
import type { MediaFolder } from './api';
import type { MediaDrag } from './dnd';
import { canMoveFolder, treeRows } from './tree';

/** The way to move files or a folder without dragging: the whole tree, one press to choose. */
export function MoveDialog({
  moving,
  folders,
  onClose,
  onMove,
}: {
  /** Null keeps it closed. */
  moving: MediaDrag | null;
  folders: MediaFolder[];
  onClose: () => void;
  onMove: (moving: MediaDrag, folderId: string | null) => void;
}) {
  const { t } = useTranslation();
  const isFolder = moving?.kind === 'folder';
  const choose = (folderId: string | null) => {
    if (moving) onMove(moving, folderId);
    onClose();
  };
  const refused = (folderId: string | null) => isFolder && !canMoveFolder(folders, moving.id, folderId);

  return (
    <Dialog open={moving !== null} onOpenChange={(open) => !open && onClose()}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>
            {isFolder
              ? t('media.moveFolderTitle', { name: folders.find((f) => f.id === moving.id)?.name ?? '' })
              : t('media.moveFilesTitle', { count: moving?.ids.length ?? 0 })}
          </DialogTitle>
        </DialogHeader>
        <ul className="max-h-[60vh] overflow-y-auto">
          <li>
            <Button variant="ghost" className="w-full justify-start" disabled={refused(null)} onClick={() => choose(null)}>
              <Inbox className="h-4 w-4 shrink-0" /> {t(isFolder ? 'media.folders.top' : 'media.folders.unfiled')}
            </Button>
          </li>
          {treeRows(folders).map(({ folder, depth }) => (
            <li key={folder.id} style={{ paddingLeft: `${Math.min(depth, 8) * 1.25}rem` }}>
              <Button
                variant="ghost"
                className="w-full min-w-0 justify-start"
                disabled={refused(folder.id)}
                onClick={() => choose(folder.id)}
              >
                <Folder className="h-4 w-4 shrink-0" /> <span className="truncate">{folder.name}</span>
              </Button>
            </li>
          ))}
        </ul>
      </DialogContent>
    </Dialog>
  );
}
