import { ChangeDetectionStrategy, Component, computed, input } from '@angular/core';
import type { Role } from '../../../shared/api/models';

const LANGUAGES: Readonly<Record<string, string>> = {
  en: 'English',
  hi: 'Hindi',
};

/**
 * What the assistant is told about the person: name, role, department and language, and nothing else. There is deliberately no input for an
 * e-mail address, so none can be shown here. Every value is interpolated as text.
 */
@Component({
  selector: 'app-about-you',
  changeDetection: ChangeDetectionStrategy.OnPush,
  styles: `
    dl {
      display: grid;
      grid-template-columns: auto minmax(0, 1fr);
      gap: 0.6rem 1rem;
      margin: 0;
    }
    dt {
      color: var(--dm-muted);
      font-size: 0.8125rem;
    }
    dd {
      margin: 0;
      font-size: 0.875rem;
      font-weight: 600;
      overflow-wrap: anywhere;
    }
  `,
  template: `
    <dl>
      <dt>Name</dt>
      <dd>{{ name() }}</dd>
      <dt>Role</dt>
      <dd>{{ role() }}</dd>
      <dt>Department</dt>
      <dd>{{ departmentText() }}</dd>
      <dt>Language</dt>
      <dd>{{ languageText() }}</dd>
    </dl>
  `,
})
export class AboutYouComponent {
  readonly name = input.required<string>();
  readonly role = input.required<Role>();
  readonly department = input.required<string>();
  /** The code the server keeps (`en`, `hi`). */
  readonly language = input.required<string>();

  protected readonly departmentText = computed(() => {
    const department = this.department().trim();
    return department === '' ? 'No department' : department;
  });
  protected readonly languageText = computed(() => {
    const code = this.language();
    // Own keys only: a code such as "constructor" must not find something on the prototype.
    return Object.hasOwn(LANGUAGES, code) ? LANGUAGES[code] : code;
  });
}
