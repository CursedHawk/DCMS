import { Component } from '@angular/core';
import { RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { collections } from '../api';
import { CookieConsent } from '../dcms';
import { collectionPath } from '../lib/content';
import { site } from '../site';

/** The frame around every page: header with navigation, the page, and the footer. */
@Component({
  selector: 'app-root',
  imports: [CookieConsent, RouterLink, RouterLinkActive, RouterOutlet],
  templateUrl: './app.html',
  styleUrl: './app.css',
})
export class App {
  protected readonly site = site;
  protected readonly year = new Date().getFullYear();
  protected readonly menu = collections.map((c) => ({ label: c.label, path: collectionPath(c) }));
}
