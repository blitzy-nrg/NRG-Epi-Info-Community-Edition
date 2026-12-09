import tokensCss from './tokens.css?raw';
import { describe, expect, it } from 'vitest';

// SC-12 (b): the palette contrast of tokens.css, checked in both colour schemes.
// The contrast checks read hex colours only from tokens.css. The hex scan includes this file.

type Rgb = readonly [number, number, number];
type PaletteName = 'light' | 'dark';
type Declaration = { value: string; important: boolean };
type Palette = ReadonlyMap<string, Declaration>;
type Palettes = {
  effective: Readonly<Record<PaletteName, Palette>>;
  declared: Readonly<Record<PaletteName, Palette>>;
};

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

const CSS_WHITESPACE = String.raw`[ \t\n\r\f]`;
const DARK_QUERY = new RegExp(
  String.raw`^@media${CSS_WHITESPACE}*\(${CSS_WHITESPACE}*prefers-color-scheme` +
    String.raw`${CSS_WHITESPACE}*:${CSS_WHITESPACE}*dark${CSS_WHITESPACE}*\)`,
);
const CSS_NAME_CHARACTER = String.raw`[a-zA-Z0-9_\u0080-\u{10ffff}-]`;
const ESCAPED_TOKEN_CHARACTER = String.raw`\\(?:\r\n|[\s\S]|$)`;
// Unquoted URLs consume punctuation before the scanner can interpret it as CSS syntax.
const URL_TOKEN =
  String.raw`(?<!${CSS_NAME_CHARACTER}|\\)url\((?!${CSS_WHITESPACE}*["'])` +
  String.raw`(?:[^)\\]|${ESCAPED_TOKEN_CHARACTER})*(?:\)|$)`;
// The first capture is the opening quote; the second marks an unescaped line break.
const STRING_TOKEN =
  String.raw`(["'])(?:(?!\1)[^\\\n\r\f]|${ESCAPED_TOKEN_CHARACTER})*(?:\1|(?=([\n\r\f]))|$)`;
const RULE_TOKENS = new RegExp(
  [URL_TOKEN, String.raw`/\*.*?(?:\*/|$)`, STRING_TOKEN, String.raw`\\|[{}();![\]]`].join('|'),
  'gisu',
);
const BLOCK_END: ReadonlyMap<string, string> = new Map([['{', '}'], ['(', ')'], ['[', ']']]);
const CSS_NAME = `${CSS_NAME_CHARACTER}+`;
const CUSTOM_PROPERTY = new RegExp(`^(--${CSS_NAME})${CSS_WHITESPACE}*:`, 'u');
const AT_KEYWORD = new RegExp(`^@(${CSS_NAME})`, 'u');
const IMPORTANCE = new RegExp(`^!${CSS_WHITESPACE}*(${CSS_NAME})${CSS_WHITESPACE}*$`, 'u');
// Neither "#(" nor "#[" is followed by a hex digit, so the hex scan passes this line.
const HEX_COLOR = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i;

type BlockItem = {
  prelude: string;
  openBrace?: number;
  closeBrace?: number;
};

function trimCss(source: string): string {
  return source.replace(/^[ \t\n\r\f]+|[ \t\n\r\f]+$/g, '');
}

// Keep unfinished rules and final declarations, even without a semicolon.
function* blockItems(
  source: string,
  allowDeclarations = false,
): Generator<BlockItem, void, undefined> {
  const blockEnds: string[] = [];
  let start = 0;
  let openBrace: number | undefined;
  for (const { 0: token, index } of source.matchAll(RULE_TOKENS)) {
    const blockEnd = BLOCK_END.get(token);
    if (blockEnd !== undefined) {
      if (blockEnds.length === 0 && token === '{') {
        // A brace group in a custom-property value does not end the declaration.
        if (!allowDeclarations || !CUSTOM_PROPERTY.test(trimCss(source.slice(start, index)))) {
          openBrace = index;
        }
      }
      blockEnds.push(blockEnd);
    } else if (token === blockEnds.at(-1)) {
      blockEnds.pop();
      if (blockEnds.length === 0 && openBrace !== undefined) {
        yield { prelude: trimCss(source.slice(start, openBrace)), openBrace, closeBrace: index };
        start = index + 1;
        openBrace = undefined;
      }
    } else if (token === ';' && blockEnds.length === 0) {
      yield { prelude: trimCss(source.slice(start, index)) };
      start = index + 1;
    }
  }

  const prelude = trimCss(source.slice(start, openBrace));
  if (prelude !== '' || openBrace !== undefined) {
    yield { prelude, openBrace };
  }
}

function readDeclaration(value: string): Declaration {
  let bang: number | undefined;
  for (const { 0: token, index } of value.matchAll(RULE_TOKENS)) {
    if (token === '!') {
      bang = index;
    }
  }
  const priority = bang === undefined ? undefined : IMPORTANCE.exec(value.slice(bang))?.[1];
  const important = priority?.toLowerCase() === 'important';
  return { value: trimCss(important ? value.slice(0, bang) : value), important };
}

// Only direct declarations in supported roots receive cascade targets.
function applyDeclarations(
  source: string,
  context: string,
  ...palettes: Map<string, Declaration>[]
): void {
  for (const { prelude, openBrace, closeBrace } of blockItems(source, true)) {
    if (openBrace !== undefined) {
      applyDeclarations(source.slice(openBrace + 1, closeBrace), `${prelude} inside ${context}`);
      continue;
    }
    const property = CUSTOM_PROPERTY.exec(prelude);
    if (property === null) {
      continue;
    }
    const name = property[1].slice(2);
    if (palettes.length === 0) {
      if (COLOR_TOKENS.some((token) => token === name)) {
        throw new Error(`tokens.css cannot resolve --${name} in ${context}`);
      }
      continue;
    }
    const declaration = readDeclaration(prelude.slice(property[0].length));
    for (const palette of palettes) {
      if (declaration.important || palette.get(name)?.important !== true) {
        palette.set(name, declaration);
      }
    }
  }
}

function readPalettes(css: string): Palettes {
  const source = css.replace(RULE_TOKENS, (token: string, _quote: unknown, lineBreak?: string) => {
    if (lineBreak !== undefined) {
      throw new Error('tokens.css has a string with an unescaped line break');
    }
    if (token === '\\') {
      throw new Error('tokens.css cannot resolve a CSS escape outside a string');
    }
    return token.startsWith('/*') ? ' ' : token;
  });
  const light = new Map<string, Declaration>();
  const dark = new Map<string, Declaration>();
  const darkDeclared = new Map<string, Declaration>();
  let sawDarkQuery = false;
  let sawDarkBlock = false;
  let sawLightRoot = false;
  let sawDarkRoot = false;

  for (const { prelude, openBrace, closeBrace } of blockItems(source)) {
    const atKeyword = AT_KEYWORD.exec(prelude)?.[1];
    if (atKeyword?.toLowerCase() === 'import') {
      throw new Error('tokens.css cannot resolve top-level @import');
    }
    const query = DARK_QUERY.exec(prelude)?.[0];
    sawDarkQuery ||= query !== undefined;
    if (openBrace === undefined) {
      continue;
    }
    const block = source.slice(openBrace + 1, closeBrace);
    if (query === prelude) {
      if (closeBrace === undefined) {
        throw new Error('tokens.css has an unterminated prefers-color-scheme: dark block');
      }
      sawDarkBlock = true;
      for (const rule of blockItems(block)) {
        if (rule.openBrace === undefined) {
          continue;
        }
        const body = block.slice(rule.openBrace + 1, rule.closeBrace);
        const context = `${rule.prelude} inside ${prelude}`;
        if (rule.prelude === ':root' && rule.closeBrace !== undefined) {
          sawDarkRoot = true;
          applyDeclarations(body, context, dark, darkDeclared);
        } else {
          applyDeclarations(body, context);
        }
      }
    } else if (prelude === ':root' && closeBrace !== undefined) {
      sawLightRoot = true;
      applyDeclarations(block, ':root at the top level', light, dark);
    } else {
      applyDeclarations(block, `${prelude} at the top level`);
    }
  }

  if (!sawDarkQuery) {
    throw new Error('tokens.css has no prefers-color-scheme: dark block');
  }
  if (!sawDarkBlock) {
    throw new Error('tokens.css has no opening brace for the prefers-color-scheme: dark block');
  }
  if (!sawLightRoot) {
    throw new Error('tokens.css has no :root block for the light palette');
  }
  if (!sawDarkRoot) {
    throw new Error('tokens.css has no :root block for the dark palette');
  }
  return { effective: { light, dark }, declared: { light, dark: darkDeclared } };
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

function tokenValue(palette: Palette, paletteName: PaletteName, name: ColorToken): string {
  const value = palette.get(name)?.value;
  if (value === undefined) {
    throw new Error(`the ${paletteName} palette does not declare --${name}`);
  }
  return value;
}

function missingColors(palette: Palette): ColorToken[] {
  return COLOR_TOKENS.filter((name) => !palette.has(name));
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

function expectContrast(
  palette: Palette,
  paletteName: PaletteName,
  foreground: ColorToken,
  background: ColorToken,
): void {
  const ratio = contrast(
    parseHex(foreground, tokenValue(palette, paletteName, foreground)),
    parseHex(background, tokenValue(palette, paletteName, background)),
  );
  expect(
    ratio,
    `${paletteName}: ${foreground} on ${background} = ${ratio.toFixed(2)}, below ${MIN_RATIO}:1`,
  ).toBeGreaterThanOrEqual(MIN_RATIO);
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
      'tokens.css cannot resolve --color-bg in .example inside @media (prefers-color-scheme: dark)',
    ],
    [
      'a dark media block containing only a quoted :root',
      '{ .example::before { content: ":root { --color-bg: dark; }"; } }',
      'tokens.css has no :root block for the dark palette',
    ],
    [
      'a dark media block containing only a nested :root',
      '{ @supports (display: grid) { :root { --color-bg: dark; } } }',
      'tokens.css cannot resolve --color-bg in :root inside @supports (display: grid) ' +
        'inside @media (prefers-color-scheme: dark)',
    ],
    [
      'a dark media query without an opening brace',
      ':root { --space-1: 4px; }',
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

  it('applies later :root rules without treating strings or comments as rules', () => {
    const css = `
      /* @media (prefers-color-scheme: dark) { :root { --color-bg: ignored; } } */
      @layer tokens;
      :root { --color-bg: light; --color-surface: first-light; }
      :root { --color-surface: later-light; }
      ${quotedDarkRule}
      .example::after { content: '/*'; }
      @media (prefers-color-scheme: dark) {
        .example::before { content: "} \\" :root { --color-bg: ignored; }"; }
        :root { --color-bg: dark; --color-surface: first-dark; }
        :root { --color-surface: later-dark; }
      }
      .example::after { content: '*/'; }
      :root { --color-bg: outside; }
    `;
    const { light, dark } = readPalettes(css).effective;
    expect(light.get('color-bg')?.value).toBe('outside');
    expect(dark.get('color-bg')?.value).toBe('outside');
    expect(light.get('color-surface')?.value).toBe('later-light');
    expect(dark.get('color-surface')?.value).toBe('later-dark');
  });

  const darkQuery = '@media (prefers-color-scheme: dark)';
  const roots = `:root { --color-bg: light; } ${darkQuery} { :root { --color-bg: dark; } }`;

  it.each([
    ['a second dark block', `${darkQuery} { :root { --color-bg: later; } }`, 'light', 'later'],
    [
      'an important unconditional declaration followed by a normal dark declaration',
      `:root { --color-bg: important ! /* gap */ ImPoRtAnT; }
       ${darkQuery} { :root { --color-bg: normal; } }`,
      'important',
      'important',
    ],
    [
      'equally important declarations across scopes',
      `:root { --color-bg: earlier !important; }
       ${darkQuery} { :root { --color-bg: later !important; } }`,
      'earlier',
      'later',
    ],
  ])('cascades %s', (_case, rule, lightValue, darkValue) => {
    const { light, dark } = readPalettes(`${roots}\n${rule}`).effective;
    expect(light.get('color-bg')?.value).toBe(lightValue);
    expect(dark.get('color-bg')?.value).toBe(darkValue);
  });

  it.each([
    ['a quoted custom-property value', '--font-family: "--color-bg: fake;";'],
    ['a differently cased name', '--Color-bg: other;'],
    ['another property with a brace group', '--other: [({ --color-bg: fake; })];'],
  ])('does not count %s as declaring the dark colour', (_case, declarations) => {
    const css = `:root { --color-bg: light; } ${darkQuery} { :root { ${declarations} } }`;
    const { declared, effective } = readPalettes(css);
    expect(missingColors(declared.dark)).toContain('color-bg');
    expect(effective.dark.get('color-bg')?.value).toBe('light');
  });

  it.each([
    ['a final declaration without a semicolon', '--color-bg: earlier; --color-bg: final', 'final'],
    [
      'a final declaration after a nested rule',
      '.child { --unrelated: value } --color-bg: final',
      'final',
    ],
    [
      'a value with groups and strings',
      '--color-bg: fn([a; { b; }], "c;");',
      'fn([a; { b; }], "c;")',
    ],
    [
      'a string with an escaped CRLF continuation',
      '--color-bg: "before\\\r\nafter";',
      '"before\\\r\nafter"',
    ],
    [
      'a comment in a function name ending in url',
      '--color-bg: preview-url(/* gap */ light);',
      'preview-url(  light)',
    ],
  ])('reads %s', (_case, contents, value) => {
    const { light } = readPalettes(`${roots}\n:root { ${contents} }`).effective;
    expect(light.get('color-bg')?.value).toBe(value);
  });

  it.each([
    [':root { .child { --color-bg: other } }', '.child inside :root at the top level'],
    [
      ':root { @supports (display: grid) { --color-bg: other; } }',
      '@supports (display: grid) inside :root at the top level',
    ],
    ['html { --color-bg: other; }', 'html at the top level'],
    [':root, .child { --color-bg: other; }', ':root, .child at the top level'],
    ['@media print { :root { --color-bg: other; } }', ':root inside @media print at the top level'],
    [
      `${darkQuery} and (width > 1px) { :root { --color-bg: other; } }`,
      `:root inside ${darkQuery} and (width > 1px) at the top level`,
    ],
    [
      '@layer tokens { :root { --color-bg: other; } }',
      ':root inside @layer tokens at the top level',
    ],
  ])('rejects an unsupported colour declaration in %s', (rule, context) => {
    expect(() => readPalettes(`${roots}\n${rule}`)).toThrow(
      `tokens.css cannot resolve --color-bg in ${context}`,
    );
  });

  it.each([
    ['@import "extra.css";', 'tokens.css cannot resolve top-level @import'],
    ['@ImPoRt "extra.css";', 'tokens.css cannot resolve top-level @import'],
    [String.raw`@\69mport "extra.css";`, 'tokens.css cannot resolve a CSS escape outside a string'],
  ])('rejects a top-level import: %s', (rule, message) => {
    expect(() => readPalettes(`${rule}\n${roots}`)).toThrow(message);
  });

  it.each([
    String.raw`:root { --color-bg: earlier !\69mportant; --color-bg: later; }`,
    String.raw`:root { --color-bg: word \!important; }`,
    String.raw`:root { --co\6c or-bg: other; }`,
    String.raw`:root { \2d -color-text-muted: white; }`,
    String.raw`:root { -\-color-text-muted: white; }`,
    String.raw`:\72 oot { --color-bg: other; }`,
    String.raw`:root { --asset: u\72l(/images/*); }`,
  ])('rejects a CSS escape in %s', (rule) => {
    expect(() => readPalettes(`${roots}\n${rule}`)).toThrow(
      'tokens.css cannot resolve a CSS escape outside a string',
    );
  });

  it.each([
    ['LF in a double-quoted string', '"', '\n'],
    ['CR in a single-quoted string', "'", '\r'],
    ['FF in a double-quoted string', '"', '\f'],
  ])('rejects an unescaped %s', (_case, quote, lineBreak) => {
    const css = `${roots}
      :root { --font-note: ${quote}unterminated${lineBreak}; --color-bg: other; --y: ${quote} }
    `;
    expect(() => readPalettes(css)).toThrow('tokens.css has a string with an unescaped line break');
  });

  it.each([
    ['unquoted URLs', 'url(/images/*)', 'url(/images/*/marker.svg)'],
    ['uppercase URLs', 'URL(/images/*)', 'URL(/images/*/marker.svg)'],
    ['quoted URLs', 'url("/*")', 'url( "/*/marker).svg")'],
    ['an escaped URL parenthesis', String.raw`url(/images/\)/*)`, 'url(/images/*/marker.svg)'],
    ['a bad URL', 'url(/images/*"bad)', 'url(/images/*/marker.svg)'],
  ])('checks the colour declaration between %s', (_case, start, end) => {
    const surface = tokenValue(readPalettes(tokensCss).effective.light, 'light', 'color-surface');
    const css = `${roots}
      :root {
        --color-surface: ${surface};
        --asset-start: ${start};
        --color-text-muted: ${surface};
        --asset-end: ${end};
      }
    `;
    const { light } = readPalettes(css).effective;
    expect(light.get('asset-start')?.value).toBe(start);
    expect(light.get('asset-end')?.value).toBe(end);
    expect(light.get('color-text-muted')?.value).toBe(surface);
    expect(() => expectContrast(light, 'light', 'color-text-muted', 'color-surface')).toThrow(
      `light: color-text-muted on color-surface = 1.00, below ${MIN_RATIO}:1`,
    );
  });

  it('consumes an unclosed URL through the end of the stylesheet', () => {
    const css = `${roots}\n@example ${String.raw`url(/images/\)/*;{`}`;
    const { light } = readPalettes(css).effective;
    expect(light.get('color-bg')?.value).toBe('light');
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
    const tokens = readPalettes(tokensCss).declared[palette];
    expect(missingColors(tokens), `${palette} palette is missing colour tokens`).toEqual([]);
  });

  it.each(PALETTES)('%s: rejects a low-contrast override', (palette) => {
    const original = readPalettes(tokensCss).effective[palette];
    const surface = tokenValue(original, palette, 'color-surface');
    const declaration = `--color-text-muted: ${surface} !important`;
    const override =
      palette === 'light'
        ? `:root { ${declaration}; }`
        : `@media (prefers-color-scheme: dark) { :root { ${declaration} } }`;
    const tokens = readPalettes(`${tokensCss}\n${override}`).effective[palette];
    expect(() => expectContrast(tokens, palette, 'color-text-muted', 'color-surface')).toThrow(
      `${palette}: color-text-muted on color-surface = 1.00, below ${MIN_RATIO}:1`,
    );
  });

  // Loops rather than it.each, whose $-interpolated titles quote each string.
  for (const palette of PALETTES) {
    for (const [foreground, background] of PAIRS) {
      it(`${palette}: ${foreground} on ${background}`, () => {
        const tokens = readPalettes(tokensCss).effective[palette];
        expectContrast(tokens, palette, foreground, background);
      });
    }
  }
});
