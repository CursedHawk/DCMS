import { definePluginAdmin, SchemaSettings } from '@dcms/plugin-ui';

/** The Chat plugin's admin UI (ADR 0038): the settings form; Channels and Moderation come with C4. */
export default definePluginAdmin({
  screens: { settings: SchemaSettings },
});
