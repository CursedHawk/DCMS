import { useState } from 'react';
import { arrayMove } from './arrayMove';

let made = 0;

/**
 * Ids for the rows of a list whose items have none (a rule, a guest typed in by name). An index
 * will not do in a `SortableList`: the row would keep its key and lose its content. Call `move` and
 * `remove` together with the change to the list; rows added at the end get theirs by themselves.
 */
export function useRowIds(count: number) {
  const [kept, setIds] = useState<string[]>([]);
  let ids = kept;
  if (kept.length !== count) {
    ids = [...kept.slice(0, count), ...Array.from({ length: Math.max(0, count - kept.length) }, () => `row-${++made}`)];
    setIds(ids);
  }
  return {
    ids,
    move: (from: number, to: number) => setIds(arrayMove(ids, from, to)),
    remove: (index: number) => setIds(ids.filter((_, i) => i !== index)),
  };
}
