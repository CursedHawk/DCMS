import { useViewportStore } from '@xyflow/react';

/** Zoomed out so far that a field's name is a grey line: only what a table is called is worth drawing. */
export const useFar = () => useViewportStore((s) => s.transform[2] < 0.4);
