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
  const email = () => root.querySelector('input[type=email]') as HTMLInputElement;
  const password = () => root.querySelector('input[type=password]') as HTMLInputElement;
  const type = async (input: HTMLInputElement, value: string) => {
    input.value = value;
    input.dispatchEvent(new Event('input'));
    await fixture.whenStable();
  };
  const submit = async () => {
    (root.querySelector('button[type=submit]') as HTMLButtonElement).click();
    await fixture.whenStable();
  };
  return { fixture, root, host: fixture.componentInstance, email, password, type, submit };
}

describe('LoginFormComponent', () => {
  it('emits the credentials of a valid form', async () => {
    const { host, email, password, type, submit } = await render();

    await type(email(), 'ada@example.test');
    await type(password(), 'a long password');
    await submit();

    expect(host.sent).toEqual([{ email: 'ada@example.test', password: 'a long password' }]);
  });

  it('emits nothing and says what is missing when the form is empty', async () => {
    const { host, root, submit } = await render();

    await submit();

    expect(host.sent).toEqual([]);
    expect(root.textContent).toContain('Enter your email address.');
    expect(root.textContent).toContain('Enter your password.');
  });

  it('refuses a malformed email address', async () => {
    const { host, root, email, password, type, submit } = await render();

    await type(email(), 'not-an-email');
    await type(password(), 'x');
    await submit();

    expect(host.sent).toEqual([]);
    expect(root.textContent).toContain('does not look like an email address');
  });

  it('does not send a second time while it is busy', async () => {
    const { host, fixture, email, password, type, root } = await render();
    await type(email(), 'ada@example.test');
    await type(password(), 'pw');

    host.busy.set(true);
    await fixture.whenStable();
    (root.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await fixture.whenStable();

    expect(host.sent).toEqual([]);
    expect((root.querySelector('button[type=submit]') as HTMLButtonElement).disabled).toBe(true);
    expect(root.querySelector('mat-progress-bar')).not.toBeNull();
  });

  it('does not send while it is waiting for something else (the previous sign-out), and does not claim a sign-in is under way', async () => {
    const { host, fixture, email, password, type, root } = await render();
    await type(email(), 'ada@example.test');
    await type(password(), 'pw');

    host.waiting.set(true);
    await fixture.whenStable();
    (root.querySelector('form') as HTMLFormElement).dispatchEvent(new Event('submit'));
    await fixture.whenStable();

    expect(host.sent).toEqual([]);
    expect((root.querySelector('button[type=submit]') as HTMLButtonElement).disabled).toBe(true);
    expect(root.querySelector('mat-progress-bar')).toBeNull();
  });

  it('shows the error as an alert and clears the password, keeping the email', async () => {
    const { host, fixture, root, email, password, type } = await render();
    await type(email(), 'ada@example.test');
    await type(password(), 'wrong');

    host.error.set('The email or password is not correct.');
    await fixture.whenStable();

    expect(root.querySelector('[role=alert]')?.textContent).toContain('not correct');
    expect(password().value).toBe('');
    expect(email().value).toBe('ada@example.test');
  });

  it('uses the browser hints for password managers and never shows the password as text', async () => {
    const { email, password } = await render();

    expect(email().autocomplete).toBe('username');
    expect(password().autocomplete).toBe('current-password');
    expect(password().type).toBe('password');
  });
});
