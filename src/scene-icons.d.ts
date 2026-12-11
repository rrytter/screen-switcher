// Types for the Stream Deck plugin (TypeScript); the app uses scene-icons.js directly.
/** color: a COLORS key or a custom "#rrggbb"; color2: custom bottom of the gradient; fg: icon and text color. */
export type Look = { glyph: string; color: string; color2?: string; fg?: string };
export const GLYPHS: Record<string, string>;
export const GLYPH_NAMES: Record<string, string>;
export const COLORS: Record<string, [string, string]>;
export const COLOR_NAMES: Record<string, string>;
export const DEFAULT_COLOR: Record<string, string>;
export const EXTRA_SWATCHES: string[];
export function isHexColor(color: unknown): boolean;
export function gradientOf(color: string): [string, string];
export function guessGlyph(name: string): string;
export function lookOf(
	scene: { name?: string; icon?: string; color?: string; color2?: string; fg?: string } | null | undefined,
	over?: { icon?: string; color?: string },
): Look;
export function tileSvg(look: Look, opts?: { label?: string; dim?: boolean; size?: number }): string;
