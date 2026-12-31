import { Component, computed, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import type { CollectionInfo } from '../../api';
import { dateOf, formatDate, imageOf, itemPath, summaryOf, titleOf, type Item } from '../../lib/content';

@Component({
  selector: 'app-item-card',
  imports: [RouterLink],
  templateUrl: './item-card.html',
  // The card fills its place in the grid, so that the cards of a row are of one height.
  styles: ':host { display: grid; }',
})
export class ItemCard {
  readonly collection = input.required<CollectionInfo>();
  readonly item = input.required<Item>();

  protected readonly path = computed(() => itemPath(this.collection(), this.item()));
  protected readonly title = computed(() => titleOf(this.collection(), this.item()));
  protected readonly image = computed(() => imageOf(this.collection(), this.item()));
  protected readonly summary = computed(() => summaryOf(this.collection(), this.item()));
  protected readonly date = computed(() => dateOf(this.collection(), this.item()));
  protected readonly formatDate = formatDate;
}
