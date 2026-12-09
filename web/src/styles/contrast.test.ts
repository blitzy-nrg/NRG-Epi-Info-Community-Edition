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

const DARK_QUERY = /^@media\s*\(\s*prefers-color-scheme\s*:\s*dark\s*\)/;
// Keep comments, strings and escapes intact so their punctuation is not a rule boundary.
const RULE_TOKENS = /\/\*.*?(?:\*\/|$)|"(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*'|\\.|[{}();[\]]/gs;
const BLOCK_END: ReadonlyMap<string, string> = new Map([['{', '}'], ['(', ')'], ['[', ']']]);
const DECLARATION = /--([a-z0-9-]+)\s*:\s*([^;]+);/gi;
// Neither "#(" nor "#[" is followed by a hex digit, so the hex scan passes this line.
const HEX_COLOR = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i;

type TopLevelRule = {
  prelude: string;
  preludeStart: number;
  openBrace?: number;
  closeBrace?: number;
};

// Keep blockless and unfinished preludes so the palette reader can report them.
function* topLevelRules(source: string): Generator<TopLevelRule, void, undefined> {
  const blockEnds: string[] = [];
  let preludeStart = 0;
  let openBrace: number | undefined;
  for (const { 0: token, index } of source.matchAll(RULE_TOKENS)) {
    const blockEnd = BLOCK_END.get(token);
    if (blockEnd !== undefined) {
      if (blockEnds.length === 0 && token === '{') {
        openBrace = index;
      }
      blockEnds.push(blockEnd);
    } else if (token === blockEnds.at(-1)) {
      blockEnds.pop();
      if (blockEnds.length === 0 && openBrace !== undefined) {
        yield {
          prelude: source.slice(preludeStart, openBrace).trim(),
          preludeStart,
          openBrace,
          closeBrace: index,
        };
        preludeStart = index + 1;
        openBrace = undefined;
      }
    } else if (token === ';' && blockEnds.length === 0) {
      yield { prelude: source.slice(preludeStart, index).trim(), preludeStart };
      preludeStart = index + 1;
    }
  }

  const prelude = source.slice(preludeStart, openBrace).trim();
  if (prelude !== '') {
    yield { prelude, preludeStart, openBrace };
  }
}

// Read declarations from the first complete top-level :root block in this scope.
function readRootBlock(source: string, palette: PaletteName): Palette {
  for (const { prelude, openBrace, closeBrace } of topLevelRules(source)) {
    if (prelude !== ':root' || openBrace === undefined || closeBrace === undefined) {
      continue;
    }
    const block = source.slice(openBrace + 1, closeBrace);
    const tokens = new Map<string, string>();
    // A later declaration of the same property wins, as in the cascade.
    for (const declaration of block.matchAll(DECLARATION)) {
      tokens.set(declaration[1], declaration[2].trim());
    }
    return tokens;
  }
  throw new Error(`tokens.css has no :root block for the ${palette} palette`);
}

// Find the first top-level block with the exact dark media prelude.
// Find the light :root before that rule and the dark :root only inside its braces.
function readPalettes(css: string): Readonly<Record<PaletteName, Palette>> {
  const source = css.replace(RULE_TOKENS, (token: string) => token.startsWith('/*') ? ' ' : token);
  let sawDarkQuery = false;
  for (const { prelude, preludeStart, openBrace, closeBrace } of topLevelRules(source)) {
    const query = DARK_QUERY.exec(prelude)?.[0];
    if (query === undefined) {
      continue;
    }
    sawDarkQuery = true;
    if (query !== prelude || openBrace === undefined) {
      continue;
    }
    if (closeBrace === undefined) {
      throw new Error('tokens.css has an unterminated prefers-color-scheme: dark block');
    }
    return {
      light: readRootBlock(source.slice(0, preludeStart), 'light'),
      dark: readRootBlock(source.slice(openBrace + 1, closeBrace), 'dark'),
    };
  }
  if (sawDarkQuery) {
    throw new Error('tokens.css has no opening brace for the prefers-color-scheme: dark block');
  }
  throw new Error('tokens.css has no prefers-color-scheme: dark block');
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

describe('tokens.css palette parsing', () => {
  const quotedDarkRule =
    '.example::before { content: "@media (prefers-color-scheme: dark) ' +
    '{ :root { --color-bg: fake; } }"; }';

  it.each([
    [
      'an empty dark media block followed by an unconditional :root',
      '{} :root { --color-bg: outside; }',
      'tokens.css has no :root block for the dark palette',
    ],
    [
      'a dark media block containing only a non-root rule before an unconditional :root',
      '{ .example { --color-bg: other; } } :root { --color-bg: outside; }',
      'tokens.css has no :root block for the dark palette',
    ],
    [
      'a dark media block containing only a quoted :root',
      '{ .example::before { content: ":root { --color-bg: dark; }"; } }',
      'tokens.css has no :root block for the dark palette',
    ],
    [
      'a dark media block containing only a nested :root',
      '{ @supports (display: grid) { :root { --color-bg: dark; } } }',
      'tokens.css has no :root block for the dark palette',
    ],
    [
      'a dark media query without an opening brace',
      ':root { --color-bg: outside; }',
      'tokens.css has no opening brace for the prefers-color-scheme: dark block',
    ],
    [
      'a dark media query at the end of the stylesheet without a block',
      '',
      'tokens.css has no opening brace for the prefers-color-scheme: dark block',
    ],
    [
      'an unterminated dark media block',
      '{ :root { --color-bg: dark; }',
      'tokens.css has an unterminated prefers-color-scheme: dark block',
    ],
  ])('rejects %s', (_case, afterQuery, message) => {
    const css = `
      :root { --color-bg: light; }
      @media (prefers-color-scheme: dark) ${afterQuery}
    `;
    expect(() => readPalettes(css)).toThrow(message);
  });

  it.each([
    ['a quoted dark media block', quotedDarkRule],
    [
      'a dark media block nested inside another rule',
      '@supports (display: grid) { @media (prefers-color-scheme: dark) { :root {} } }',
    ],
    [
      'a dark media block inside another at-rule prelude',
      '@example (x; @media (prefers-color-scheme: dark) { :root {} });',
    ],
  ])('rejects %s without a top-level dark media block', (_case, rule) => {
    const css = `:root { --color-bg: light; } ${rule}`;
    expect(() => readPalettes(css)).toThrow('tokens.css has no prefers-color-scheme: dark block');
  });

  it('rejects a light palette with only a quoted :root', () => {
    const css = `
      .example::before { content: ':root { --color-bg: light; }'; }
      @media (prefers-color-scheme: dark) { :root { --color-bg: dark; } }
    `;
    expect(() => readPalettes(css)).toThrow('tokens.css has no :root block for the light palette');
  });

  it('reads the first top-level :root rule in each palette scope', () => {
    const css = `
      /* @media (prefers-color-scheme: dark) { :root { --color-bg: ignored; } } */
      @layer tokens;
      :root { --color-bg: light; }
      :root { --color-bg: ignored; }
      ${quotedDarkRule}
      .example::after { content: '/*'; }
      @media (prefers-color-scheme: dark) {
        .example::before { content: "} \\" :root { --color-bg: ignored; }"; }
        :root { --color-bg: dark; }
        :root { --color-bg: ignored; }
      }
      .example::after { content: '*/'; }
      :root { --color-bg: outside; }
    `;
    const { light, dark } = readPalettes(css);
    expect(light.get('color-bg')).toBe('light');
    expect(dark.get('color-bg')).toBe('dark');
  });
});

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
