import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { LoginCredentials, LoginFormComponent } from './login-form.component';

@Component({
  imports: [LoginFormComponent],
  template: `<app-login-form
    [busy]="busy()"
    [waiting]="waiting()"
    [error]="error()"
    (submitted)="sent.push($event)"
  />`,
})
class Host {
  readonly busy = signal(false);
  readonly waiting = signal(false);
  readonly error = signal<string | null>(null);
  readonly sent: LoginCredentials[] = [];
}

async function render() {
  const fixture = TestBed.createComponent(Host);
  await fixture.whenStable();
  const root = fixture.nativeElement as HTMLElement;
  const email = () => root.querySelector('input[aria-label=Email]') as HTMLInputElement;
  const password = () => root.querySelector('input[aria-label=Password]') as HTMLInputElement;
  const heading = () => root.querySelector('h1')?.textContent?.trim();
  const type = async (input: HTMLInputElement, value: string) => {
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await fixture.whenStable();
  };
  const press = async (selector: string) => {
    (root.querySelector(selector) as HTMLButtonElement).click();
    await fixture.whenStable();
  };
  /** The form's own submit event: Enter in a field, or the arrow on the password step. */
  const submitForm = async () => {
    (root.querySelector('form') as HTMLFormElement).dispatchEvent(
      new Event('submit', { cancelable: true }),
    );
    await fixture.whenStable();
  };
  const next = () => press('button[aria-label="Continue with email"]');
  /** The email, Continue, and now the password step is showing. */
  const toPasswordStep = async (address = 'ada@example.test') => {
    await type(email(), address);
    await next();
  };
  return {
    fixture,
    root,
    host: fixture.componentInstance,
    email,
    password,
    heading,
    type,
    press,
    next,
    submitForm,
    toPasswordStep,
  };
}

const showing = (root: HTMLElement, selector: string) =>
  Array.from(root.querySelectorAll(selector)).filter((e) => e.classList.contains('show'));

describe('LoginFormComponent', () => {
  it('starts at the email step: a welcome, the email field, and no password field yet', async () => {
    const { root, email, heading } = await render();

    expect(heading()).toBe('Welcome back');
    expect(email()).not.toBeNull();
    expect(root.querySelector('input[aria-label=Password]')).toBeNull();
    expect(root.querySelector('.back')).toBeNull();
    expect(root.querySelector('[role=alert]')).toBeNull();
  });

  it('offers the arrow to go on only for an email address that could be one (and keeps it out of reach until then)', async () => {
    const { root, email, type } = await render();
    const end = () => root.querySelector('.end') as HTMLElement;
    expect(showing(root, '.end')).toHaveLength(0);
    expect(end().hasAttribute('inert')).toBe(true);

    await type(email(), 'not-an-email');
    expect(showing(root, '.end')).toHaveLength(0);
    expect(end().hasAttribute('inert')).toBe(true);

    await type(email(), 'ada@example.test');
    expect(showing(root, '.end')).toHaveLength(1);
    expect(end().hasAttribute('inert')).toBe(false);
  });

  it('goes to the password step with the email still showing and editable, and puts the cursor in the password field', async () => {
    const { root, email, password, heading, toPasswordStep, host } = await render();

    await toPasswordStep();

    expect(heading()).toBe('Enter your password');
    expect(email().value).toBe('ada@example.test');
    expect(email().readOnly).toBe(false);
    expect(password()).not.toBeNull();
    expect(document.activeElement).toBe(password());
    expect(root.querySelector('.back')?.textContent).toContain('Go back');
    expect(host.sent).toEqual([]); // moving on is not signing in
  });

  it('goes on with Enter in the email field, and says what is wrong when it cannot (nothing is sent either way)', async () => {
    const { host, root, email, password, heading, type, submitForm } = await render();

    await submitForm(); // Enter with nothing typed
    expect(root.querySelector('[role=alert]')?.textContent).toContain('Enter your email address.');
    expect(heading()).toBe('Welcome back');

    await type(email(), 'not-an-email');
    expect(root.querySelector('[role=alert]')).toBeNull(); // typing again clears the complaint
    await submitForm();
    expect(root.querySelector('[role=alert]')?.textContent).toContain(
      'does not look like an email address',
    );

    await type(email(), 'ada@example.test');
    await submitForm();
    expect(heading()).toBe('Enter your password');
    expect(password()).not.toBeNull();
    expect(root.querySelector('[role=alert]')).toBeNull();
    expect(host.sent).toEqual([]);
  });

  it('emits the credentials from the password step', async () => {
    const { host, password, type, toPasswordStep, submitForm } = await render();

    await toPasswordStep();
    await type(password(), 'a long password');
    await submitForm();

    expect(host.sent).toEqual([{ email: 'ada@example.test', password: 'a long password' }]);
  });

  it('shows the sign-in arrow only once there is a password, and says "Enter your password." if it is tried without one', async () => {
    const { host, root, password, type, toPasswordStep, submitForm } = await render();
    await toPasswordStep();
    const submit = () => root.querySelector('button[type=submit]') as HTMLButtonElement;
    expect(submit().getAttribute('aria-label')).toBe('Sign in');
    expect(submit().closest('.end')?.classList.contains('show')).toBe(false);
    expect(submit().closest('.end')?.hasAttribute('inert')).toBe(true);

    await submitForm(); // Enter with an empty password
    expect(host.sent).toEqual([]);
    expect(root.querySelector('[role=alert]')?.textContent).toContain('Enter your password.');

    await type(password(), 'x');
    expect(submit().closest('.end')?.classList.contains('show')).toBe(true);
    expect(submit().closest('.end')?.hasAttribute('inert')).toBe(false);
    expect(root.querySelector('[role=alert]')).toBeNull();
  });

  it('does not send an email that was made invalid on the password step', async () => {
    const { host, root, email, password, type, toPasswordStep, submitForm } = await render();
    await toPasswordStep();
    await type(password(), 'pw');

    await type(email(), 'broken');
    await submitForm();

    expect(host.sent).toEqual([]);
    expect(root.querySelector('[role=alert]')?.textContent).toContain(
      'does not look like an email address',
    );
  });

  it('goes back to the email step with the email kept, the password dropped and hidden again, and the cursor in the email field', async () => {
    const { root, email, password, heading, type, press, toPasswordStep } = await render();
    await toPasswordStep();
    await type(password(), 'secret');
    await press('button[aria-label="Show password"]');
    expect(password().type).toBe('text');

    await press('.back');

    expect(heading()).toBe('Welcome back');
    expect(email().value).toBe('ada@example.test');
    expect(root.querySelector('input[aria-label=Password]')).toBeNull();
    expect(document.activeElement).toBe(email());

    await toPasswordStep();
    expect(password().value).toBe(''); // not remembered
    expect(password().type).toBe('password'); // and not left showing
  });

  it('lets the person look at the password they typed, and hide it again: one label, and the pressed state says which (a changing label as well would read "Hide password, pressed")', async () => {
    const { root, password, type, press, toPasswordStep } = await render();
    await toPasswordStep();
    await type(password(), 'secret');
    const eye = () => root.querySelector('button.eye') as HTMLButtonElement;
    expect(password().type).toBe('password');
    expect(eye().getAttribute('aria-label')).toBe('Show password');
    expect(eye().getAttribute('aria-pressed')).toBe('false');

    await press('button.eye');
    expect(password().type).toBe('text');
    expect(eye().getAttribute('aria-label')).toBe('Show password');
    expect(eye().getAttribute('aria-pressed')).toBe('true');

    await press('button.eye');
    expect(password().type).toBe('password');
  });

  it('does not send while it is busy, and locks its fields', async () => {
    const { host, fixture, password, type, toPasswordStep, submitForm, root } = await render();
    await toPasswordStep();
    await type(password(), 'pw');

    host.busy.set(true);
    await fixture.whenStable();
    await submitForm();

    expect(host.sent).toEqual([]);
    expect((root.querySelector('fieldset') as HTMLFieldSetElement).disabled).toBe(true);
  });

  it('does not send while it is waiting for something else (the previous sign-out), and does not lock the fields as if a sign-in were under way', async () => {
    const { host, fixture, password, type, toPasswordStep, submitForm, root } = await render();
    await toPasswordStep();
    await type(password(), 'pw');

    host.waiting.set(true);
    await fixture.whenStable();
    await submitForm();

    expect(host.sent).toEqual([]);
    expect((root.querySelector('button[type=submit]') as HTMLButtonElement).disabled).toBe(true);
    expect((root.querySelector('fieldset') as HTMLFieldSetElement).disabled).toBe(false);
  });

  it('shows a refused sign-in as one alert, clears the password and hides it, keeps the email, and puts the cursor back in the password field', async () => {
    const { host, fixture, root, email, password, type, press, toPasswordStep } = await render();
    await toPasswordStep();
    await type(password(), 'wrong');
    await press('button.eye');
    expect(password().type).toBe('text');

    host.error.set('The email or password is not correct.');
    await fixture.whenStable();

    expect(root.querySelectorAll('[role=alert]')).toHaveLength(1);
    expect(root.querySelector('[role=alert]')?.textContent).toContain('not correct');
    expect(password().value).toBe('');
    expect(password().type).toBe('password');
    expect(email().value).toBe('ada@example.test');
    expect(document.activeElement).toBe(password());
  });

  it("says one thing at a time: what is wrong now beats the server's answer to an earlier try", async () => {
    const { host, fixture, root, password, type, toPasswordStep, submitForm } = await render();
    await toPasswordStep();
    await type(password(), 'wrong');
    host.error.set('The email or password is not correct.');
    await fixture.whenStable();
    expect(root.querySelectorAll('[role=alert]')).toHaveLength(1);

    await submitForm(); // Enter on the emptied password field
    const alerts = Array.from(root.querySelectorAll('[role=alert]'));

    expect(alerts.map((a) => a.textContent?.trim())).toEqual(['Enter your password.']);
  });

  it("drops the server's answer to the last try once the person types again, and when they go back", async () => {
    const { host, fixture, root, password, type, press, toPasswordStep } = await render();
    await toPasswordStep();
    await type(password(), 'wrong');
    host.error.set('The email or password is not correct.');
    await fixture.whenStable();
    expect(root.querySelector('[role=alert]')?.textContent).toContain('not correct');

    await type(password(), 'a second try');
    expect(root.querySelector('[role=alert]')).toBeNull();

    // A new refusal is shown again, and going back (to the email step) does not leave it under the email field.
    host.error.set(null);
    await fixture.whenStable();
    host.error.set('The email or password is not correct.');
    await fixture.whenStable();
    expect(root.querySelector('[role=alert]')?.textContent).toContain('not correct');
    await press('.back');
    expect(root.querySelector('[role=alert]')).toBeNull();
  });

  it('goes on from the email while the previous sign-out finishes (only the sign-in itself waits)', async () => {
    const { host, fixture, heading, email, type, submitForm, next } = await render();
    host.waiting.set(true);
    await fixture.whenStable();
    await type(email(), 'ada@example.test');

    await submitForm(); // Enter in the email field

    expect(heading()).toBe('Enter your password');
    expect(host.sent).toEqual([]);
    await next(); // the arrow is the same step, and harmless
    expect(heading()).toBe('Enter your password');
  });

  it('hides a password that was being shown as soon as it is sent (the card that follows only dims the page)', async () => {
    const { host, password, type, press, toPasswordStep, submitForm } = await render();
    await toPasswordStep();
    await type(password(), 'secret');
    await press('button.eye');
    expect(password().type).toBe('text');

    await submitForm();

    expect(host.sent).toEqual([{ email: 'ada@example.test', password: 'secret' }]);
    expect(password().type).toBe('password');
  });

  it('asks the keyboard not to capitalise, correct or spell-check the email or the password (a phone would capitalise the first letter of a password that was being shown)', async () => {
    const { email, password, toPasswordStep } = await render();
    await toPasswordStep();

    for (const field of [email(), password()]) {
      expect(field.getAttribute('autocapitalize')).toBe('off');
      expect(field.getAttribute('autocorrect')).toBe('off');
      expect(field.getAttribute('spellcheck')).toBe('false');
    }
  });

  it('uses the browser hints for password managers, with the email still beside the password, and never shows the password as text by itself', async () => {
    const { email, password, toPasswordStep } = await render();
    expect(email().autocomplete).toBe('username');
    expect(email().type).toBe('email');

    await toPasswordStep();

    expect(email().autocomplete).toBe('username');
    expect(password().autocomplete).toBe('current-password');
    expect(password().type).toBe('password');
  });
});
