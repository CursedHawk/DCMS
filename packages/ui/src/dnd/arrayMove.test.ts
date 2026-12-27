import { expect, it } from 'vitest';
import { arrayMove } from './arrayMove';

const list = ['a', 'b', 'c', 'd'];

it('moves an item to the place it is dropped on, and leaves the list it was given alone', () => {
  expect(arrayMove(list, 0, 2)).toEqual(['b', 'c', 'a', 'd']);
  expect(arrayMove(list, 3, 0)).toEqual(['d', 'a', 'b', 'c']);
  expect(arrayMove(list, 1, 1)).toEqual(list);
  expect(list).toEqual(['a', 'b', 'c', 'd']);
});

it('keeps every item when a place does not exist', () => {
  expect(arrayMove(list, 0, 99)).toEqual(['b', 'c', 'd', 'a']);
  expect(arrayMove(list, 1, -5)).toEqual(['b', 'a', 'c', 'd']);
  expect(arrayMove(list, 9, 0)).toEqual(list);
});
