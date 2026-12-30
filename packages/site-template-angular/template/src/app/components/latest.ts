import { Component, computed, input, resource } from '@angular/core';
import { RouterLink } from '@angular/router';
import type { CollectionInfo } from '../../api';
import { api } from '../../lib/api';
import { collectionPath } from '../../lib/content';
import { ItemCard } from './item-card';
import { ErrorMessage, Loading } from './status';

/** The newest items of one collection. */
@Component({
  selector: 'app-latest',
  imports: [ErrorMessage, ItemCard, Loading, RouterLink],
  templateUrl: './latest.html',
})
export class Latest {
  readonly collection = input.required<CollectionInfo>();

  protected readonly path = computed(() => collectionPath(this.collection()));
  protected readonly headingId = computed(() => `latest-${this.collection().instance}-${this.collection().contentType}`);
  protected readonly items = resource({
    params: () => this.collection(),
    loader: ({ params: c }) => api.content(c.instance, c.contentType).list({ pageSize: 3 }),
  });
}
