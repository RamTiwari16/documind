// The console palettes (ADR-016) are plain values in src/styles.scss, one rule per theme. This test reads them from there and recomputes
// the WCAG contrast of every text colour on every surface it sits on, so a colour changed later cannot slip below 4.5:1 unnoticed.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');

const styles = fs.readFileSync(path.join(__dirname, '..', 'src', 'styles.scss'), 'utf8');
const themeSource = fs.readFileSync(
  path.join(__dirname, '..', 'src', 'app', 'core', 'theme', 'theme.ts'),
  'utf8',
);

const names = [...themeSource.match(/THEME_NAMES = \[([^\]]*)\]/)[1].matchAll(/'([a-z]+)'/g)].map(
  (m) => m[1],
);

function paletteOf(name) {
  const rule = styles.match(new RegExp(`\\[data-dm-theme='${name}'\\]\\s*\\{([^}]*)\\}`));
  assert.ok(rule, `styles.scss has no rule for the theme "${name}"`);
  return Object.fromEntries(
    [...rule[1].matchAll(/(--[a-z-]+|color-scheme):\s*([^;]+);/g)].map((m) => [m[1], m[2].trim()]),
  );
}

const rgb = (hex) => [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16));
const channel = (v) => {
  const s = v / 255;
  return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4;
};
const luminance = ([r, g, b]) => 0.2126 * channel(r) + 0.7152 * channel(g) + 0.0722 * channel(b);
const contrast = (a, b) => {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x);
  return (hi + 0.05) / (lo + 0.05);
};
const mixTowards = (from, to, share) => from.map((v, i) => v + (to[i] - v) * share);

test('the themes in styles.scss are exactly the ones the Theme service offers, sage first', () => {
  assert.deepEqual(names, ['sage', 'paper', 'lilac', 'night']);
  const declared = [...styles.matchAll(/\[data-dm-theme='([a-z]+)'\]\s*\{/g)].map((m) => m[1]);
  assert.deepEqual([...new Set(declared)].sort(), [...names].sort());
});

test('the edge and border tokens are the recipe the contrast checks assume (34% and 54% of ink over the surface)', () => {
  assert.match(
    styles,
    /--dm-edge:\s*color-mix\(in srgb, var\(--dm-ink\) 34%, var\(--dm-surface\)\)/,
  );
  assert.match(
    styles,
    /--dm-border:\s*color-mix\(in srgb, var\(--dm-ink\) 54%, var\(--dm-surface\)\)/,
  );
});

test('sage is what the page wears when nothing has been chosen (the :root rule is the sage rule)', () => {
  assert.match(styles, /:root,\s*\[data-dm-theme='sage'\]\s*\{/);
});

test('every palette defines every colour, and only night is a dark scheme', () => {
  const tokens = [
    'surface',
    'raised',
    'sunk',
    'ink',
    'muted',
    'faint',
    'rule',
    'warn',
    'ok',
    'accent',
    'error',
  ];
  for (const name of names) {
    const palette = paletteOf(name);
    for (const token of tokens) {
      assert.ok(palette[`--dm-${token}`], `${name} has no --dm-${token}`);
    }
    assert.equal(
      palette['color-scheme'],
      name === 'night' ? 'dark' : 'light',
      `${name} colour scheme`,
    );
  }
});

for (const name of names) {
  test(`${name}: every text colour reaches 4.5:1 on the page, the raised panels, the sunk chips and a hovered row (on either)`, () => {
    const palette = paletteOf(name);
    const ink = rgb(palette['--dm-ink']);
    const grounds = {
      surface: rgb(palette['--dm-surface']),
      raised: rgb(palette['--dm-raised']),
      sunk: rgb(palette['--dm-sunk']),
      hover: mixTowards(rgb(palette['--dm-surface']), ink, 0.05),
      // The chat list now sits on the raised panel: a hovered row is the panel with a little ink over it.
      hoverRaised: mixTowards(rgb(palette['--dm-raised']), ink, 0.06),
    };

    for (const token of ['ink', 'muted', 'faint', 'warn', 'ok', 'accent', 'error']) {
      for (const [ground, colour] of Object.entries(grounds)) {
        const ratio = contrast(rgb(palette[`--dm-${token}`]), colour);
        assert.ok(ratio >= 4.5, `${name}: ${token} on ${ground} is ${ratio.toFixed(2)}:1`);
      }
    }
  });

  test(`${name}: a chip's word stays readable on the tint of its own colour (8%), and the notice and flag on theirs (10%), on the page and on raised panels`, () => {
    const palette = paletteOf(name);
    const surface = rgb(palette['--dm-surface']);
    const raised = rgb(palette['--dm-raised']);

    for (const token of ['ok', 'warn', 'error', 'accent', 'muted']) {
      const colour = rgb(palette[`--dm-${token}`]);
      for (const [ground, base] of Object.entries({ surface, raised })) {
        for (const share of [0.08, 0.1]) {
          const tinted = mixTowards(base, colour, share);
          const ratio = contrast(colour, tinted);
          assert.ok(
            ratio >= 4.5,
            `${name}: ${token} on ${ground} tinted ${share * 100}% is ${ratio.toFixed(2)}:1`,
          );
        }
      }
    }
  });

  test(`${name}: panel edges are clearly visible (1.9:1) and the question box's border reaches 3:1, on the page and on raised panels`, () => {
    const palette = paletteOf(name);
    const ink = rgb(palette['--dm-ink']);
    const surface = rgb(palette['--dm-surface']);
    const raised = rgb(palette['--dm-raised']);
    // The same recipe as --dm-edge and --dm-border in styles.scss, which the next test pins.
    const edge = mixTowards(surface, ink, 0.34);
    const border = mixTowards(surface, ink, 0.54);

    for (const [ground, colour] of Object.entries({ surface, raised })) {
      assert.ok(
        contrast(edge, colour) >= 1.9,
        `${name}: edge on ${ground} ${contrast(edge, colour).toFixed(2)}`,
      );
      assert.ok(
        contrast(border, colour) >= 3,
        `${name}: border on ${ground} ${contrast(border, colour).toFixed(2)}`,
      );
    }
  });

  test(`${name}: the filled controls (page colour on ink) and the focus ring are far above the bar`, () => {
    const palette = paletteOf(name);
    const ratio = contrast(rgb(palette['--dm-surface']), rgb(palette['--dm-ink']));
    assert.ok(ratio >= 7, `${name}: surface on ink is ${ratio.toFixed(2)}:1`);
  });
}
