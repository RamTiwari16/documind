import { TestBed } from '@angular/core/testing';
import { provideMarkdown } from 'ngx-markdown';
import { AnswerRenderer } from './answer-renderer';
import { MarkdownViewComponent } from './markdown-view.component';

function render(text: string, citations: number[] = [], unfinished = false) {
  TestBed.configureTestingModule({ providers: [provideMarkdown(), AnswerRenderer] });
  const fixture = TestBed.createComponent(MarkdownViewComponent);
  fixture.componentRef.setInput('text', text);
  fixture.componentRef.setInput('citations', citations);
  fixture.componentRef.setInput('unfinished', unfinished);
  fixture.detectChanges();
  return { fixture, root: fixture.nativeElement as HTMLElement };
}

describe('MarkdownViewComponent', () => {
  beforeEach(() => vi.spyOn(console, 'warn').mockImplementation(() => undefined));

  it('shows markdown as formatted, safe content', async () => {
    const { root } = render('Hello **world**\n\n- one\n- two');

    await vi.waitFor(() => expect(root.querySelector('strong')?.textContent).toBe('world'));
    expect(root.querySelectorAll('li')).toHaveLength(2);
  });

  it('never runs markup the model wrote', async () => {
    const { root } = render(
      'Text <img src=x onerror="window.__pwned=1"> [x](javascript:window.__pwned=1) <script>window.__pwned=1</script>',
    );

    await vi.waitFor(() => expect(root.textContent).toContain('Text'));
    expect(root.querySelector('img, script, a')).toBeNull();
    expect((window as unknown as Record<string, unknown>)['__pwned']).toBeUndefined();
  });

  it('follows the text as it grows, as during streaming', async () => {
    const { fixture, root } = render('The');

    await vi.waitFor(() => expect(root.textContent).toContain('The'));
    fixture.componentRef.setInput('text', 'The answer is **24 days**');
    await vi.waitFor(() => expect(root.querySelector('strong')?.textContent).toBe('24 days'));
  });

  it('shows the latest text when it changes many times in a row (a result for older text must not overwrite it)', async () => {
    const { fixture, root } = render('0');

    for (let i = 1; i <= 50; i++) {
      fixture.componentRef.setInput('text', `text ${i}`);
      fixture.detectChanges();
    }

    await vi.waitFor(() => expect(root.textContent?.trim()).toBe('text 50'));
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(root.textContent?.trim()).toBe('text 50');
  });

  it('does not show a [n] the server sent, and shows one it did not send', async () => {
    const { root } = render('Leave is 24 days [1] and [9].', [1]);

    await vi.waitFor(() => expect(root.textContent).toContain('Leave is 24 days'));
    expect(root.textContent?.trim()).toBe('Leave is 24 days and [9].');
    expect(root.querySelector('button')).toBeNull();
  });

  it('hides every marker while the answer is still arriving, and shows the finished text when it is done', async () => {
    const { fixture, root } = render('Leave is 24 days [1] and [', [], true);

    await vi.waitFor(() => expect(root.textContent).toContain('Leave is 24 days'));
    expect(root.textContent?.trim()).toBe('Leave is 24 days and');

    fixture.componentRef.setInput('text', 'Leave is 24 days [1] and carries over [2].');
    fixture.componentRef.setInput('citations', [1, 2]);
    fixture.componentRef.setInput('unfinished', false);
    fixture.detectChanges();

    await vi.waitFor(() => expect(root.textContent).toContain('carries over'));
    expect(root.textContent?.trim()).toBe('Leave is 24 days and carries over.');
  });

  it('stops painting when it is destroyed', async () => {
    const { fixture, root } = render('First');
    fixture.destroy();

    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(root.textContent).toBe('');
  });

  it('does not repaint when the citations are the same numbers in a new array (the parent builds a new array on every pass)', async () => {
    const { fixture, root } = render('Answer [1]', [1]);
    await vi.waitFor(() => expect(root.textContent?.trim()).toBe('Answer'));
    const toFragment = vi.spyOn(TestBed.inject(AnswerRenderer), 'toFragment');

    for (let i = 0; i < 10; i++) {
      fixture.componentRef.setInput('citations', [1]);
      fixture.detectChanges();
    }
    await new Promise((resolve) => setTimeout(resolve, 60));

    expect(toFragment).not.toHaveBeenCalled();

    fixture.componentRef.setInput('citations', [1, 2]); // a real change does repaint
    fixture.detectChanges();
    await vi.waitFor(() => expect(toFragment).toHaveBeenCalledTimes(1));
  });
});
