import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';

@Component({
  selector: 'app-not-found-page',
  imports: [RouterLink],
  template: `
    <section class="page-header">
      <h1>Page not found</h1>
      <p class="lead">The page may have moved, or it was never published.</p>
      <p><a class="button" routerLink="/">Go to the home page</a></p>
    </section>
  `,
})
export class NotFoundPage {}
