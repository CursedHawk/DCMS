import { useEffect } from 'react';
import { create } from 'zustand';

/**
 * What the web editors are busy with, shown in their bottom-right corner (ActivityBar). A step says
 * so where it is taken, so it shows whichever editor, view or agent asked for it.
 */

/** Each has its text under `ide.activity`. */
export type ActivityKind = 'editor' | 'branch' | 'generated' | 'types' | 'checking' | 'csharp' | 'packages' | 'package' | 'assemblies' | 'changing' | 'preview' | 'components';

interface Progress {
  /** How much is done: of `total`, or of nobody knows how much. */
  done?: number;
  total?: number;
  /** What is being worked on: a package's name. */
  item?: string;
}

export interface Activity extends Progress {
  id: number;
  kind: ActivityKind;
}

export interface Tracked {
  update(progress: Progress): void;
  /** May be called more than once. */
  done(): void;
}

// Most steps are over sooner, and a bar that only flashes says nothing.
const SHOW_AFTER_MS = 300;

export const useActivities = create<{ running: Activity[] }>(() => ({ running: [] }));

let last = 0;

export function startActivity(kind: ActivityKind, showAfterMs = SHOW_AFTER_MS): Tracked {
  const id = ++last;
  let activity: Activity = { id, kind };
  let shown = false;
  const show = () => {
    shown = true;
    useActivities.setState((s) => ({ running: [...s.running, activity] }));
  };
  const timer = showAfterMs > 0 ? setTimeout(show, showAfterMs) : show();
  return {
    update(progress) {
      activity = { ...activity, ...progress };
      if (shown) useActivities.setState((s) => ({ running: s.running.map((a) => (a.id === id ? activity : a)) }));
    },
    done() {
      if (timer !== undefined) clearTimeout(timer);
      if (shown) useActivities.setState((s) => ({ running: s.running.filter((a) => a.id !== id) }));
      shown = false;
    },
  };
}

/** Shows `kind` for as long as `active`. */
export function useActivity(kind: ActivityKind, active: boolean, showAfterMs?: number): void {
  useEffect(() => (active ? startActivity(kind, showAfterMs).done : undefined), [kind, active, showAfterMs]);
}

/** Shows `kind` until `work` settles. */
export function during<T>(kind: ActivityKind, work: Promise<T>): Promise<T> {
  return work.finally(startActivity(kind).done);
}
