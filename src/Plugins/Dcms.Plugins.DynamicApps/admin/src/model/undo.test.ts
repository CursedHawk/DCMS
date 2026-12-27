import { describe, expect, it } from 'vitest';
import type { AppConfig, ChangeOperation, ConfigChange } from '../api';
import fixture from './undo.fixture.json';
import { inverseOf, untouched } from './undo';

const before = fixture.before as unknown as AppConfig;
const cases = fixture.cases as unknown as { name: string; operations: ChangeOperation[]; changes: ConfigChange[]; inverse: ChangeOperation[] }[];
const example = (name: string) => cases.find((c) => c.name.startsWith(name))!;

describe('undo', () => {
  // That these change sets do bring the configuration back is the server's to say: ConfigurationModelTests.
  it.each(cases)('takes back $name', ({ changes, inverse }) => {
    expect(inverseOf(before, changes)).toEqual(inverse);
  });

  it('gives up on what cannot be made again', () => {
    expect(inverseOf(before, [{ op: 'delete', resourceType: 'flow', resourceId: 'x', path: 'x' } as ConfigChange])).toBeNull();
  });
});

describe('what somebody else has worked on since', () => {
  const { changes } = example('a renamed table');
  const mine = structuredClone(before);
  const people = mine.tables.find((t) => t.apiName === 'contacts')!;
  const { fieldOrder: _, ...after } = changes.find((c) => c.resourceType === 'table')!.after as Record<string, unknown>;
  Object.assign(people, after);
  delete people.description;

  it('is not there when nobody has', () => {
    expect(untouched(mine, changes)).toBe(true);
  });

  it('is noticed in the same item', () => {
    const theirs = structuredClone(mine);
    theirs.tables.find((t) => t.id === people.id)!.displayName = 'Somebody';
    expect(untouched(theirs, changes)).toBe(false);
  });

  it('is not minded elsewhere', () => {
    const theirs = structuredClone(mine);
    theirs.tables.find((t) => t.id !== people.id)!.displayName = 'Other';
    expect(untouched(theirs, changes)).toBe(true);
  });

  it('keeps a table I made once it holds something of theirs', () => {
    const made = example('a new table').changes;
    const node = (type: string) => made.filter((c) => c.resourceType === type).map((c) => c.after as never);
    const { fieldOrder: __, ...table } = made.find((c) => c.resourceType === 'table')!.after as Record<string, unknown>;
    const now: AppConfig = {
      ...before,
      tables: [...before.tables, { ...table, fields: node('field'), indexes: node('index') } as never],
      relationships: [...before.relationships, ...node('relationship')],
      views: [...before.views, ...node('view')],
    };
    expect(untouched(now, made)).toBe(true);
    now.tables.at(-1)!.fields.push({ id: 'theirs' } as never);
    expect(untouched(now, made)).toBe(false);
  });
});
