import { useQueryClient } from '@tanstack/react-query';
import { useRef, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { toastApiError } from '@dcms/ui';
import { ApiError, api } from '../../lib/api';
import { formatSize, useMediaUsage, type MediaUsage } from './api';

/** One queued file and how far it has got. */
export interface UploadItem {
  id: number;
  name: string;
  size: number;
  /** 0–1 of bytes sent; 1 while the server is still processing the request. */
  progress: number;
  status: 'pending' | 'uploading' | 'done' | 'error';
  error?: string;
}

let nextId = 0;

// The server's ceilings (MediaIngestService), checked here as well so a file that cannot be
// accepted is refused before its bytes are sent rather than after.
const MAX_UPLOAD_BYTES = 1024 ** 3;
const MAX_IMAGE_BYTES = 50 * 1024 ** 2;

export type Uploads = ReturnType<typeof useUploads>;

/**
 * The upload queue: files are sent one at a time to /admin/media, each with its own progress.
 * More files can join while it runs, each batch into its own folder.
 *
 * Sequential rather than parallel on purpose: media files are large, and the per-file bars are
 * only meaningful if the browser is not splitting bandwidth between six of them at once.
 */
export function useUploads() {
  const { t } = useTranslation();
  const qc = useQueryClient();
  // Loaded for its data, which `send` reads from the cache as it goes.
  useMediaUsage();
  const [items, setItems] = useState<UploadItem[]>([]);
  const [busy, setBusy] = useState(false);
  const waiting = useRef(0);
  const queue = useRef(Promise.resolve());

  const patch = (id: number, changes: Partial<UploadItem>) =>
    setItems((prev) => prev.map((it) => (it.id === id ? { ...it, ...changes } : it)));

  async function send(
    files: readonly File[],
    rows: readonly UploadItem[],
    folderId: string | null,
    onUploaded?: (id: string, fileName: string) => void,
  ) {
    // Room left under the tenant's cap, spent as the batch goes. Possibly a little stale; the
    // server checks again, so this only saves sending a file that will be refused.
    const usage = qc.getQueryData<MediaUsage>(['media-usage']);
    let room = usage ? usage.quotaBytes - usage.totalBytes : Infinity;
    for (const [index, file] of files.entries()) {
      const { id } = rows[index];
      const refusal =
        file.size > MAX_UPLOAD_BYTES
          ? t('media.limits.tooLarge')
          : file.type.startsWith('image/') && file.size > MAX_IMAGE_BYTES
            ? t('media.limits.imageTooLarge')
            : file.size > room
              ? t('media.limits.noRoom', { free: formatSize(Math.max(room, 0)) })
              : null;
      if (refusal) {
        patch(id, { status: 'error', error: refusal });
        continue;
      }
      room -= file.size;
      patch(id, { status: 'uploading', progress: 0 });
      try {
        const form = new FormData();
        form.append('file', file);
        if (folderId) form.append('folderId', folderId);
        const res = await api.uploadWithProgress<{ id: string }>('/admin/media', form, (progress) => patch(id, { progress }));
        patch(id, { status: 'done', progress: 1 });
        onUploaded?.(res.id, file.name);
      } catch (e) {
        patch(id, { status: 'error', error: e instanceof ApiError ? e.message : t('errors.generic') });
        toastApiError(e, t, file.name);
      }
    }
    await Promise.all(
      ['media', 'media-folders', 'media-usage'].map((key) => qc.invalidateQueries({ queryKey: [key] })),
    ).catch(() => undefined);
  }

  function upload(files: readonly File[], folderId: string | null, onUploaded?: (id: string, fileName: string) => void) {
    if (files.length === 0) return;
    const rows = files.map((f): UploadItem => ({ id: nextId++, name: f.name, size: f.size, progress: 0, status: 'pending' }));
    // The rows of a finished run have been read by now; those of one still going stay.
    const running = waiting.current > 0;
    setItems((prev) => [...(running ? prev : []), ...rows]);
    waiting.current += 1;
    setBusy(true);
    queue.current = queue.current
      .then(() => send(files, rows, folderId, onUploaded))
      .finally(() => {
        waiting.current -= 1;
        if (waiting.current > 0) return;
        setBusy(false);
        // Clear the finished rows, but keep failures on screen — they are the only
        // record of what went wrong once the toast has gone.
        setItems((prev) => prev.filter((it) => it.status === 'error'));
      });
  }

  return { items, busy, upload };
}
