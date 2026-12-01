import type { AiCitation } from '../../../shared/api/models';
import { groupSources, pagesLabel } from './sources';

const cite = (n: number, documentId: string, fileName: string, page: number): AiCitation => ({
  n,
  documentId,
  fileName,
  page,
});

describe('groupSources', () => {
  it('is empty when the server sent no sources', () => {
    expect(groupSources('An answer [1].', [])).toEqual([]);
  });

  it('orders the sources by where the text first uses them, not by the numbers the model wrote', () => {
    const groups = groupSources('First [5]. Then [3]. Then [5] again.', [
      cite(3, 'b', 'B.pdf', 2),
      cite(5, 'a', 'A.pdf', 1),
    ]);

    expect(groups.map((g) => g.fileName)).toEqual(['A.pdf', 'B.pdf']);
  });

  it('puts the pages of one file together, once each and smallest first', () => {
    const groups = groupSources('One [2], two [1], three [3], again [2].', [
      cite(1, 'hr', 'HR.pdf', 82),
      cite(2, 'hr', 'HR.pdf', 78),
      cite(3, 'hr', 'HR.pdf', 82),
    ]);

    expect(groups).toEqual([{ documentId: 'hr', fileName: 'HR.pdf', pages: [78, 82] }]);
  });

  it('keeps two different documents that share a file name apart', () => {
    const groups = groupSources('A [1] and B [2].', [
      cite(1, 'x', 'Policy.pdf', 1),
      cite(2, 'y', 'Policy.pdf', 1),
    ]);

    expect(groups.map((g) => g.documentId)).toEqual(['x', 'y']);
  });

  it('lists a source the text never mentions after the ones it uses, by number', () => {
    const groups = groupSources('Only [4] is used.', [
      cite(9, 'c', 'C.pdf', 1),
      cite(4, 'a', 'A.pdf', 1),
      cite(7, 'b', 'B.pdf', 1),
    ]);

    expect(groups.map((g) => g.fileName)).toEqual(['A.pdf', 'B.pdf', 'C.pdf']);
  });

  it('ignores a marker the server did not send, and a marker that is not a number', () => {
    const groups = groupSources('Real [2], made up [8], odd [x] [ 2 ] [2.5] [1234].', [
      cite(2, 'a', 'A.pdf', 1),
    ]);

    expect(groups).toEqual([{ documentId: 'a', fileName: 'A.pdf', pages: [1] }]);
  });

  it('uses the first of two citations that carry the same number', () => {
    const groups = groupSources('Used [1].', [
      cite(1, 'a', 'First.pdf', 1),
      cite(1, 'b', 'Second.pdf', 2),
    ]);

    expect(groups.map((g) => g.fileName)).toEqual(['First.pdf']);
  });

  it('can only show what the server sent: a file name in the text adds nothing', () => {
    const groups = groupSources('Read Secret.pdf [1] and [2].', [cite(1, 'a', 'A.pdf', 1)]);

    expect(groups.map((g) => g.fileName)).toEqual(['A.pdf']);
  });

  it('does not change the list it was given', () => {
    const sent = [cite(2, 'b', 'B.pdf', 2), cite(1, 'a', 'A.pdf', 1)];
    const copy = structuredClone(sent);

    groupSources('Text [1] [2].', sent);

    expect(sent).toEqual(copy);
  });
});

describe('pagesLabel', () => {
  it.each([
    [[3], 'page 3'],
    [[78, 82], 'pages 78, 82'],
    [[1, 2, 3], 'pages 1, 2, 3'],
  ])('%j reads %s', (pages, expected) => {
    expect(pagesLabel(pages)).toBe(expected);
  });
});
