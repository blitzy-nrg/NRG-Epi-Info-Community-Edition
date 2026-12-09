import { describe, expect, it } from 'vitest';
import selfText from './noHexLiterals.test.ts?raw';

// The one file allowed to hold colour values.
const TOKENS = '/src/styles/tokens.css';
const APP_CSS = '/src/styles/app.css';
const SELF = '/src/styles/noHexLiterals.test.ts';

// Every .ts, .tsx and .css file under src/, as raw text. The pattern is
// relative to the Vite root (web/), so the keys read /src/...; it also matches
// the .d.ts files and the other test files. CSS arrives as its real text only
// because vite.config.js sets test.css.include. Vite drops the importing file
// from every glob result, so this file is added through its own raw import to
// stay inside the scan.
const sources: Record<string, string> = {
  ...import.meta.glob<string>('/src/**/*.{ts,tsx,css}', {
    query: '?raw',
    import: 'default',
    eager: true,
  }),
  [SELF]: selfText,
};

// `#` followed by 3 to 8 hex digits at a word boundary. Numeric character
// references and id selectors match as well, deliberately: other files write
// the literal character and style through classes. matchAll copies the regex,
// so its `g` state never carries between lines.
const HEX_COLOUR = /#[0-9a-fA-F]{3,8}\b/g;

describe('SC-12 (a) hex colour literals', () => {
  it('loads every source file', () => {
    const keys = Object.keys(sources);
    expect(keys.length, 'no file under src/ matched *.{ts,tsx,css}').toBeGreaterThan(0);
    expect(keys, `${TOKENS} is missing, so the exclusion names no real file`).toContain(TOKENS);
    expect(keys, `${SELF} is missing, so this test does not scan itself`).toContain(SELF);
    expect(keys, `${APP_CSS} is missing from the scanned files`).toContain(APP_CSS);

    // Empty text would let a file pass the scan unread.
    const appCss: string | undefined = sources[APP_CSS];
    expect(
      (appCss ?? '').trim().length,
      `${APP_CSS} loaded as empty text; CSS raw imports are not reaching the test`,
    ).toBeGreaterThan(0);
    expect(selfText.trim().length, `${SELF} loaded as empty text`).toBeGreaterThan(0);
  });

  it('has no hex colour literal outside src/styles/tokens.css', () => {
    const findings: string[] = [];
    for (const [key, text] of Object.entries(sources)) {
      if (key === TOKENS) {
        continue;
      }
      text.split(/\r?\n/).forEach((line, index) => {
        for (const match of line.matchAll(HEX_COLOUR)) {
          findings.push(`${key}:${index + 1}: ${match[0]}`);
        }
      });
    }
    expect(findings).toEqual([]);
  });
});
