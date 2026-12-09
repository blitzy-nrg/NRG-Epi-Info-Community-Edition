import { describe, expect, it } from 'vitest';
import selfText from './noHexLiterals.test.ts?raw';

// The one file allowed to hold colour values.
const TOKENS = '/src/styles/tokens.css';
const APP_CSS = '/src/styles/app.css';
const SELF = '/src/styles/noHexLiterals.test.ts';

// The glob reads .ts (including .d.ts), .tsx and .css files as raw text.
// Keys start with /src/ because web/ is the Vite root. Vitest reads raw CSS
// because vite.config.js sets test.css.include.
const globSources = import.meta.glob<string>('/src/**/*.{ts,tsx,css}', {
  query: '?raw',
  import: 'default',
  eager: true,
});

// Vite omits the importing file from the glob. Add it to the scan separately
// so it does not count as a glob match in the sanity checks.
const sources: Record<string, string> = { ...globSources, [SELF]: selfText };

// `#` followed by 3 to 8 hex digits at a word boundary. Numeric character
// references and id selectors match as well, deliberately: other files write
// the literal character and style through classes. matchAll copies the regex,
// so its `g` state never carries between lines.
const HEX_COLOUR = /#[0-9a-fA-F]{3,8}\b/g;

describe('SC-12 (a) hex colour literals', () => {
  it('loads every source file', () => {
    const keys = Object.keys(globSources);
    expect(keys.length, 'no file under src/ matched *.{ts,tsx,css}').toBeGreaterThan(0);
    expect(keys, `${TOKENS} is missing, so the exclusion names no real file`).toContain(TOKENS);
    expect(keys, `${APP_CSS} is missing from the source glob`).toContain(APP_CSS);

    // Empty text would let a file pass the scan unread.
    const appCss: string | undefined = globSources[APP_CSS];
    expect(
      (appCss ?? '').trim().length,
      `${APP_CSS} loaded as empty text; CSS raw imports are not reaching the test`,
    ).toBeGreaterThan(0);
    for (const path of ['/src/types/react.d.ts', '/src/components/Notice.tsx']) {
      expect(keys, `${path} is missing from the source glob`).toContain(path);
      expect(
        (globSources[path] ?? '').trim().length,
        `${path} loaded as empty text`,
      ).toBeGreaterThan(0);
    }

    expect(
      Object.keys(sources),
      `${SELF} is missing, so this test does not scan itself`,
    ).toContain(SELF);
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
