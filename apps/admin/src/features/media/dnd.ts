import { useCallback, useState, type DragEvent, type MouseEvent } from 'react';
import { useDragSource, useDropTarget } from '@dcms/ui';
import type { MediaFolder } from './api';
import { canMoveFolder } from './tree';

/*
 * Two kinds of drag meet on this page. Files and folders of the library move with the shared
 * `DragArea` (ADR 0049); files from the desktop arrive as the browser's own drag events, which
 * that library does not handle. A folder takes both.
 */

/** What is being dragged inside the library. */
export type MediaDrag = { kind: 'files'; ids: string[] } | { kind: 'folder'; id: string };
/** Where it lands; `null` is the top level (for files: Unfiled). */
export type FolderDrop = { folderId: string | null };

/**
 * What a drag of `id` carries, given the current selection: the whole selection when it is part
 * of it, otherwise only itself, as in every file manager.
 */
export function dragPayload(id: string, selected: ReadonlySet<string>): string[] {
  return selected.has(id) ? [...selected] : [id];
}

/** The ids from `anchor` to `id`, in list order; just `id` when there is nothing to reach from. */
export function rangeOf(ids: readonly string[], anchor: string | null, id: string): string[] {
  const from = anchor === null ? -1 : ids.indexOf(anchor);
  const to = ids.indexOf(id);
  return from < 0 || to < 0 ? [id] : ids.slice(Math.min(from, to), Math.max(from, to) + 1);
}

/** Ctrl or Cmd adds one, Shift adds everything up to it. */
export const selectsMore = (event: MouseEvent) => event.ctrlKey || event.metaKey || event.shiftKey;

/** Handlers for files dragged in from the desktop. `preventDefault` on dragover is what permits the drop. */
export function desktopDrop(onFiles: (files: File[]) => void, setOver: (over: boolean) => void) {
  const carriesFiles = (event: DragEvent) => event.dataTransfer.types.includes('Files');
  return {
    onDragOver: (event: DragEvent) => {
      if (!carriesFiles(event)) return;
      event.preventDefault();
      event.dataTransfer.dropEffect = 'copy';
      setOver(true);
    },
    onDragLeave: () => setOver(false),
    onDrop: (event: DragEvent) => {
      if (!carriesFiles(event)) return;
      event.preventDefault();
      setOver(false);
      const files = [...event.dataTransfer.files];
      if (files.length > 0) onFiles(files);
    },
  };
}

/** A folder, wherever it is shown, as a place to drop things: the library's own, or the desktop's. */
export function useFolderDrop({
  id,
  folderId,
  folders,
  accepts = 'both',
  onFiles,
  disabled,
}: {
  /** Unique on the page: one folder is shown in the tree, as a tile and in the path. */
  id: string;
  folderId: string | null;
  folders: readonly MediaFolder[];
  accepts?: 'files' | 'folders' | 'both';
  onFiles: (files: File[], folderId: string | null) => void;
  disabled?: boolean;
}) {
  const [desktopOver, setDesktopOver] = useState(false);
  const { ref, over } = useDropTarget<MediaDrag, FolderDrop>({
    id,
    data: { folderId },
    disabled,
    accepts: (drag) =>
      drag.kind === 'files' ? accepts !== 'folders' : accepts !== 'files' && canMoveFolder(folders, drag.id, folderId),
  });
  return {
    ref,
    over: over || desktopOver,
    handlers: disabled || accepts === 'folders' ? {} : desktopDrop((files) => onFiles(files, folderId), setDesktopOver),
  };
}

/** A folder that can also be picked up and put into another. */
export function useMovableFolder(options: Parameters<typeof useFolderDrop>[0] & { folderId: string }) {
  const drop = useFolderDrop(options);
  const drag = useDragSource<MediaDrag>({
    id: options.id,
    data: { kind: 'folder', id: options.folderId },
    disabled: options.disabled,
  });
  const { ref: dragRef } = drag;
  const { ref: dropRef } = drop;
  const ref = useCallback(
    (element: Element | null) => {
      dragRef(element);
      dropRef(element);
    },
    [dragRef, dropRef],
  );
  return { ...drop, ref, dragging: drag.dragging };
}
