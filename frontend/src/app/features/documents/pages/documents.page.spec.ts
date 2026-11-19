import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { MatDialog } from '@angular/material/dialog';
import { provideRouter } from '@angular/router';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import type { DocumentSummary } from '../../../shared/api/models';
import { DocumentsPage } from './documents.page';

const doc = (
  id: string,
  fileName = `${id}.pdf`,
  extra: Partial<DocumentSummary> = {},
): DocumentSummary => ({
  id,
  folderId: '8f14e45f-ceea-467a-9575-1e6a1c0a5d01',
  fileName,
  sizeBytes: 2048,
  status: 'Ready',
  chunkCount: 4,
  createdAt: '2026-11-17T10:00:00Z',
  updatedAt: '2026-11-17T10:00:00Z',
  ...extra,
});
const isList = (r: { url: string; method: string }) =>
  r.url === '/api/folders/8f14e45f-ceea-467a-9575-1e6a1c0a5d01/documents' && r.method === 'GET';

async function render(
  canWrite: boolean,
  documents: DocumentSummary[],
  description = 'Rules for everyone',
) {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      provideRouter([]),
    ],
  });
  const fixture = TestBed.createComponent(DocumentsPage);
  fixture.componentRef.setInput('id', '8f14e45f-ceea-467a-9575-1e6a1c0a5d01');
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  http.expectOne('/api/folders/8f14e45f-ceea-467a-9575-1e6a1c0a5d01').flush({
    id: '8f14e45f-ceea-467a-9575-1e6a1c0a5d01',
    name: 'Public Circulars',
    description,
    canWrite,
    createdAt: '2026-11-01T00:00:00Z',
  });
  http
    .expectOne(isList)
    .flush({ items: documents, page: 1, pageSize: 50, totalCount: documents.length });
  await fixture.whenStable();
  return { fixture, http, root: fixture.nativeElement as HTMLElement };
}

describe('DocumentsPage', () => {
  afterEach(() => {
    TestBed.inject(MatDialog).closeAll();
    TestBed.inject(HttpTestingController).verify();
  });

  it('shows the folder and its documents', async () => {
    const { root } = await render(false, [doc('a', 'Leave policy.pdf')]);

    expect(root.querySelector('h1')?.textContent).toBe('Public Circulars');
    expect(root.textContent).toContain('Rules for everyone');
    expect(root.querySelector('app-document-list')?.textContent).toContain('Leave policy.pdf');
  });

  it('offers uploading and actions to someone with Write access', async () => {
    const { root } = await render(true, [doc('a')]);

    expect(root.querySelector('app-upload-panel')).not.toBeNull();
    expect(root.querySelector('app-document-list tbody button')).not.toBeNull();
  });

  it('offers a reader neither, and says why (the API would answer 403 anyway)', async () => {
    const { root } = await render(false, [doc('a')]);

    expect(root.querySelector('app-upload-panel')).toBeNull();
    expect(root.querySelector('app-document-list tbody button')).toBeNull();
    expect(root.textContent).toContain('You can read this folder but not add to it.');
  });

  it('says so when the folder is empty', async () => {
    const { root } = await render(true, []);

    expect(root.querySelector('app-empty-state h2')?.textContent).toBe('No documents yet');
    expect(root.textContent).toContain('Upload a PDF to get started.');
  });

  it('asks before deleting, naming the file as text, and deletes only after the user confirms', async () => {
    const hostile = '<img src=x onerror=alert(1)>.pdf';
    const { fixture, http, root } = await render(true, [doc('a', hostile)]);

    (
      root.querySelector('app-document-list tbody button:last-of-type') as HTMLButtonElement
    ).click();
    await fixture.whenStable();
    const content = document.querySelector('mat-dialog-content') as HTMLElement;
    expect(content.textContent).toContain(hostile);
    expect(content.querySelector('img')).toBeNull();
    http.expectNone((r) => r.method === 'DELETE');

    (document.querySelectorAll('mat-dialog-actions button')[1] as HTMLButtonElement).click();
    // The dialog reports its answer once it has closed, which takes a moment.
    const request = await vi.waitFor(() =>
      http.expectOne((r) => r.method === 'DELETE' && r.url === '/api/documents/a'),
    );
    request.flush(null, { status: 204, statusText: 'No Content' });
    await fixture.whenStable();

    expect(root.querySelector('app-document-list')).toBeNull();
    expect(root.querySelector('app-empty-state')).not.toBeNull();
  });

  it('does not delete when the user cancels', async () => {
    const { fixture, http, root } = await render(true, [doc('a')]);

    (
      root.querySelector('app-document-list tbody button:last-of-type') as HTMLButtonElement
    ).click();
    await fixture.whenStable();
    (document.querySelectorAll('mat-dialog-actions button')[0] as HTMLButtonElement).click();
    await fixture.whenStable();

    http.expectNone((r) => r.method === 'DELETE');
    expect(root.querySelector('app-document-list')).not.toBeNull();
  });

  it('shows the server message when an action is refused', async () => {
    const { fixture, http, root } = await render(true, [doc('a', 'a.pdf', { status: 'Failed' })]);

    (root.querySelector('app-document-list tbody button') as HTMLButtonElement).click(); // Reprocess
    http
      .expectOne((r) => r.url === '/api/documents/a/reprocess')
      .flush({ detail: 'It is already being processed.' }, { status: 409, statusText: 'Conflict' });
    await fixture.whenStable();

    expect(root.querySelector('[role=alert]')?.textContent).toContain(
      'It is already being processed.',
    );
  });

  it('shows the server message when the folder cannot be opened', async () => {
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(withInterceptors([errorInterceptor])),
        provideHttpClientTesting(),
        provideRouter([]),
      ],
    });
    const fixture = TestBed.createComponent(DocumentsPage);
    fixture.componentRef.setInput('id', '8f14e45f-ceea-467a-9575-1e6a1c0a5d01');
    fixture.detectChanges();
    const http = TestBed.inject(HttpTestingController);
    http
      .expectOne('/api/folders/8f14e45f-ceea-467a-9575-1e6a1c0a5d01')
      .flush({ detail: 'That folder was not found.' }, { status: 404, statusText: 'Not Found' });
    http.match(isList);
    await fixture.whenStable();

    expect(
      (fixture.nativeElement as HTMLElement).querySelector('[role=alert]')?.textContent,
    ).toContain('That folder was not found.');
    expect((fixture.nativeElement as HTMLElement).querySelector('h1')).toBeNull();
  });

  it('counts the documents by state: all, ready, in progress (waiting or processing) and failed', async () => {
    const { root } = await render(true, [
      doc('a'),
      doc('b', 'b.pdf', { status: 'Failed', errorCode: 'Document.Unreadable' }),
      doc('c', 'c.pdf', { status: 'Pending' }),
      doc('d', 'd.pdf', { status: 'Processing' }),
    ]);

    const tiles = Array.from(root.querySelectorAll('.dm-stat')).map((tile) => [
      tile.querySelector('.dm-caption')?.textContent?.trim(),
      tile.querySelector('b')?.textContent?.trim(),
      tile.querySelector<HTMLElement>('.dm-bar i')?.style.getPropertyValue('--share'),
    ]);
    expect(tiles).toEqual([
      ['Documents', '4', '100'],
      ['Ready', '1', '25'],
      ['In progress', '2', '50'],
      ['Failed', '1', '25'],
    ]);
  });

  it('shows each status as a coloured chip, and only work that is still going on pulses', async () => {
    const { root } = await render(true, [
      doc('a'),
      doc('b', 'b.pdf', { status: 'Failed', errorCode: 'Document.Unreadable' }),
      doc('c', 'c.pdf', { status: 'Pending' }),
      doc('d', 'd.pdf', { status: 'Processing' }),
    ]);

    const chips = Array.from(root.querySelectorAll('app-document-list .dm-chip')).map((chip) => [
      chip.getAttribute('data-status'),
      chip.getAttribute('data-tone'),
      chip.classList.contains('live'),
    ]);
    expect(chips).toEqual([
      ['Ready', 'ok', false],
      ['Failed', 'bad', false],
      ['Pending', 'warn', true],
      ['Processing', 'info', true],
    ]);
  });

  it('has the documents and the upload in cards, and a way back whose arrow is not part of its name', async () => {
    const { root } = await render(true, [doc('a')]);

    expect(root.querySelectorAll('.dm-card').length).toBeGreaterThanOrEqual(2);
    const back = root.querySelector('a.dm-back') as HTMLAnchorElement;
    expect(back.getAttribute('href')).toBe('/folders');
    expect(back.querySelector('span')?.getAttribute('aria-hidden')).toBe('true');
    expect(root.querySelector('#documents-heading')?.textContent).toBe('Documents');
  });
});
