import { Check, ChevronRight, Folder, FolderInput, FolderPlus, Images, Inbox, MoreVertical, Pencil, Trash2, X } from 'lucide-react';
import { useEffect, useState, type ReactNode } from 'react';
import { useTranslation } from 'react-i18next';
import {
  Button,
  cn,
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuTrigger,
  Input,
  toastApiError,
  useConfirm,
} from '@dcms/ui';
import { ROOT_FOLDER, type MediaFolder, useCreateFolder, useDeleteFolder, useRenameFolder } from './api';
import { useFolderDrop, useMovableFolder } from './dnd';
import { folderPath, treeRows, type TreeRow } from './tree';

type OnFiles = (files: File[], folderId: string | null) => void;

/** How long a drag rests on a closed folder before it opens. */
const SPRING_MS = 600;

/**
 * The library's folders as a tree, under the "All media" and "Unfiled" views. `value` is the
 * active one (undefined = all, ROOT_FOLDER = unfiled, otherwise a folder id). Rows are dragged
 * into each other and take files, from the grid or from the desktop.
 */
export function FolderRail({
  folders,
  value,
  onSelect,
  totalCount,
  canWrite,
  onFiles,
  onMoveFolder,
}: {
  folders: MediaFolder[];
  value: string | undefined;
  onSelect: (value: string | undefined) => void;
  totalCount: number;
  canWrite: boolean;
  onFiles: OnFiles;
  /** Asks where to move a folder: the way that needs no dragging. */
  onMoveFolder: (id: string) => void;
}) {
  const { t } = useTranslation();
  const confirm = useConfirm();
  const [opened, setOpened] = useState<ReadonlySet<string>>(new Set());
  // Where a new folder's name is being typed: `null` is the top level, undefined is nowhere.
  const [creatingIn, setCreatingIn] = useState<string | null | undefined>(undefined);
  const [editingId, setEditingId] = useState<string | null>(null);

  const create = useCreateFolder();
  const rename = useRenameFolder();
  const remove = useDeleteFolder();

  const setOpen = (id: string, open: boolean) =>
    setOpened((prev) => {
      const next = new Set(prev);
      if (open) next.add(id);
      else next.delete(id);
      return next;
    });

  // Going to a folder, from a tile or a link, shows it in the tree too.
  const way = folderPath(folders, value).slice(0, -1).map((f) => f.id).join();
  useEffect(() => {
    if (way) setOpened((prev) => new Set([...prev, ...way.split(',')]));
  }, [way]);

  const filedCount = folders.reduce((sum, f) => sum + f.assetCount, 0);

  const del = async (f: MediaFolder) => {
    if (!(await confirm({ title: t('media.folders.deleteConfirm', { name: f.name }), destructive: true }))) return;
    remove.mutate(f.id, {
      onSuccess: () => {
        if (value === f.id) onSelect(f.parentId ?? undefined);
      },
      onError: (e) => toastApiError(e, t),
    });
  };

  const nameNew = (parentId: string | null) => (
    <NameField
      initial=""
      onCancel={() => setCreatingIn(undefined)}
      onSubmit={(name) =>
        create.mutate({ name, parentId }, { onSuccess: () => setCreatingIn(undefined), onError: (e) => toastApiError(e, t) })
      }
    />
  );

  return (
    <div className="space-y-0.5">
      {/* A folder dropped on "All media" goes to the top level; a file dropped on "Unfiled"
          comes back out of its folder. */}
      <ViewRow
        dropId="rail:all"
        accepts="folders"
        folders={folders}
        disabled={!canWrite}
        onFiles={onFiles}
        active={value === undefined}
        onClick={() => onSelect(undefined)}
        icon={<Images className="h-4 w-4 shrink-0" />}
        label={t('media.folders.all')}
        count={totalCount}
      />
      <ViewRow
        dropId="rail:unfiled"
        accepts="files"
        folders={folders}
        disabled={!canWrite}
        onFiles={onFiles}
        active={value === ROOT_FOLDER}
        onClick={() => onSelect(ROOT_FOLDER)}
        icon={<Inbox className="h-4 w-4 shrink-0" />}
        label={t('media.folders.unfiled')}
        count={Math.max(0, totalCount - filedCount)}
      />

      <div className="!my-2 flex items-center justify-between px-2.5 pt-1">
        <span className="text-2xs font-semibold uppercase tracking-wide text-muted-foreground">
          {t('media.folders.title')}
        </span>
        {canWrite ? (
          <button
            type="button"
            onClick={() => setCreatingIn((c) => (c === null ? undefined : null))}
            className="text-muted-foreground hover:text-foreground"
            aria-label={t('media.folders.new')}
            title={t('media.folders.new')}
          >
            <FolderPlus className="h-4 w-4" />
          </button>
        ) : null}
      </div>

      {creatingIn === null ? nameNew(null) : null}

      {treeRows(folders, (id) => opened.has(id)).map((row) => {
        const { folder: f, depth } = row;
        return (
          <div key={f.id}>
            {editingId === f.id ? (
              <NameField
                initial={f.name}
                onCancel={() => setEditingId(null)}
                onSubmit={(name) =>
                  rename.mutate({ id: f.id, name }, { onSuccess: () => setEditingId(null), onError: (e) => toastApiError(e, t) })
                }
              />
            ) : (
              <FolderRow
                row={row}
                folders={folders}
                active={value === f.id}
                open={opened.has(f.id)}
                onOpen={(open) => setOpen(f.id, open)}
                onSelect={() => onSelect(f.id)}
                onFiles={onFiles}
                canWrite={canWrite}
                menu={
                  <>
                    <DropdownMenuItem
                      onSelect={() => {
                        setOpen(f.id, true);
                        setCreatingIn(f.id);
                      }}
                    >
                      <FolderPlus className="h-4 w-4" /> {t('media.folders.newInside')}
                    </DropdownMenuItem>
                    <DropdownMenuItem onSelect={() => setEditingId(f.id)}>
                      <Pencil className="h-4 w-4" /> {t('common.rename')}
                    </DropdownMenuItem>
                    <DropdownMenuItem onSelect={() => onMoveFolder(f.id)}>
                      <FolderInput className="h-4 w-4" /> {t('media.moveToMenu')}
                    </DropdownMenuItem>
                    <DropdownMenuItem destructive onSelect={() => void del(f)}>
                      <Trash2 className="h-4 w-4" /> {t('common.delete')}
                    </DropdownMenuItem>
                  </>
                }
              />
            )}
            {creatingIn === f.id ? <div style={{ paddingLeft: indent(depth + 1) }}>{nameNew(f.id)}</div> : null}
          </div>
        );
      })}
    </div>
  );
}

// Past a few levels the names need the room more than the shape does.
const indent = (depth: number) => `${Math.min(depth, 5) * 0.75}rem`;

const rowClass = (active: boolean, over: boolean) =>
  cn(
    'flex w-full items-center gap-2 rounded-md px-2.5 py-1.5 text-sm transition-colors',
    active ? 'bg-accent font-medium text-accent-foreground' : 'text-muted-foreground hover:bg-accent/50',
    over && 'ring-2 ring-primary',
  );

/** "All media" or "Unfiled": a view of the library, not a folder in it. */
function ViewRow({
  dropId,
  accepts,
  folders,
  disabled,
  onFiles,
  active,
  onClick,
  icon,
  label,
  count,
}: {
  dropId: string;
  accepts: 'files' | 'folders';
  folders: MediaFolder[];
  disabled: boolean;
  onFiles: OnFiles;
  active: boolean;
  onClick: () => void;
  icon: ReactNode;
  label: string;
  count: number;
}) {
  const { ref, over, handlers } = useFolderDrop({ id: dropId, folderId: null, folders, accepts, onFiles, disabled });
  return (
    <button ref={ref} type="button" onClick={onClick} {...handlers} className={rowClass(active, over)}>
      {icon}
      <span className="flex-1 truncate text-left">{label}</span>
      <span className="text-xs tabular-nums opacity-70">{count}</span>
    </button>
  );
}

function FolderRow({
  row: { folder, depth, hasChildren },
  folders,
  active,
  open,
  onOpen,
  onSelect,
  onFiles,
  canWrite,
  menu,
}: {
  row: TreeRow;
  folders: MediaFolder[];
  active: boolean;
  open: boolean;
  onOpen: (open: boolean) => void;
  onSelect: () => void;
  onFiles: OnFiles;
  canWrite: boolean;
  menu: ReactNode;
}) {
  const { t } = useTranslation();
  const { ref, over, handlers, dragging } = useMovableFolder({
    id: `rail:${folder.id}`,
    folderId: folder.id,
    folders,
    onFiles,
    disabled: !canWrite,
  });

  const springs = over && hasChildren && !open;
  useEffect(() => {
    if (!springs) return;
    const timer = setTimeout(() => onOpen(true), SPRING_MS);
    return () => clearTimeout(timer);
    // `onOpen` is new on every render, and a drag renders often: the timer would never run out.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [springs]);

  return (
    <div
      ref={ref}
      {...handlers}
      style={{ marginLeft: indent(depth), width: 'auto' }}
      className={cn('group', rowClass(active, over), 'gap-1 pl-1', dragging && 'opacity-50')}
    >
      {hasChildren ? (
        <button
          type="button"
          onClick={() => onOpen(!open)}
          aria-expanded={open}
          aria-label={t('media.folders.inside', { name: folder.name })}
          className="shrink-0 rounded p-0.5 hover:text-foreground"
        >
          <ChevronRight className={cn('h-3.5 w-3.5 transition-transform', open && 'rotate-90')} />
        </button>
      ) : (
        <span className="w-[1.125rem] shrink-0" />
      )}
      <button type="button" onClick={onSelect} className="flex min-w-0 flex-1 items-center gap-2 text-left">
        <Folder className="h-4 w-4 shrink-0" />
        <span className="flex-1 truncate" title={folder.name}>
          {folder.name}
        </span>
        <span className="text-xs tabular-nums opacity-70">{folder.assetCount}</span>
      </button>
      {canWrite ? (
        <DropdownMenu>
          <DropdownMenuTrigger asChild>
            <button
              type="button"
              className="shrink-0 can-hover:opacity-0 transition-opacity focus-visible:opacity-100 group-hover:opacity-100 data-[state=open]:opacity-100"
              aria-label={t('common.actions')}
            >
              <MoreVertical className="h-4 w-4" />
            </button>
          </DropdownMenuTrigger>
          {/* Closing hands the focus back to the button, unless a name field just opened and has it. */}
          <DropdownMenuContent
            align="end"
            onCloseAutoFocus={(e) => document.activeElement instanceof HTMLInputElement && e.preventDefault()}
          >
            {menu}
          </DropdownMenuContent>
        </DropdownMenu>
      ) : null}
    </div>
  );
}

function NameField({ initial, onSubmit, onCancel }: { initial: string; onSubmit: (name: string) => void; onCancel: () => void }) {
  const { t } = useTranslation();
  const [name, setName] = useState(initial);
  const submit = () => (name.trim() && name.trim() !== initial ? onSubmit(name.trim()) : onCancel());
  return (
    <div className="flex items-center gap-1 px-1 pb-1">
      <Input
        autoFocus
        value={name}
        onChange={(e) => setName(e.target.value)}
        onKeyDown={(e) => {
          if (e.key === 'Enter') submit();
          if (e.key === 'Escape') onCancel();
        }}
        aria-label={t('media.folders.namePlaceholder')}
        placeholder={t('media.folders.namePlaceholder')}
        className="h-8"
      />
      <Button size="icon" variant="ghost" className="h-8 w-8 shrink-0" onClick={submit} aria-label={t('actions.save')}>
        <Check className="h-4 w-4" />
      </Button>
      <Button size="icon" variant="ghost" className="h-8 w-8 shrink-0" onClick={onCancel} aria-label={t('actions.cancel')}>
        <X className="h-4 w-4" />
      </Button>
    </div>
  );
}
