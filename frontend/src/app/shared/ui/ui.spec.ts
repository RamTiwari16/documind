import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { MatDialog } from '@angular/material/dialog';
import { firstValueFrom } from 'rxjs';
import { ConfirmData, confirm } from './confirm-dialog.component';
import { EmptyStateComponent } from './empty-state.component';
import { IconComponent } from './icon.component';
import { PagerComponent } from './pager.component';

const HOSTILE = '<img src=x onerror="window.__pwned=true">.pdf';

describe('confirm dialog', () => {
  const data: ConfirmData = {
    title: 'Delete this document?',
    message: `“${HOSTILE}” will be removed.`,
    confirmLabel: 'Delete',
  };

  afterEach(() => {
    TestBed.inject(MatDialog).closeAll();
    delete (window as unknown as Record<string, unknown>)['__pwned'];
  });

  it('shows a file name as text, never as markup', async () => {
    const answer = firstValueFrom(confirm(TestBed.inject(MatDialog), data));
    await new Promise((resolve) => setTimeout(resolve));
    const content = document.querySelector('mat-dialog-content') as HTMLElement;

    expect(content.textContent).toContain(HOSTILE);
    expect(content.querySelector('img')).toBeNull();
    expect((window as unknown as Record<string, unknown>)['__pwned']).toBeUndefined();

    (document.querySelector('button[mat-button]') as HTMLButtonElement).click();
    expect(await answer).toBe(false);
  });

  it('answers true only when the user confirms', async () => {
    const answer = firstValueFrom(confirm(TestBed.inject(MatDialog), data));
    await new Promise((resolve) => setTimeout(resolve));

    const buttons = Array.from(
      document.querySelectorAll('mat-dialog-actions button'),
    ) as HTMLButtonElement[];
    expect(buttons.map((b) => b.textContent?.trim())).toEqual(['Cancel', 'Delete']);
    buttons[1].click();

    expect(await answer).toBe(true);
  });

  it('treats closing it any other way as no', async () => {
    const dialog = TestBed.inject(MatDialog);
    const answer = firstValueFrom(confirm(dialog, data));
    await new Promise((resolve) => setTimeout(resolve));

    dialog.closeAll();

    expect(await answer).toBe(false);
  });
});

describe('EmptyStateComponent', () => {
  @Component({
    imports: [EmptyStateComponent],
    template: `<app-empty-state title="No folders yet" hint="Ask an administrator for access."
      ><button>Create</button></app-empty-state
    >`,
  })
  class Host {}

  it('shows the title, the hint and the projected action', async () => {
    const fixture = TestBed.createComponent(Host);
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;

    expect(root.querySelector('h2')?.textContent).toBe('No folders yet');
    expect(root.querySelector('p')?.textContent).toBe('Ask an administrator for access.');
    expect(root.querySelector('button')?.textContent).toBe('Create');
  });
});

describe('IconComponent', () => {
  @Component({ imports: [IconComponent], template: `<app-icon name="send" />` })
  class Host {}

  it('draws a decorative inline SVG that screen readers skip', async () => {
    const fixture = TestBed.createComponent(Host);
    await fixture.whenStable();
    const svg = (fixture.nativeElement as HTMLElement).querySelector('svg') as SVGElement;

    expect(svg.getAttribute('aria-hidden')).toBe('true');
    expect(svg.querySelector('path')?.getAttribute('d')).toMatch(/^M2\.01 21/);
  });
});

describe('PagerComponent', () => {
  @Component({
    imports: [PagerComponent],
    template: `<app-pager
      [page]="page()"
      [pageCount]="count()"
      (pageChange)="requested.push($event)"
    />`,
  })
  class PagerHost {
    readonly page = signal(2);
    readonly count = signal(5);
    readonly requested: number[] = [];
  }

  async function render() {
    const fixture = TestBed.createComponent(PagerHost);
    await fixture.whenStable();
    const root = fixture.nativeElement as HTMLElement;
    const buttons = () => Array.from(root.querySelectorAll('button')) as HTMLButtonElement[];
    return { fixture, host: fixture.componentInstance, root, buttons };
  }

  it('says where the reader is and asks for the neighbouring pages', async () => {
    const { host, root, buttons } = await render();

    expect(root.textContent).toContain('Page 2 of 5');
    buttons()[0].click();
    buttons()[1].click();

    expect(host.requested).toEqual([1, 3]);
  });

  it('cannot go before the first or past the last page', async () => {
    const { host, fixture, buttons } = await render();

    host.page.set(1);
    await fixture.whenStable();
    expect(buttons()[0].disabled).toBe(true);
    expect(buttons()[1].disabled).toBe(false);

    host.page.set(5);
    await fixture.whenStable();
    expect(buttons()[0].disabled).toBe(false);
    expect(buttons()[1].disabled).toBe(true);
  });
});
