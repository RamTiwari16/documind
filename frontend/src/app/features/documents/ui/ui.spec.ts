import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import type { DocumentSummary } from '../../../shared/api/models';
import { DocumentListComponent } from './document-list.component';
import { UploadPanelComponent, UploadView } from './upload-panel.component';

const HOSTILE = '<img src=x onerror="window.__pwned=true">.pdf';
const doc = (over: Partial<DocumentSummary> = {}): DocumentSummary => ({
  id: 'd1',
  folderId: 'f1',
  fileName: 'Leave policy.pdf',
  sizeBytes: 1536,
  status: 'Ready',
  chunkCount: 12,
  createdAt: '2026-11-17T10:00:00Z',
  updatedAt: '2026-11-17T10:05:00Z',
  ...over,
});

@Component({
  imports: [DocumentListComponent],
  template: `<app-document-list
    [documents]="documents()"
    [canWrite]="canWrite()"
    [busyIds]="busy()"
    (reprocess)="reprocessed.push($event)"
    (remove)="removed.push($event)"
  />`,
})
class ListHost {
  readonly documents = signal<DocumentSummary[]>([]);
  readonly canWrite = signal(true);
  readonly busy = signal<ReadonlySet<string>>(new Set());
  readonly reprocessed: DocumentSummary[] = [];
  readonly removed: DocumentSummary[] = [];
}

async function renderList(documents: DocumentSummary[], canWrite = true) {
  const fixture = TestBed.createComponent(ListHost);
  fixture.componentInstance.documents.set(documents);
  fixture.componentInstance.canWrite.set(canWrite);
  await fixture.whenStable();
  return { fixture, host: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
}

describe('DocumentListComponent', () => {
  afterEach(() => delete (window as unknown as Record<string, unknown>)['__pwned']);

  it('shows name, size, status, sections and date', async () => {
    const { root } = await renderList([doc()]);
    const cells = Array.from(root.querySelectorAll('tbody td')).map((td) => td.textContent?.trim());

    expect(cells.slice(0, 4)).toEqual(['Leave policy.pdf', '1.5 KB', 'Ready', '12']);
    expect(cells[4]).toContain('2026');
  });

  it('shows a hostile file name as text and runs nothing (A11)', async () => {
    const { root } = await renderList([doc({ fileName: HOSTILE })]);

    expect(root.querySelector('tbody td.name')?.textContent).toContain(HOSTILE);
    expect(root.querySelector('img')).toBeNull();
    expect((window as unknown as Record<string, unknown>)['__pwned']).toBeUndefined();
  });

  it.each([
    ['Pending', 'Waiting to be processed'],
    ['Processing', 'Processing'],
    ['Ready', 'Ready'],
    ['Failed', 'Failed'],
  ] as const)('says %s in words, not only in colour', async (status, text) => {
    const { root } = await renderList([doc({ status })]);

    expect(root.querySelector('td.status')?.textContent).toContain(text);
  });

  it('shows the failure code to those who may see it, and the sections only for a ready document', async () => {
    const { root } = await renderList([
      doc({ status: 'Failed', errorCode: 'Document.Unreadable', chunkCount: 0 }),
    ]);

    expect(root.querySelector('td.status')?.textContent).toContain('Document.Unreadable');
    expect(Array.from(root.querySelectorAll('tbody td'))[3].textContent?.trim()).toBe('-');
  });

  it('flags a document that may carry instructions for the assistant (the API sends this field to an Admin only)', async () => {
    const { root } = await renderList([doc({ injectionFlagged: true })]);

    expect(root.querySelector('.flag')?.textContent).toContain('Flagged for review');
  });

  it('offers reprocess and delete with the file name in their labels, and emits the document', async () => {
    const { host, root, fixture } = await renderList([doc({ status: 'Failed' })]);
    const buttons = Array.from(root.querySelectorAll('tbody button')) as HTMLButtonElement[];

    expect(buttons.map((b) => b.getAttribute('aria-label'))).toEqual([
      'Process Leave policy.pdf again',
      'Delete Leave policy.pdf',
    ]);
    buttons[0].click();
    buttons[1].click();
    await fixture.whenStable();

    expect(host.reprocessed).toHaveLength(1);
    expect(host.removed).toHaveLength(1);
  });

  it('does not offer to reprocess a document that is still being processed', async () => {
    const { root } = await renderList([doc({ status: 'Processing' })]);

    expect(
      Array.from(root.querySelectorAll('tbody button')).map((b) => b.textContent?.trim()),
    ).toEqual(['Delete']);
  });

  it('offers no actions without Write access (the API would answer 403)', async () => {
    const { root } = await renderList([doc()], false);

    expect(root.querySelector('tbody button')).toBeNull();
    expect(root.querySelectorAll('thead th')).toHaveLength(5);
  });

  it('disables the buttons of a document while something is being done to it', async () => {
    const { host, root, fixture } = await renderList([doc()]);

    host.busy.set(new Set(['d1']));
    await fixture.whenStable();

    expect(
      Array.from(root.querySelectorAll('tbody button')).every(
        (b) => (b as HTMLButtonElement).disabled,
      ),
    ).toBe(true);
  });
});

@Component({
  imports: [UploadPanelComponent],
  template: `<app-upload-panel
    [uploads]="uploads()"
    [disabled]="disabled()"
    (filesSelected)="picked.push($event)"
    (cancelUpload)="cancelled.push($event)"
    (dismiss)="dismissed.push($event)"
  />`,
})
class PanelHost {
  readonly uploads = signal<UploadView[]>([]);
  readonly disabled = signal(false);
  readonly picked: File[][] = [];
  readonly cancelled: number[] = [];
  readonly dismissed: number[] = [];
}

async function renderPanel() {
  const fixture = TestBed.createComponent(PanelHost);
  await fixture.whenStable();
  return { fixture, host: fixture.componentInstance, root: fixture.nativeElement as HTMLElement };
}

const dropEvent = (files: File[]) => {
  const event = new Event('drop', { bubbles: true, cancelable: true }) as Event & {
    dataTransfer: { files: File[] };
  };
  event.dataTransfer = { files };
  return event;
};

describe('UploadPanelComponent', () => {
  const file = new File(['%PDF-1.4'], 'a.pdf', { type: 'application/pdf' });

  it('hands up the files that were dropped', async () => {
    const { host, root } = await renderPanel();

    const event = dropEvent([file]);
    root.querySelector('.drop')?.dispatchEvent(event);

    expect(host.picked).toEqual([[file]]);
    expect(event.defaultPrevented).toBe(true); // otherwise the browser would open the PDF
  });

  it('ignores a drop while disabled', async () => {
    const { host, root, fixture } = await renderPanel();
    host.disabled.set(true);
    await fixture.whenStable();

    root.querySelector('.drop')?.dispatchEvent(dropEvent([file]));

    expect(host.picked).toEqual([]);
  });

  it('only asks for PDFs in the file picker', async () => {
    const { root } = await renderPanel();
    const input = root.querySelector('input[type=file]') as HTMLInputElement;

    expect(input.accept).toBe('application/pdf,.pdf');
    expect(input.multiple).toBe(true);
  });

  it('shows each upload as text with its state, progress and a cancel button while it runs', async () => {
    const { host, root, fixture } = await renderPanel();

    host.uploads.set([
      { id: 1, fileName: HOSTILE, state: 'uploading', progress: 0.4, error: null },
      { id: 2, fileName: 'next.pdf', state: 'queued', progress: 0, error: null },
    ]);
    await fixture.whenStable();

    const items = Array.from(root.querySelectorAll('li'));
    expect(items[0].querySelector('.file')?.textContent).toContain(`${HOSTILE} · Uploading 40%`);
    expect(items[0].querySelector('img')).toBeNull();
    expect(items[0].querySelector('mat-progress-bar')?.getAttribute('aria-label')).toBe(
      `Uploading ${HOSTILE}`,
    );
    expect(items[1].querySelector('.file')?.textContent).toContain('Waiting');
    (items[1].querySelector('button') as HTMLButtonElement).click();
    expect(host.cancelled).toEqual([2]);
  });

  it('shows a failure as an alert and lets the user dismiss it', async () => {
    const { host, root, fixture } = await renderPanel();

    host.uploads.set([
      { id: 3, fileName: 'x.pdf', state: 'failed', progress: 0, error: '“x.pdf” is not a PDF.' },
    ]);
    await fixture.whenStable();

    expect(root.querySelector('[role=alert]')?.textContent).toContain('is not a PDF');
    (root.querySelector('li button') as HTMLButtonElement).click();
    expect(host.dismissed).toEqual([3]);
  });
});
