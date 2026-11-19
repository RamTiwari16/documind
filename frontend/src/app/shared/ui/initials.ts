/**
 * Up to two capital letters, from the first two words of a name ("Asha Admin" is "AA"). For the avatar's painted initials: decoration only,
 * the name beside it is what is read.
 */
export function initials(name: string): string {
  return name
    .trim()
    .split(/\s+/)
    .slice(0, 2)
    .map((word) => Array.from(word)[0]?.toUpperCase() ?? '')
    .join('');
}
