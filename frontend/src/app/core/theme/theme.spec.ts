import { TestBed } from '@angular/core/testing';
import { DEFAULT_THEME, THEME_KEY, THEME_NAMES, Theme } from './theme';

const attribute = () => document.documentElement.getAttribute('data-dm-theme');

describe('Theme', () => {
  beforeEach(() => {
    localStorage.clear();
    document.documentElement.removeAttribute('data-dm-theme');
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    localStorage.clear();
    document.documentElement.removeAttribute('data-dm-theme');
    TestBed.resetTestingModule();
  });

  it('offers the template four palettes, sage first', () => {
    expect([...THEME_NAMES]).toEqual(['sage', 'paper', 'lilac', 'night']);
    expect(DEFAULT_THEME).toBe('sage');
  });

  it('starts as sage and paints it on the page, even when the system is set to dark', () => {
    vi.stubGlobal('matchMedia', (query: string) => ({
      matches: query.includes('dark'),
      addEventListener: () => undefined,
      removeEventListener: () => undefined,
    }));

    const theme = TestBed.inject(Theme);

    expect(theme.current()).toBe('sage');
    expect(attribute()).toBe('sage');
  });

  it('changes the palette at once and remembers it for the next visit', () => {
    const theme = TestBed.inject(Theme);

    theme.choose('night');

    expect(theme.current()).toBe('night');
    expect(attribute()).toBe('night');
    expect(localStorage.getItem(THEME_KEY)).toBe('night');

    TestBed.resetTestingModule();
    document.documentElement.removeAttribute('data-dm-theme');
    const next = TestBed.inject(Theme);
    expect(next.current()).toBe('night');
    expect(attribute()).toBe('night');
  });

  it.each(['', 'neon', 'SAGE', '__proto__', 'night; background: red'])(
    'ignores %j as a stored value and as a choice',
    (bad) => {
      localStorage.setItem(THEME_KEY, bad);
      const theme = TestBed.inject(Theme);
      expect(theme.current()).toBe('sage');

      theme.choose(bad);

      expect(theme.current()).toBe('sage');
      expect(attribute()).toBe('sage');
      expect(localStorage.getItem(THEME_KEY)).toBe(bad); // nothing was written over it
    },
  );

  it('toggles between night and the day palette last in use (sage after a reload)', () => {
    const theme = TestBed.inject(Theme);
    expect(theme.isNight()).toBe(false);

    theme.choose('paper');
    theme.toggleNight();
    expect(theme.current()).toBe('night');
    expect(theme.isNight()).toBe(true);
    expect(attribute()).toBe('night');

    theme.toggleNight();
    expect(theme.current()).toBe('paper');
    expect(attribute()).toBe('paper');

    // A visit that begins at night has no day palette in mind but the default.
    theme.choose('night');
    TestBed.resetTestingModule();
    const next = TestBed.inject(Theme);
    expect(next.current()).toBe('night');
    next.toggleNight();
    expect(next.current()).toBe('sage');
  });

  it('asks for the circular reveal only when it is given a place to grow from', () => {
    const start = vi.fn((update: () => void) => {
      update();
      return { ready: new Promise(() => undefined), finished: new Promise(() => undefined) };
    });
    (document as unknown as Record<string, unknown>)['startViewTransition'] = start;
    vi.stubGlobal('matchMedia', () => ({ matches: false }));
    const theme = TestBed.inject(Theme);

    theme.choose('lilac');
    expect(start).not.toHaveBeenCalled();
    expect(attribute()).toBe('lilac');

    theme.choose('night', { x: 10, y: 10 });
    expect(start).toHaveBeenCalledTimes(1);
    expect(attribute()).toBe('night'); // painted by the update the transition ran

    delete (document as unknown as Record<string, unknown>)['startViewTransition'];
    for (const name of ['--dm-reveal-x', '--dm-reveal-y', '--dm-reveal-soft']) {
      document.documentElement.style.removeProperty(name);
    }
  });

  it('stores nothing but the palette name', () => {
    TestBed.inject(Theme).choose('lilac');

    expect(Object.keys(localStorage)).toEqual([THEME_KEY]);
    expect(localStorage.getItem(THEME_KEY)).toBe('lilac');
  });

  it('still works when the browser refuses to read or write its storage', () => {
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new DOMException('blocked', 'SecurityError');
    });
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new DOMException('blocked', 'SecurityError');
    });

    const theme = TestBed.inject(Theme);
    expect(theme.current()).toBe('sage');

    theme.choose('paper');

    expect(theme.current()).toBe('paper'); // for this visit
    expect(attribute()).toBe('paper');
  });
});
