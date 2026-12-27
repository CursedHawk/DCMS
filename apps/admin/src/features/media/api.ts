import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { api } from '../../lib/api';

export type MediaCategory = 'Image' | 'Video' | 'Audio' | 'File';
export type MediaStatus = 'Uploaded' | 'Processing' | 'Ready' | 'Failed';

/** Sentinel folder id for the top-level "unfiled" view (assets with no folder). */
export const ROOT_FOLDER = '00000000-0000-0000-0000-000000000000';

export interface MediaAsset {
  id: string;
  category: MediaCategory;
  fileName: string;
  status: MediaStatus;
  sizeBytes: number;
  folderId: string | null;
  createdAt: string;
  /** Total bytes of derived renditions (the "compressed" footprint). */
  variantBytes: number;
  variantCount: number;
  /** The original was deleted to free space; its web copies answer for it. */
  originalDeleted: boolean;
  /** Ready, with a web copy that can stand in for the original (pictures, audio). */
  canDeleteOriginal: boolean;
  width?: number | null;
  height?: number | null;
}

export interface MediaVariant {
  kind: string;
  width?: number;
  height?: number;
  sizeBytes: number;
  contentType: string;
}

export interface MediaDetail {
  id: string;
  category: MediaCategory;
  fileName: string;
  contentType: string;
  status: MediaStatus;
  error?: string;
  sizeBytes: number;
  folderId: string | null;
  createdAt: string;
  originalDeletedAt: string | null;
  canDeleteOriginal: boolean;
  variants: MediaVariant[];
}

export interface MediaFolder {
  id: string;
  name: string;
  parentId: string | null;
  createdAt: string;
  assetCount: number;
}

export interface MediaUsage {
  originalBytes: number;
  variantBytes: number;
  totalBytes: number;
  /** The tenant's storage cap; set by the platform operator. Uploads are refused past it. */
  quotaBytes: number;
  assetCount: number;
  folderCount: number;
  byCategory: { category: MediaCategory; count: number; originalBytes: number }[];
}

export type MediaSort = 'created' | 'name' | 'size';

export interface MediaListQuery {
  /** Undefined → the whole library; `ROOT_FOLDER` → only unfiled files; otherwise that folder's. */
  folderId?: string;
  search?: string;
  category?: MediaCategory;
  sort?: MediaSort;
  dir?: 'asc' | 'desc';
}

export interface MediaListPage {
  items: MediaAsset[];
  /** Opaque; hand it back to continue. Null when this was the last page. */
  nextCursor: string | null;
  /** How many files match, loaded or not. */
  total: number;
}

function fetchMediaPage(query: MediaListQuery, cursor: string | null, limit?: number) {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries({ ...query, search: query.search?.trim(), cursor, limit })) {
    if (value) params.set(key, String(value));
  }
  return api.get<MediaListPage>(`/admin/media/page?${params.toString()}`);
}

/**
 * The library's files a page at a time, searched and sorted by the server.
 *
 * Kept current by the hub alone: media-worker publishes `media.processed` / `media.failed`,
 * admin-api turns those into a `media` resource change, and every query under `media` refetches.
 * A dropped socket is covered by `useHubRevalidation` in the shell.
 */
export function useMediaPages(query: MediaListQuery) {
  return useInfiniteQuery({
    queryKey: ['media', 'page', query],
    initialPageParam: null as string | null,
    queryFn: ({ pageParam }) => fetchMediaPage(query, pageParam),
    getNextPageParam: (last) => last.nextCursor ?? undefined,
    // Typing in the search box must not blank the grid between answers.
    placeholderData: keepPreviousData,
  });
}

/** Every matching file, not only those loaded so far. */
export async function fetchAllMedia(query: MediaListQuery): Promise<MediaAsset[]> {
  const all: MediaAsset[] = [];
  let cursor: string | null = null;
  do {
    const page: MediaListPage = await fetchMediaPage(query, cursor, 200);
    all.push(...page.items);
    cursor = page.nextCursor;
  } while (cursor);
  return all;
}

export function useMediaDetail(id: string | undefined) {
  return useQuery({
    queryKey: ['media-detail', id],
    enabled: !!id,
    queryFn: () => api.get<MediaDetail>(`/admin/media/${id}`),
    // Same reasoning as the list above: the hub is the mechanism, and there is no longer an
    // insurance policy in the query because the insurance moved to the shell.
  });
}

export function useMediaFolders() {
  return useQuery({
    queryKey: ['media-folders'],
    queryFn: () => api.get<MediaFolder[]>('/admin/media/folders'),
  });
}

export function useMediaUsage() {
  return useQuery({
    queryKey: ['media-usage'],
    queryFn: () => api.get<MediaUsage>('/admin/media/usage'),
  });
}

/** Invalidates every media-related query after a mutation. */
function useInvalidateMedia() {
  const qc = useQueryClient();
  return () =>
    Promise.all([
      qc.invalidateQueries({ queryKey: ['media'] }),
      qc.invalidateQueries({ queryKey: ['media-folders'] }),
      qc.invalidateQueries({ queryKey: ['media-usage'] }),
      qc.invalidateQueries({ queryKey: ['media-detail'] }),
    ]);
}

export function useCreateFolder() {
  const invalidate = useInvalidateMedia();
  return useMutation({
    mutationFn: (body: { name: string; parentId?: string | null }) =>
      api.post<MediaFolder>('/admin/media/folders', body),
    onSuccess: invalidate,
  });
}

export function useRenameFolder() {
  const invalidate = useInvalidateMedia();
  return useMutation({
    mutationFn: ({ id, name }: { id: string; name: string }) =>
      api.patch<void>(`/admin/media/folders/${id}`, { name }),
    onSuccess: invalidate,
  });
}

export function useMoveFolder() {
  const invalidate = useInvalidateMedia();
  return useMutation({
    mutationFn: ({ id, parentId }: { id: string; parentId: string | null }) =>
      api.post<void>(`/admin/media/folders/${id}/move`, { parentId }),
    onSuccess: invalidate,
  });
}

export function useDeleteFolder() {
  const invalidate = useInvalidateMedia();
  return useMutation({
    mutationFn: (id: string) => api.del<void>(`/admin/media/folders/${id}`),
    onSuccess: invalidate,
  });
}

export function useRenameAsset() {
  const invalidate = useInvalidateMedia();
  return useMutation({
    mutationFn: ({ id, fileName }: { id: string; fileName: string }) =>
      api.patch<void>(`/admin/media/${id}`, { fileName }),
    onSuccess: invalidate,
  });
}

export function useMoveAssets() {
  const invalidate = useInvalidateMedia();
  return useMutation({
    mutationFn: ({ ids, folderId }: { ids: string[]; folderId: string | null }) =>
      api.post<{ moved: number }>('/admin/media/move', { ids, folderId }),
    onSuccess: invalidate,
  });
}

export function useDeleteAssets() {
  const invalidate = useInvalidateMedia();
  return useMutation({
    mutationFn: (ids: string[]) => api.post<{ deleted: number }>('/admin/media/delete', { ids }),
    onSuccess: invalidate,
  });
}

/** Deletes originals that have web copies to stand in for them; the server skips the rest. */
export function useDeleteOriginals() {
  const invalidate = useInvalidateMedia();
  return useMutation({
    mutationFn: (ids: string[]) =>
      api.post<{ deleted: number; skipped: number; freedBytes: number }>('/admin/media/delete-originals', { ids }),
    onSuccess: invalidate,
  });
}

export function formatSize(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  if (bytes < 1024 * 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  return `${(bytes / (1024 * 1024 * 1024)).toFixed(2)} GB`;
}

/** Short, locale-aware absolute date (e.g. "11 Aug 2026"). */
export function formatDate(iso: string): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  return d.toLocaleDateString(undefined, { day: 'numeric', month: 'short', year: 'numeric' });
}
