import { definePluginAdmin, SchemaSettings } from '@dcms/plugin-ui';
import { ChannelsScreen } from './ChannelsScreen';
import { ModerationScreen } from './ModerationScreen';
import en from './locales.en.json';
import cs from './locales.cs.json';

/** The Chat plugin's admin UI (ADR 0038): settings, channels and moderation. */
export default definePluginAdmin({
  screens: { settings: SchemaSettings, channels: ChannelsScreen, moderation: ModerationScreen },
  locales: { en, cs },
});
