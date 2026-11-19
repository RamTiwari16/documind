import { initials } from './initials';

describe('initials', () => {
  it.each([
    ['Asha Admin', 'AA'],
    ['bob', 'B'],
    ['  priya  kumari  sharma ', 'PK'],
    ['\u{1d56c}lice Cooper', '\u{1d56c}C'], // a letter outside the basic plane is one letter, not half of one
    ['', ''],
    [' ', ''],
  ])('%j gives %j', (name, expected) => {
    expect(initials(name)).toBe(expected);
  });
});
