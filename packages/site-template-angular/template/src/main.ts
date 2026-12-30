import { bootstrapApplication } from '@angular/platform-browser';
import { App } from './app/app';
import { appConfig } from './app/app.config';
import { config } from './config';
import { installAnalytics } from './dcms';

// Anonymous analytics, gated on consent: nothing is stored or sent until the visitor accepts,
// and the banner only appears when this tenant records anything. Installed before the app starts
// so the first client-side navigation is seen.
installAnalytics({ apiBaseUrl: config.apiBaseUrl });

bootstrapApplication(App, appConfig).catch((error: unknown) => console.error(error));
