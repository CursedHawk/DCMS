// @vitest-environment jsdom
import { act } from 'react';
import { createRoot, type Root } from 'react-dom/client';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { DataClientContext, DataError, type DataClient } from './data';
import { DataTable } from './dataTable';

(globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;

const model = {
  tables: [
    {
      apiName: 'deals',
      displayName: 'Deal',
      pluralName: 'Deals',
      primaryField: 'name',
      fields: [
        { apiName: 'name', displayName: 'Name', type: 'text' },
        { apiName: 'amount', displayName: 'Amount', type: 'decimal' },
        { apiName: 'stage', displayName: 'Stage', type: 'choice', options: ['Lead', 'Won'] },
        { apiName: 'company', displayName: 'Company', type: 'lookup', target: 'companies' },
      ],
    },
    { apiName: 'companies', displayName: 'Company', primaryField: 'title', fields: [{ apiName: 'title', displayName: 'Title', type: 'text' }] },
  ],
};

const bigDeals = { id: 'system:1', name: 'Big deals', system: true, mine: false, definition: { columns: ['name', 'amount'], sort: [{ field: 'amount', direction: 'desc' }] } };

function fakeClient(signedIn: boolean) {
  const posts: { path: string; body: Record<string, unknown> }[] = [];
  const sent: { method: string; path: string; body: unknown }[] = [];
  let mine: unknown[] = [];
  const client: DataClient = {
    async get(path) {
      if (path === '/api/crm/_model') return model;
      if (path === '/api/crm/views/deals') return { signedIn, views: [bigDeals, ...mine], defaultView: 'system:1' };
      throw new Error(`404 ${path}`);
    },
    async post(path, body) {
      posts.push({ path, body: body as Record<string, unknown> });
      return { items: [{ id: 'a', name: 'Acme renewal', amount: 1200, company: { id: 'c', title: 'Acme' } }], total: 1 };
    },
    async send(method, path, body) {
      sent.push({ method, path, body });
      if (method === 'POST') {
        const view = { id: 'v1', name: (body as { name: string }).name, system: false, mine: true, definition: (body as { definition: unknown }).definition };
        mine = [view];
        return view;
      }
      return undefined;
    },
  };
  return { client, posts, sent };
}

// Unmounted after each test: a root left mounted keeps rendering after the file ends, and on a busy
// CI runner that work lands after jsdom is torn down ("window is not defined", an unhandled error).
const roots: Root[] = [];
afterEach(async () => {
  await act(async () => roots.splice(0).forEach((r) => r.unmount()));
  document.body.replaceChildren();
});

async function render(data: DataClient, props: Record<string, unknown> = {}): Promise<HTMLElement> {
  const el = document.createElement('div');
  document.body.append(el);
  const root = createRoot(el);
  roots.push(root);
  await act(async () => {
    root.render(
      <DataClientContext.Provider value={data}>
        <DataTable nodeId="t" props={{ instance: 'crm', table: 'deals', columns: 'name,amount,company', ...props }} slot={() => null} />
      </DataClientContext.Provider>,
    );
  });
  await settle();
  return el;
}

async function settle() {
  await act(async () => {
    await new Promise((r) => setTimeout(r, 0));
  });
}

function click(el: Element | null | undefined) {
  if (!el) throw new Error('nothing to click');
  act(() => (el as HTMLElement).click());
}

function button(root: HTMLElement, text: string) {
  return Array.from(root.querySelectorAll('button')).find((b) => b.textContent?.trim().startsWith(text));
}

describe('data table', () => {
  it('opens with the default view and asks the server for its sort and columns', async () => {
    const { client, posts } = fakeClient(false);
    const root = await render(client);
    const last = posts.at(-1)!;
    expect(last.path).toBe('/api/crm/data/deals/query');
    expect(last.body.sort).toEqual([{ field: 'amount', direction: 'desc' }]);
    expect(last.body.select).toEqual(['name', 'amount']);
    expect(root.querySelector('tbody')?.textContent).toContain('Acme renewal');
  });

  it('sorts by a header on the server, and shows a lookup by the record it points at', async () => {
    const { client, posts } = fakeClient(false);
    const root = await render(client, { views: false });
    expect(root.querySelector('tbody')?.textContent).toContain('Acme');
    expect(posts.at(-1)!.body.expand).toEqual(['company']);
    expect(root.querySelector('th:nth-child(3) button')).toBeNull();

    click(root.querySelector('th button'));
    await settle();
    expect(posts.at(-1)!.body.sort).toEqual([{ field: 'name', direction: 'asc' }]);
    click(root.querySelector('th button'));
    await settle();
    expect(posts.at(-1)!.body.sort).toEqual([{ field: 'name', direction: 'desc' }]);
    expect(root.querySelector('th')?.getAttribute('aria-sort')).toBe('descending');
  });

  it('offers saving only to a signed-in user, and saves what is shown', async () => {
    const anonymous = await render(fakeClient(false).client);
    expect(button(anonymous, 'Save as')).toBeUndefined();

    const { client, sent } = fakeClient(true);
    const root = await render(client);
    click(button(root, 'Save as'));
    const input = root.querySelector<HTMLInputElement>('.dcms-data-table-panel input')!;
    act(() => {
      const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!;
      setter.call(input, 'My big ones');
      input.dispatchEvent(new Event('input', { bubbles: true }));
    });
    await act(async () => {
      root.querySelector('form')!.dispatchEvent(new Event('submit', { bubbles: true, cancelable: true }));
    });
    await settle();
    expect(sent[0]).toEqual({
      method: 'POST',
      path: '/api/crm/views/deals',
      body: { name: 'My big ones', definition: { columns: ['name', 'amount'], sort: [{ field: 'amount', direction: 'desc' }] } },
    });
    expect(root.querySelector('select')?.value).toBe('v1');
    expect(button(root, 'Share')).toBeDefined();

    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true);
    click(button(root, 'Delete'));
    await settle();
    expect(confirm).toHaveBeenCalledWith('Delete the view “My big ones”?');
    expect(sent[1]).toEqual({ method: 'DELETE', path: '/api/crm/views/deals/v1', body: undefined });
    confirm.mockRestore();
  });

  it('compares a text field with the current user, and sends the token for the server to fill', async () => {
    const { client, posts } = fakeClient(true);
    const root = await render(client, { views: false });
    click(button(root, 'Filter'));
    click(button(root, '+ Condition'));
    const source = root.querySelector<HTMLSelectElement>('select[aria-label="Compare with"]')!;
    expect(Array.from(source.options).map((o) => o.textContent)).toEqual(['a value', 'my email', 'my user ID']);
    act(() => {
      source.value = 'email';
      source.dispatchEvent(new Event('change', { bubbles: true }));
    });
    await settle();
    expect(posts.at(-1)!.body.filter).toEqual({ and: [{ field: 'name', op: 'contains', value: { $user: 'email' } }] });
    expect(root.querySelector('input[aria-label="Value"]')).toBeNull();
  });

  describe('as a board', () => {
    const boardModel = {
      tables: [{ ...model.tables[0]!, fields: model.tables[0]!.fields.map((f) => (f.apiName === 'stage'
        ? { ...f, options: ['lead', 'won'], choices: [{ value: 'lead', label: 'New lead', color: '#888888' }, { value: 'won', label: 'Won' }] }
        : f)) }, model.tables[1]!],
    };
    /** Answers each column's own query from `rows`, and keeps a move like the server would. */
    function boardClient(mayUpdate: boolean, refuse = false) {
      const { posts, sent } = fakeClient(true);
      const rows: Record<string, unknown>[] = [
        { id: 'a', version: 3, name: 'Acme renewal', amount: 1200, stage: 'lead' },
        { id: 'b', version: 1, name: 'Old one', amount: 5, stage: null },
      ];
      return {
        posts,
        sent,
        client: {
          async get(path: string) {
            return path === '/api/crm/_model' ? boardModel : { signedIn: true, mayUpdate, views: [bigDeals], defaultView: 'system:1' };
          },
          async post(path: string, body: unknown) {
            posts.push({ path, body: body as Record<string, unknown> });
            const filter = (body as { filter: { op: string; value: unknown } }).filter;
            const items = rows.filter((r) => (filter.op === 'eq' ? r.stage === filter.value : r.stage === null));
            return { items, total: items.length };
          },
          async send(method: string, path: string, body?: unknown) {
            sent.push({ method, path, body });
            if (refuse) throw new DataError(403, path, { error: 'Out of your reach.' });
            Object.assign(rows.find((r) => path.endsWith(`/${String(r.id)}`))!, body);
            return undefined;
          },
        } satisfies DataClient,
      };
    }
    const props = { board: 'stage', columns: 'name,amount' };
    const column = (root: HTMLElement, label: string) => root.querySelector(`section[aria-label="${label}"]`)!;

    it('has a column per option by its label, and moves a card with its version', async () => {
      const { client, posts, sent } = boardClient(true);
      const root = await render(client, props);
      // The table's default view is no board; a data board opens as one all the same.
      expect(posts.map((p) => p.body.filter)).toEqual([
        { field: 'stage', op: 'eq', value: 'lead' },
        { field: 'stage', op: 'eq', value: 'won' },
        { field: 'stage', op: 'nin', value: ['lead', 'won'] },
      ]);
      expect(column(root, 'New lead').textContent).toContain('Acme renewal');
      expect(column(root, 'No value').textContent).toContain('Old one');

      const card = column(root, 'New lead').querySelector('li')!;
      const drag = (type: string) => Object.assign(new Event(type, { bubbles: true, cancelable: true }), { dataTransfer: {} });
      act(() => void card.dispatchEvent(drag('dragstart')));
      act(() => void column(root, 'Won').dispatchEvent(drag('dragover')));
      await act(async () => void column(root, 'Won').dispatchEvent(drag('drop')));
      await settle();
      expect(sent).toEqual([{ method: 'PATCH', path: '/api/crm/data/deals/a', body: { stage: 'won', version: 3 } }]);
      expect(column(root, 'Won').textContent).toContain('Acme renewal');
      expect(column(root, 'New lead').textContent).not.toContain('Acme renewal');

      // The same without dragging.
      const select = column(root, 'No value').querySelector<HTMLSelectElement>('select[aria-label="Move Old one to"]')!;
      await act(async () => {
        select.value = 'lead';
        select.dispatchEvent(new Event('change', { bubbles: true }));
      });
      await settle();
      expect(sent[1]).toEqual({ method: 'PATCH', path: '/api/crm/data/deals/b', body: { stage: 'lead', version: 1 } });
      expect(column(root, 'New lead').textContent).toContain('Old one');
    });

    it('puts a refused card back and says why', async () => {
      const alert = vi.spyOn(window, 'alert').mockImplementation(() => undefined);
      const root = await render(boardClient(true, true).client, props);
      const select = column(root, 'New lead').querySelector('select')!;
      await act(async () => {
        select.value = 'won';
        select.dispatchEvent(new Event('change', { bubbles: true }));
      });
      await settle();
      expect(alert).toHaveBeenCalledWith('Out of your reach.');
      expect(column(root, 'New lead').textContent).toContain('Acme renewal');
      alert.mockRestore();
    });

    it('only shows the cards to a visitor who may change none', async () => {
      const root = await render(boardClient(false).client, props);
      const card = column(root, 'New lead').querySelector('li')!;
      expect(card.getAttribute('draggable')).toBe('false');
      expect(card.querySelector('select')).toBeNull();
    });
  });

  it('shows nothing on the site until it is set up', async () => {
    const root = await render(fakeClient(false).client, { instance: '', table: '' });
    expect(root.textContent).toBe('');
  });
});
