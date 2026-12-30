import { Component, computed, input } from '@angular/core';

/**
 * Long-form text in the format its content type declares.
 *
 * Rich text is HTML written by the tenant's own editors in DCMS; Angular removes scripts from it.
 * Markdown and plain text are shown as paragraphs; add a Markdown renderer to package.json if the
 * site needs headings and lists from Markdown fields.
 */
@Component({
  selector: 'app-rich-text',
  template: `
    @if (format() === 'richtext') {
      <div class="prose" [innerHTML]="value()"></div>
    } @else {
      <div class="prose">
        @for (paragraph of paragraphs(); track $index) {
          <p>{{ paragraph }}</p>
        }
      </div>
    }
  `,
})
export class RichText {
  readonly value = input.required<string>();
  readonly format = input<'richtext' | 'markdown' | 'text'>();
  protected readonly paragraphs = computed(() => this.value().split(/\n{2,}/));
}
