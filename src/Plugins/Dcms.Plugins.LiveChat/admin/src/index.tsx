import { definePluginAdmin, SchemaSettings } from '@dcms/plugin-ui';
import { ConsoleScreen } from './ConsoleScreen';
import en from './locales.en.json';
import cs from './locales.cs.json';

/** The Live Chat plugin's admin UI: the support console. */
export default definePluginAdmin({
  screens: { settings: SchemaSettings, console: ConsoleScreen },
  locales: { en, cs },
});
