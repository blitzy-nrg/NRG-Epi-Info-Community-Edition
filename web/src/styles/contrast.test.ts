import tokensCss from './tokens.css?raw';
import { describe, expect, it } from 'vitest';

// SC-12 (b): the palette contrast of tokens.css, checked in both colour schemes.
// The colours are read only from tokens.css. This file holds no colour literal,
// because noHexLiterals.test.ts scans it like every other file under src/.

type Rgb = readonly [number, number, number];
type PaletteName = 'light' | 'dark';
type Palette = ReadonlyMap<string, string>;

const PALETTES: readonly PaletteName[] = ['light', 'dark'];

const COLOR_TOKENS = [
  'color-bg',
  'color-surface',
  'color-border',
  'color-text',
  'color-text-muted',
  'color-accent',
  'color-on-accent',
  'color-danger',
] as const;

type ColorToken = (typeof COLOR_TOKENS)[number];

// Foreground on background, the four pairs SC-12 (b) names.
const PAIRS: readonly (readonly [ColorToken, ColorToken])[] = [
  ['color-text', 'color-bg'],
  ['color-text', 'color-surface'],
  ['color-text-muted', 'color-surface'],
  ['color-on-accent', 'color-accent'],
];

// WCAG 2.x level AA for normal text.
const MIN_RATIO = 4.5;

const COMMENT = /\/\*[\s\S]*?\*\//g;
const DARK_QUERY = /@media\s*\(\s*prefers-color-scheme\s*:\s*dark\s*\)/;
const ROOT_BLOCK = /:root\s*\{([^}]*)\}/;
const DECLARATION = /--([a-z0-9-]+)\s*:\s*([^;]+);/gi;
// Neither "#(" nor "#[" is followed by a hex digit, so the hex scan passes this line.
const HEX_COLOR = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i;

function readRootBlock(source: string, palette: PaletteName): Palette {
  const block = ROOT_BLOCK.exec(source);
  if (block === null) {
    throw new Error(`tokens.css has no :root block for the ${palette} palette`);
  }
  const tokens = new Map<string, string>();
  // A later declaration of the same property wins, as in the cascade.
  for (const declaration of block[1].matchAll(DECLARATION)) {
    tokens.set(declaration[1], declaration[2].trim());
  }
  return tokens;
}

// The light palette is the first :root block before the dark media query; the
// dark palette is the first :root block inside it.
function readPalettes(css: string): Readonly<Record<PaletteName, Palette>> {
  const source = css.replace(COMMENT, '');
  const darkStart = source.search(DARK_QUERY);
  if (darkStart < 0) {
    throw new Error('tokens.css has no prefers-color-scheme: dark block');
  }
  return {
    light: readRootBlock(source.slice(0, darkStart), 'light'),
    dark: readRootBlock(source.slice(darkStart), 'dark'),
  };
}

// Any notation other than three- or six-digit hex is reported, never passed.
function parseHex(name: string, value: string): Rgb {
  const match = HEX_COLOR.exec(value);
  if (match === null) {
    throw new Error(`--${name} must be a three- or six-digit hex colour; found "${value}"`);
  }
  const digits = match[1];
  const full =
    digits.length === 3
      ? digits
          .split('')
          .map((digit) => digit + digit)
          .join('')
      : digits;
  return [
    Number.parseInt(full.slice(0, 2), 16),
    Number.parseInt(full.slice(2, 4), 16),
    Number.parseInt(full.slice(4, 6), 16),
  ];
}

function colorOf(palette: Palette, paletteName: PaletteName, name: ColorToken): Rgb {
  const value = palette.get(name);
  if (value === undefined) {
    throw new Error(`the ${paletteName} palette does not declare --${name}`);
  }
  return parseHex(name, value);
}

function linearChannel(value: number): number {
  const channel = value / 255;
  return channel <= 0.04045 ? channel / 12.92 : ((channel + 0.055) / 1.055) ** 2.4;
}

function relativeLuminance(rgb: Rgb): number {
  return (
    0.2126 * linearChannel(rgb[0]) + 0.7152 * linearChannel(rgb[1]) + 0.0722 * linearChannel(rgb[2])
  );
}

function contrast(a: Rgb, b: Rgb): number {
  const la = relativeLuminance(a);
  const lb = relativeLuminance(b);
  return (Math.max(la, lb) + 0.05) / (Math.min(la, lb) + 0.05);
}

describe('tokens.css palette contrast', () => {
  it('is loaded as raw text', () => {
    expect(
      tokensCss.length,
      'tokens.css?raw is empty: vite.config.js test.css.include must match CSS files',
    ).toBeGreaterThan(0);
  });

  it.each(PALETTES)('%s: declares every colour token', (palette) => {
    const tokens = readPalettes(tokensCss)[palette];
    const missing = COLOR_TOKENS.filter((name) => !tokens.has(name));
    expect(missing, `${palette} palette is missing colour tokens`).toEqual([]);
  });

  // Loops rather than it.each, whose $-interpolated titles quote each string.
  for (const palette of PALETTES) {
    for (const [foreground, background] of PAIRS) {
      it(`${palette}: ${foreground} on ${background}`, () => {
        const tokens = readPalettes(tokensCss)[palette];
        const ratio = contrast(
          colorOf(tokens, palette, foreground),
          colorOf(tokens, palette, background),
        );
        expect(
          ratio,
          `${palette} ${foreground}/${background} = ${ratio.toFixed(2)}, below ${MIN_RATIO}:1`,
        ).toBeGreaterThanOrEqual(MIN_RATIO);
      });
    }
  }
});
