import { AutoScroller } from '@dnd-kit/dom';

/**
 * Scrolls while something is dragged along the edge of what scrolls, and only there. The default
 * starts a fifth of the way in: in a dialog, a picture picked up near the bottom had the whole form
 * slide away from under it before it got to its neighbour.
 */
export const edgeScroll = AutoScroller.configure({ threshold: 0.06 });
