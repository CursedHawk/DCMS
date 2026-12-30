import { Component, computed, input, resource } from '@angular/core';
import { RouterLink } from '@angular/router';
import { api } from '../../lib/api';
import { findCollection } from '../../lib/content';
import { ItemCard } from '../components/item-card';
import { ErrorMessage, Loading } from '../components/status';
import { NotFoundPage } from './not-found-page';

const PAGE_SIZE = 12;

/** One collection, a page at a time. The inputs are the route's and the query's parameters. */
@Component({
  selector: 'app-collection-page',
  imports: [ErrorMessage, ItemCard, Loading, NotFoundPage, RouterLink],
  templateUrl: './collection-page.html',
})
export class CollectionPage {
  readonly instance = input.required<string>();
  readonly contentType = input.required<string>();
  readonly page = input<string>();
  readonly tag = input<string>();

  protected readonly collection = computed(() => findCollection(this.instance(), this.contentType()));
  protected readonly number = computed(() => Math.max(1, Number(this.page()) || 1));
  protected readonly result = resource({
    // Undefined asks nothing: the page says "not found" instead.
    params: () => {
      const collection = this.collection();
      return collection && { collection, page: this.number(), tag: this.tag() };
    },
    loader: ({ params: { collection, page, tag } }) =>
      api.content(collection.instance, collection.contentType).list({ page, pageSize: PAGE_SIZE, tag }),
  });
  protected readonly pages = computed(() =>
    this.result.hasValue() ? Math.max(1, Math.ceil(this.result.value().totalCount / PAGE_SIZE)) : 1,
  );
}
