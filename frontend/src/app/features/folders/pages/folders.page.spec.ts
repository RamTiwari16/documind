import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { errorInterceptor } from '../../../core/http/error.interceptor';
import type { FolderSummary, Role } from '../../../shared/api/models';
import { CURRENT_ROLE } from '../../../shared/auth/current-role';
import { FoldersPage } from './folders.page';

const HOSTILE = '<img src=x onerror="window.__pwned=true">';
const folders: FolderSummary[] = [
  { id: 'f1', name: 'Public Circulars', description: 'For everyone', canWrite: false },
  { id: 'f2', name: HOSTILE, description: HOSTILE, canWrite: true },
];

async function render(role: Role, response: FolderSummary[] | 'fail' = folders) {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(withInterceptors([errorInterceptor])),
      provideHttpClientTesting(),
      provideRouter([]),
      { provide: CURRENT_ROLE, useValue: signal<Role | null>(role).asReadonly() },
    ],
  });
  const fixture = TestBed.createComponent(FoldersPage);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  const request = http.expectOne('/api/folders');
  if (response === 'fail') {
    request.flush(
      { detail: 'Folders are unavailable.' },
      { status: 503, statusText: 'Unavailable' },
    );
  } else {
    request.flush(response);
  }
  await fixture.whenStable();
  return { fixture, root: fixture.nativeElement as HTMLElement, http };
}

describe('FoldersPage', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    delete (window as unknown as Record<string, unknown>)['__pwned'];
  });

  it('lists the folders with links and whether the user can upload', async () => {
    const { root } = await render('Manager');

    const links = Array.from(root.querySelectorAll('app-folder-list a')) as HTMLAnchorElement[];
    const circulars = links.find((a) => a.getAttribute('href') === '/folders/f1');
    expect(circulars?.textContent).toBe('Public Circulars');
    expect(root.textContent).toContain('Read only');
    expect(root.textContent).toContain('You can upload');
  });

  it('shows a hostile folder name and description as text (A11)', async () => {
    const { root } = await render('Manager');

    expect(root.querySelector('app-folder-list img')).toBeNull();
    expect(root.querySelector('app-folder-list')?.textContent).toContain(HOSTILE);
    expect((window as unknown as Record<string, unknown>)['__pwned']).toBeUndefined();
  });

  it('says so when there are no folders, and tells the user what to do', async () => {
    const { root } = await render('Viewer', []);

    expect(root.querySelector('app-empty-state h2')?.textContent).toBe('No folders yet');
    expect(root.textContent).toContain('administrator');
  });

  it('shows the server message when the folders cannot be loaded (and not the empty state)', async () => {
    const { root } = await render('Viewer', 'fail');

    expect(root.querySelector('[role=alert]')?.textContent).toContain('Folders are unavailable.');
    expect(root.querySelector('app-empty-state')).toBeNull();
  });

  it('offers an Admin the new-folder form and creates a folder', async () => {
    const { fixture, root, http } = await render('Admin');
    const input = root.querySelector('app-folder-create-form input') as HTMLInputElement;

    input.value = 'Legal';
    input.dispatchEvent(new Event('input'));
    (root.querySelector('app-folder-create-form button[type=submit]') as HTMLButtonElement).click();
    await fixture.whenStable();
    const request = http.expectOne((r) => r.method === 'POST');
    expect(request.request.body).toEqual({ name: 'Legal', description: '' });
    request.flush(
      { id: 'f3', name: 'Legal', description: '', canWrite: true },
      { status: 201, statusText: 'Created' },
    );
    await fixture.whenStable();

    expect(root.textContent).toContain('Legal');
    expect((root.querySelector('app-folder-create-form input') as HTMLInputElement).value).toBe('');
  });

  it.each<Role>(['Viewer', 'Manager'])(
    'does not show a %s the new-folder form (the API would answer 403 anyway)',
    async (role) => {
      const { root } = await render(role);

      expect(root.querySelector('app-folder-create-form')).toBeNull();
    },
  );

  it('does not send an empty folder name', async () => {
    const { fixture, root } = await render('Admin');

    (root.querySelector('app-folder-create-form button[type=submit]') as HTMLButtonElement).click();
    await fixture.whenStable();

    expect(root.textContent).toContain('Enter a name for the folder.');
  });

  it('counts the folders and the ones the person may upload to, with a bar for each share', async () => {
    const { root } = await render('Manager');

    const tiles = Array.from(root.querySelectorAll('.dm-stat')).map((tile) => [
      tile.querySelector('.dm-caption')?.textContent?.trim(),
      tile.querySelector('b')?.textContent?.trim(),
      tile.querySelector<HTMLElement>('.dm-bar i')?.style.getPropertyValue('--share'),
    ]);
    expect(tiles).toEqual([
      ['Folders', '2', '100'],
      ['You can upload to', '1', '50'],
    ]);
  });

  it('draws each folder as a card with one link and a chip that says what the person may do', async () => {
    const { root } = await render('Manager');

    const cards = Array.from(root.querySelectorAll('app-folder-list li'));
    expect(cards).toHaveLength(2);
    expect(cards.every((card) => card.querySelectorAll('a').length === 1)).toBe(true);
    expect(
      cards.map((card) => [
        card.querySelector('.dm-chip')?.textContent?.trim(),
        card.querySelector('.dm-chip')?.getAttribute('data-tone'),
      ]),
    ).toEqual([
      ['You can upload', 'ok'], // the store sorts by name: "<img…" comes before "Public Circulars"
      ['Read only', null],
    ]);
    expect(cards[0].querySelector('.icon')?.getAttribute('aria-hidden')).toBe('true');
  });

  it('puts the cards in the order they came, each starting a little after the one before (capped at the tenth)', async () => {
    const many = Array.from({ length: 14 }, (_, i) => ({
      id: `f${i}`,
      name: `Folder ${i}`,
      description: '',
      canWrite: false,
    }));
    const { root } = await render('Viewer', many);

    const places = Array.from(root.querySelectorAll<HTMLElement>('app-folder-list li')).map((li) =>
      li.style.getPropertyValue('--i'),
    );
    expect(places.slice(0, 3)).toEqual(['0', '1', '2']);
    expect(places.slice(10)).toEqual(['10', '10', '10', '10']);
  });
});
