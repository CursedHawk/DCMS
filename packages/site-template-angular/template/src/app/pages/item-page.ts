import { Component, computed, input, resource } from '@angular/core';
import { RouterLink } from '@angular/router';
import { ApiError } from '../../api';
import { api } from '../../lib/api';
import { bodyOf, collectionPath, dateOf, findCollection, formatDate, imageOf, otherFields, summaryOf, titleOf } from '../../lib/content';
import { RichText } from '../components/rich-text';
import { ErrorMessage, Loading } from '../components/status';
import { NotFoundPage } from './not-found-page';

@Component({
  selector: 'app-item-page',
  imports: [ErrorMessage, Loading, NotFoundPage, RichText, RouterLink],
  templateUrl: './item-page.html',
})
export class ItemPage {
  readonly instance = input.required<string>();
  readonly contentType = input.required<string>();
  readonly slug = input.required<string>();

  protected readonly collection = computed(() => findCollection(this.instance(), this.contentType()));
  protected readonly item = resource({
    params: () => {
      const collection = this.collection();
      return collection && { collection, slug: this.slug() };
    },
    loader: ({ params: { collection, slug } }) => api.content(collection.instance, collection.contentType).get(slug),
  });
  /** A slug nobody published is a missing page, not a failure worth retrying. */
  protected readonly missing = computed(() => {
    const error = this.item.error();
    return !this.collection() || (error instanceof ApiError && error.status === 404);
  });
  protected readonly view = computed(() => {
    const collection = this.collection();
    if (!collection || !this.item.hasValue()) return undefined;
    const item = this.item.value();
    const date = dateOf(collection, item);
    return {
      collection,
      path: collectionPath(collection),
      title: titleOf(collection, item),
      summary: summaryOf(collection, item),
      image: imageOf(collection, item, 1280),
      body: bodyOf(collection, item),
      date: date && { iso: date.toISOString(), text: formatDate(date) },
      rest: otherFields(collection, item),
    };
  });
}
