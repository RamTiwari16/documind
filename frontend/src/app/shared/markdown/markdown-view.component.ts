import {
  ChangeDetectionStrategy,
  Component,
  DestroyRef,
  ElementRef,
  computed,
  effect,
  inject,
  input,
  output,
} from '@angular/core';
import { AnswerRenderer } from './answer-renderer';

/**
 * Shows markdown, safely (ADR-014). The text is rendered into a DocumentFragment and swapped in; nothing here uses innerHTML. While an
 * answer streams the text changes with every token, so painting is coalesced to one per animation frame, and a result that arrives after a
 * newer one was asked for is dropped.
 */
@Component({
  selector: 'app-markdown',
  changeDetection: ChangeDetectionStrategy.OnPush,
  host: { '(click)': 'onClick($event)' },
  styles: `
    :host {
      display: block;
      overflow-wrap: anywhere;
    }
    :host ::ng-deep > :first-child {
      margin-top: 0;
    }
    :host ::ng-deep > :last-child {
      margin-bottom: 0;
    }
    :host ::ng-deep table {
      border-collapse: collapse;
      display: block;
      overflow-x: auto;
    }
    :host ::ng-deep th,
    :host ::ng-deep td {
      border: 1px solid var(--mat-sys-outline-variant);
      padding: 0.25rem 0.5rem;
    }
    :host ::ng-deep pre {
      overflow-x: auto;
      padding: 0.5rem;
      background: var(--mat-sys-surface-container);
      border-radius: 0.5rem;
    }
    :host ::ng-deep p.plain {
      white-space: pre-wrap;
    }
    :host ::ng-deep span.host {
      font: var(--mat-sys-label-small);
      color: var(--mat-sys-on-surface-variant);
      /* Text the model wrote (link text with a right-to-left override) must not be able to reorder the destination it is next to. */
      unicode-bidi: isolate;
      direction: ltr;
    }
    :host ::ng-deep blockquote {
      margin-inline: 0;
      padding-inline-start: 0.75rem;
      border-inline-start: 3px solid var(--mat-sys-outline-variant);
    }
    :host ::ng-deep button.cite {
      font: var(--mat-sys-label-small);
      color: var(--mat-sys-primary);
      background: var(--mat-sys-secondary-container);
      border: 0;
      border-radius: 0.5rem;
      padding: 0 0.3rem;
      margin: 0 0.1rem;
      cursor: pointer;
    }
  `,
  template: '',
})
export class MarkdownViewComponent {
  readonly text = input.required<string>();
  /** The numbers of the sources of this answer (`[n]` becomes a button only for these). */
  readonly citations = input<readonly number[]>([]);
  readonly citationSelected = output<number>();

  private readonly host = inject<ElementRef<HTMLElement>>(ElementRef);
  private readonly renderer = inject(AnswerRenderer);
  /**
   * What a repaint depends on is the numbers, not the array that holds them: the parent builds a new array on every change-detection pass,
   * and repainting every finished answer on every streamed token would replace the DOM under the reader (a selection, a click) and cost a
   * parse per answer per frame.
   */
  private readonly citationKey = computed(() => this.citations().join(','));
  private latest = 0;
  private frame: number | null = null;

  constructor() {
    effect(() => {
      this.text();
      this.citationKey();
      this.schedule();
    });

    inject(DestroyRef).onDestroy(() => {
      this.latest++;
      if (this.frame !== null) {
        cancelAnimationFrame(this.frame);
      }
    });
  }

  protected onClick(event: MouseEvent): void {
    const button = (event.target as Element | null)?.closest('button.cite');
    const n = Number(button instanceof HTMLElement ? button.dataset['n'] : NaN);
    if (this.citations().includes(n)) {
      this.citationSelected.emit(n);
    }
  }

  private schedule(): void {
    if (this.frame === null) {
      this.frame = requestAnimationFrame(() => {
        this.frame = null;
        void this.paint();
      });
    }
  }

  private async paint(): Promise<void> {
    const mine = ++this.latest;
    const fragment = await this.renderer.toFragment(this.text(), new Set(this.citations()));
    if (mine === this.latest) {
      this.host.nativeElement.replaceChildren(fragment);
    }
  }
}
