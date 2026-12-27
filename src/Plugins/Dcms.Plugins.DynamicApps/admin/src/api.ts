import { useEffect } from 'react';
import { keepPreviousData, queryOptions, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { toast, toastApiError } from '@dcms/ui';
import { instancePath, useOpenAssistant, usePluginApi, usePluginScreen, usePluginT } from '@dcms/plugin-ui';
import { stillAs } from './model/undo';

// ---------------------------------------------------------------------------------------------
// The configuration document (Dcms.Plugins.DynamicApps.Api.Model), as the server sends it.
// ---------------------------------------------------------------------------------------------

export type FieldType =
  | 'text' | 'longText' | 'integer' | 'decimal' | 'boolean' | 'date' | 'dateTime'
  | 'email' | 'url' | 'choice' | 'multiChoice' | 'media' | 'json';

export const FIELD_TYPES: FieldType[] = [
  'text', 'longText', 'integer', 'decimal', 'boolean', 'date', 'dateTime', 'email', 'url', 'choice', 'multiChoice', 'media', 'json',
];

export interface FieldDef {
  id: string;
  apiName: string;
  displayName: string;
  description?: string;
  type: FieldType;
  required: boolean;
  unique: boolean;
  searchable: boolean;
  sortable: boolean;
  filterable: boolean;
  deprecated: boolean;
  readOnly: boolean;
  hiddenFromPublic: boolean;
  default?: unknown;
  maxLength?: number;
  minimum?: number;
  maximum?: number;
  choiceSetId?: string;
  /** When new: the live field of this table whose values it takes over at publish. */
  copyFrom?: string;
}

export interface PublicAccess {
  read: 'none' | 'all' | 'own';
  create: boolean;
  updateOwn: boolean;
  deleteOwn: boolean;
  /** Row access: a signed-in user also reaches each record one of these matches for them. */
  rules?: RowRule[];
}

/** Follow `path` (navigation api names) from a record; it is the user's when `field` there holds what `matches` names of them. */
export interface RowRule {
  path: string[];
  field: string;
  matches: string;
  read: boolean;
  update: boolean;
  delete: boolean;
}

export interface IndexDef {
  id: string;
  apiName: string;
  fieldIds: string[];
  unique: boolean;
}

export interface TableDef {
  id: string;
  apiName: string;
  displayName: string;
  pluralName?: string;
  description?: string;
  primaryFieldId?: string;
  enabled: boolean;
  /** Its rows deploy between environments with the app: data the app needs to work. */
  system?: boolean;
  public: PublicAccess;
  fields: FieldDef[];
  indexes: IndexDef[];
}

export type RelationshipKind = 'manyToOne' | 'oneToOne' | 'manyToMany';

export interface RelationshipDef {
  id: string;
  apiName: string;
  displayName?: string;
  kind: RelationshipKind;
  sourceTableId: string;
  targetTableId: string;
  inverseApiName?: string;
  required: boolean;
  onDelete: 'restrict' | 'setNull' | 'cascade';
  /** When new: the live text field of the source table holding the record ids it takes over at publish. */
  copyFrom?: string;
}

export interface ChoiceSetDef {
  id: string;
  apiName: string;
  displayName: string;
  options: { value: string; label: string; color?: string }[];
}

export interface ViewDef {
  id: string;
  apiName: string;
  displayName: string;
  tableId: string;
  columns: string[];
  sort: { fieldId: string; descending: boolean }[];
  /** Shown as a board: the choice field whose options are its columns. */
  boardFieldId?: string;
  isDefault: boolean;
}

export interface FlowStep {
  id: string;
  action: string;
  input: Record<string, unknown>;
  condition?: string;
}

export interface FlowDef {
  id: string;
  apiName: string;
  displayName: string;
  description?: string;
  enabled: boolean;
  trigger: { event: string; tableId?: string; relationshipId?: string; changedFields: string[]; everyMinutes?: number };
  condition?: string;
  steps: FlowStep[];
}

export interface AppConfig {
  schemaVersion: number;
  settings: { description?: string };
  tables: TableDef[];
  relationships: RelationshipDef[];
  choiceSets: ChoiceSetDef[];
  views: ViewDef[];
  flows: FlowDef[];
}

export interface RevisionInfo {
  id: string;
  number: number;
  status: 'draft' | 'published' | 'superseded' | 'rolledBack' | 'discarded';
  source: 'human' | 'ai' | 'system' | 'import';
  hash: string;
  parentId?: string;
  basePublishedId?: string;
  description?: string;
  createdBy?: string;
  createdAt: string;
  updatedAt: string;
  validatedAt?: string;
  publishedAt?: string;
  publishedBy?: string;
  sourceConversationId?: string;
}

export interface AppState {
  draft: RevisionInfo | null;
  published: RevisionInfo | null;
  hash: string;
  /** Deployments bring this app's configuration here: it cannot be changed in this environment. */
  managed?: boolean;
}

/** Where tables stand on the diagram, by table id. */
export type Positions = Record<string, { x: number; y: number }>;

export interface RevisionDocument {
  revision: RevisionInfo;
  config: AppConfig;
}

export interface ConfigChange {
  op: 'create' | 'update' | 'delete';
  resourceType: string;
  resourceId?: string;
  path: string;
  before?: unknown;
  after?: unknown;
  destructive: boolean;
}

export interface ConfigIssue {
  severity: 'error' | 'warning';
  code: string;
  path: string;
  message: string;
}

export interface ChangeOperation {
  op: 'create' | 'update' | 'delete';
  type: 'settings' | 'table' | 'field' | 'index' | 'relationship' | 'choiceSet' | 'view' | 'flow';
  target?: string;
  value?: Record<string, unknown>;
}

export interface RevisionPreview {
  draft: RevisionInfo;
  published: RevisionInfo | null;
  changes: ConfigChange[];
  issues: ConfigIssue[];
  canPublish: boolean;
  hasDestructiveChanges: boolean;
}

export interface PublishResult {
  published: boolean;
  revision: RevisionInfo | null;
  issues: ConfigIssue[];
}

export type RecordRow = Record<string, unknown> & { id: string; version: number; created_at: string; updated_at: string };

export interface RecordPage {
  items: RecordRow[];
  total: number;
  /** More than `total` match: the server stopped counting there. */
  totalCapped?: boolean;
  page: number;
  pageSize: number;
}

export interface RecordQuery {
  filter?: unknown;
  sort?: { field: string; direction: 'asc' | 'desc' }[];
  search?: string;
  expand?: string[];
  page?: number;
  pageSize?: number;
}

// ---------------------------------------------------------------------------------------------
// Queries. Every key is rooted at `plugin:{slug}`: what the console's assistant invalidates
// after it changes this instance, so a screen shows an agent's work as it happens.
// ---------------------------------------------------------------------------------------------

export const rootKey = (slug: string) => `plugin:${slug}`;

export function useAppState(slug: string) {
  const api = usePluginApi();
  return useQuery({
    queryKey: [rootKey(slug), 'state'],
    queryFn: () => api.get<AppState>(instancePath(slug, '/_model')),
  });
}

/** What a form would save was changed by somebody else since it was opened. */
class StaleFormError extends Error {}

const EMPTY: AppConfig = { schemaVersion: 1, settings: {}, tables: [], relationships: [], choiceSets: [], views: [], flows: [] };

/** The configuration a hash stands for: that never changes, so it is read once. */
function documentQuery(api: ReturnType<typeof usePluginApi>, slug: string, state: AppState | undefined) {
  const which = state?.draft ? 'draft' : state?.published ? 'published' : null;
  return queryOptions({
    queryKey: [rootKey(slug), 'document', which, state?.hash],
    queryFn: async () =>
      which ? api.get<RevisionDocument>(instancePath(slug, `/_model/${which}`)) : null,
  });
}

/** What the editor shows and changes: the draft when one is open, else the live configuration. */
export function useWorkingConfig(slug: string, state: AppState | undefined) {
  const api = usePluginApi();
  return useQuery({
    ...documentQuery(api, slug, state),
    enabled: state !== undefined,
    // The next one replaces it when it is there: a blank screen in between would lose the reader's place.
    placeholderData: keepPreviousData,
  });
}

/** Everything of an app's but its configurations, which their hash identifies. */
const refresh = (qc: ReturnType<typeof useQueryClient>, slug: string) =>
  qc.invalidateQueries({ predicate: ({ queryKey: [root, kind, which] }) => root === rootKey(slug) && (kind !== 'document' || which === 'published-only') });

export interface AppliedChanges {
  draft: RevisionInfo;
  changes: ConfigChange[];
  issues: ConfigIssue[];
  /** The configuration they were made to. */
  before: AppConfig;
}

/**
 * Applies a change set against the hash the screen last read. A conflict means someone — a
 * colleague, the assistant — changed the draft meanwhile: the screen says so and reloads rather
 * than overwriting their work. Changes made quickly after one another wait for each other, so
 * nobody conflicts with themselves.
 */
export function useApplyChanges(slug: string) {
  const api = usePluginApi();
  const qc = useQueryClient();
  const { t } = usePluginT();
  const stateKey = [rootKey(slug), 'state'];
  return useMutation({
    scope: { id: `${rootKey(slug)}:changes` },
    // `basis`: the configuration the operations were decided on, when that was not just now.
    mutationFn: async (input: { operations: ChangeOperation[]; description?: string; basis?: AppConfig }): Promise<AppliedChanges> => {
      const state = qc.getQueryData<AppState>(stateKey) ?? (await api.get<AppState>(instancePath(slug, '/_model')));
      const before = await qc.ensureQueryData(documentQuery(api, slug, state));
      // Against the very version the hash below names, so nothing slips in between.
      if (input.basis && !stillAs(input.basis, before?.config ?? EMPTY, input.operations)) throw new StaleFormError();
      const result = await api.post<Omit<AppliedChanges, 'before'>>(
        instancePath(slug, '/_model/draft/changes'),
        { expectedHash: state.hash, operations: input.operations, description: input.description },
      );
      const next: AppState = { ...state, draft: result.draft, hash: result.draft.hash };
      // Read before the screen is pointed at it, so it goes from one configuration to the next.
      await qc.fetchQuery({ ...documentQuery(api, slug, next), staleTime: 0 }).catch(() => undefined);
      qc.setQueryData(stateKey, next);
      return { ...result, before: before?.config ?? EMPTY };
    },
    onSuccess: (result) => {
      const errors = result.issues.filter((i) => i.severity === 'error').length;
      if (errors > 0) toast.warning(t('config.savedWithIssues', { count: errors }));
    },
    onError: (error) => {
      if (error instanceof StaleFormError) {
        toast.error(t('config.stale'));
      } else if ((error as { status?: number }).status === 409) {
        toast.error(t('config.conflict'));
      } else {
        toastApiError(error, t);
      }
    },
    onSettled: (_, error) => {
      const done = refresh(qc, slug);
      // After a conflict the next change waits for what is there now.
      return error ? done : undefined;
    },
  });
}

/** The console-wide hint that some app's configuration changed (it does not say which). */
const MODEL_CHANGED = 'plugin:dynamic-apps:model';

/** Shows a colleague's change to this app's configuration or its diagram as it happens. */
export function useModelChanges(slug: string) {
  const api = usePluginApi();
  const qc = useQueryClient();
  // Its key is the hint, so the hint fetches it; what it finds decides what else is out of date.
  const { data: latest } = useQuery({
    queryKey: [MODEL_CHANGED, slug],
    queryFn: () => api.get<AppState>(instancePath(slug, '/_model')),
    initialData: null,
    staleTime: Infinity,
  });
  useEffect(() => {
    if (!latest) return;
    const shown = qc.getQueryData<AppState>([rootKey(slug), 'state']);
    if (shown?.hash === latest.hash && shown.published?.id === latest.published?.id && shown.draft?.id === latest.draft?.id) {
      void qc.invalidateQueries({ queryKey: [rootKey(slug), 'layout'] });
    } else {
      void refresh(qc, slug);
    }
  }, [latest, qc, slug]);
}

export function useLayout(slug: string) {
  const api = usePluginApi();
  return useQuery({
    queryKey: [rootKey(slug), 'layout'],
    queryFn: async () => (await api.get<{ positions: Positions }>(instancePath(slug, '/_model/layout'))).positions,
  });
}

/** Moves tables on the diagram, for everyone; the ones not named stay. Seen at once, taken back if it is refused. */
export function useMoveTables(slug: string) {
  const api = usePluginApi();
  const qc = useQueryClient();
  const { t } = usePluginT();
  const key = [rootKey(slug), 'layout'];
  return useMutation({
    scope: { id: `${rootKey(slug)}:layout` },
    mutationFn: (positions: Positions) => api.put(instancePath(slug, '/_model/layout'), { positions }),
    onMutate: async (positions) => {
      await qc.cancelQueries({ queryKey: key });
      qc.setQueryData<Positions>(key, (now) => ({ ...now, ...positions }));
    },
    onError: (error) => {
      toastApiError(error, t);
      return qc.invalidateQueries({ queryKey: key });
    },
  });
}

/** A one-call action on the configuration (validate, publish, discard, rollback) that refreshes the screen. */
export function useModelAction<TInput, TResult>(slug: string, run: (input: TInput) => Promise<TResult>) {
  const qc = useQueryClient();
  const { t } = usePluginT();
  return useMutation({
    mutationFn: run,
    onError: (error) => {
      const status = (error as { status?: number }).status;
      if (status === 409) toast.error(t('config.conflict'));
      else if (status !== 422) toastApiError(error, t);
    },
    onSettled: () => qc.invalidateQueries({ queryKey: [rootKey(slug)] }),
  });
}

/** A publish or rollback the server refused (422): its result, with the issues that say why. */
export function refusedOf(error: unknown): PublishResult | null {
  const { status, detail } = error as { status?: number; detail?: unknown };
  return status === 422 && detail && Array.isArray((detail as PublishResult).issues) ? (detail as PublishResult) : null;
}

export function usePreview(slug: string, enabled: boolean) {
  const api = usePluginApi();
  return useQuery({
    queryKey: [rootKey(slug), 'preview'],
    queryFn: () => api.get<RevisionPreview>(instancePath(slug, '/_model/draft/preview')),
    enabled,
  });
}

export function useRevisions(slug: string) {
  const api = usePluginApi();
  return useQuery({
    queryKey: [rootKey(slug), 'revisions'],
    queryFn: () => api.get<{ items: RevisionInfo[]; total: number }>(instancePath(slug, '/_model/revisions?pageSize=100')),
  });
}

export function useRevisionChanges(slug: string, number: number | null) {
  const api = usePluginApi();
  return useQuery({
    queryKey: [rootKey(slug), 'revision', number, 'changes'],
    queryFn: () => api.get<ConfigChange[]>(instancePath(slug, `/_model/revisions/${number}/changes`)),
    enabled: number !== null,
  });
}

export function usePublicModel(slug: string, enabled: boolean) {
  const api = usePluginApi();
  return useQuery({
    queryKey: [rootKey(slug), 'public'],
    queryFn: () => api.get<{ revision: number; tables: { apiName: string; access: PublicAccess & { rowRules?: boolean }; fields: { apiName: string; type: string }[] }[] }>(
      instancePath(slug, '/_model/public')),
    enabled,
    retry: false,
  });
}

/**
 * Opens the assistant with a question ready to send — when it can act on this app: inside the
 * console, with the app's AI tools on. Otherwise null, and the screen's own Ask AI offers to
 * turn the tools on.
 */
export function useAskAssistant(): ((prompt: string) => void) | null {
  const open = useOpenAssistant();
  const { instance } = usePluginScreen();
  return open && instance?.aiToolsEnabled !== false ? (prompt: string) => open(prompt) : null;
}

export interface ImportResult {
  rows: number;
  created: number;
  dryRun: boolean;
  errors: { row: number; field: string; message: string }[];
  errorCount: number;
}

export function useRecords(slug: string, table: string | null, query: RecordQuery) {
  const api = usePluginApi();
  return useQuery({
    queryKey: [rootKey(slug), 'records', table, query],
    queryFn: () => api.post<RecordPage>(instancePath(slug, `/_records/${table}/query`), query),
    enabled: table !== null,
    placeholderData: (previous) => previous,
  });
}

/** Published model: what the data plane serves now. Needs model-read. */
export function usePublished(slug: string) {
  return usePublishedFrom(slug, '/_model/published');
}

/**
 * The published model as the records screen needs it, for anyone who may read records (data-read)
 * — without flows, which are configuration. A member who may read the data but not the
 * configuration would otherwise reach a records screen that cannot draw.
 */
export function useRecordsModel(slug: string) {
  return usePublishedFrom(slug, '/_model/records');
}

function usePublishedFrom(slug: string, path: '/_model/published' | '/_model/records') {
  const api = usePluginApi();
  return useQuery({
    queryKey: [rootKey(slug), 'document', 'published-only', path],
    queryFn: async () => {
      try {
        return await api.get<RevisionDocument>(instancePath(slug, path));
      } catch (error) {
        if ((error as { status?: number }).status === 404) return null;
        throw error;
      }
    },
  });
}

// ---------------------------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------------------------

/** `Deal amount` → `deal_amount`: a valid api name proposed from a display name. */
export function apiNameOf(label: string): string {
  const name = label
    .normalize('NFKD')
    .replace(/[̀-ͯ]/g, '')
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '_')
    .replace(/^_+|_+$/g, '')
    .slice(0, 63);
  return /^[a-z]/.test(name) ? name : name ? `f_${name}`.slice(0, 63) : '';
}

export const API_NAME = /^[a-z][a-z0-9_]{0,62}$/;

export interface ValidationResultLike {
  revision: RevisionInfo;
  issues: ConfigIssue[];
  valid: boolean;
}
