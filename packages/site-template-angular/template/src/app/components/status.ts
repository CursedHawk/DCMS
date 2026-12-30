import { Component, input, output } from '@angular/core';

/** The states every page that loads something has to draw. */

@Component({
  selector: 'app-loading',
  template: `<p class="status" role="status">{{ label() }}</p>`,
})
export class Loading {
  readonly label = input('Loading…');
}

@Component({
  selector: 'app-error-message',
  template: `
    <div class="status status--error" role="alert">
      <p>This could not be loaded. {{ error()?.message }}</p>
      <button type="button" class="button" (click)="retry.emit()">Try again</button>
    </div>
  `,
})
export class ErrorMessage {
  readonly error = input<Error>();
  readonly retry = output<void>();
}
