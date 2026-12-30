import { defineConfig } from 'vitest/config';
import { angularInBrowser } from './vite-plugin-angular';

export default defineConfig({
  plugins: [angularInBrowser()],
  test: {
    environment: 'jsdom',
    // Otherwise Node loads them itself, before the plugin has adapted them.
    server: { deps: { inline: [/@angular\/(compiler-cli|language-service)/] } },
    setupFiles: ['./src/test/setup.ts'],
  },
});
