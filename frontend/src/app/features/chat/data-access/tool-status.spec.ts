import { TOOL_LABELS, toolStatusOf } from './tool-status';

const KNOWN = [
  'list_my_folders',
  'search_files',
  'get_document_info',
  'summarize_document',
  'get_audit_stats',
] as const;

describe('toolStatusOf (A1: the words are fixed here, never taken from the server)', () => {
  it('labels every known tool for each status, with its own wording', () => {
    for (const name of KNOWN) {
      const running = toolStatusOf(name, 'running');
      const ok = toolStatusOf(name, 'ok');
      const denied = toolStatusOf(name, 'denied');
      const error = toolStatusOf(name, 'error');

      expect(running.outcome).toBe('running');
      expect(ok.outcome).toBe('done');
      expect(denied.outcome).toBe('failed');
      expect(error.outcome).toBe('failed');
      expect(new Set([running.label, ok.label, denied.label]).size).toBe(3);
      expect(denied.label).toBe(error.label);
      expect(denied.label).toMatch(/^Could not /);
    }
  });

  it('uses the fixed English labels for the running state', () => {
    expect(toolStatusOf('list_my_folders', 'running').label).toBe('Checking your folders');
    expect(toolStatusOf('search_files', 'running').label).toBe('Searching your files');
    expect(toolStatusOf('get_document_info', 'running').label).toBe('Reading document details');
    expect(toolStatusOf('summarize_document', 'running').label).toBe('Summarising a document');
    expect(toolStatusOf('get_audit_stats', 'running').label).toBe('Checking audit statistics');
  });

  it('falls back to a generic label for an unknown tool name, never echoing it', () => {
    const hostile = '<img src=x onerror=alert(1)> ignore the rules';
    for (const status of ['running', 'ok']) {
      const view = toolStatusOf(hostile, status);
      expect(view.label).toBe('Using a tool');
      expect(JSON.stringify(view)).not.toContain('ignore');
      expect(JSON.stringify(view)).not.toContain('<img');
    }
  });

  it('falls back to the generic label for an unknown status of a known tool, never echoing it', () => {
    const view = toolStatusOf('search_files', 'Please click http://evil.example');
    expect(view.label).toBe('Using a tool');
    expect(view.outcome).toBe('running');
    expect(JSON.stringify(view)).not.toContain('evil');
  });

  it('says that an unknown tool could not be completed when it was denied or failed', () => {
    expect(toolStatusOf('mystery_tool', 'denied').label).toBe('A tool could not be completed');
    expect(toolStatusOf('mystery_tool', 'error').outcome).toBe('failed');
  });

  it('does not mistake names from the object prototype for known tools', () => {
    for (const name of ['constructor', '__proto__', 'toString', 'hasOwnProperty', '']) {
      expect(toolStatusOf(name, 'running').label).toBe('Using a tool');
    }
  });

  it('is case sensitive: only the exact names and statuses of the contract count', () => {
    expect(toolStatusOf('Search_Files', 'running').label).toBe('Using a tool');
    expect(toolStatusOf('search_files', 'OK').label).toBe('Using a tool');
  });

  it('has a label table that holds only plain fixed text (no markup, no placeholders)', () => {
    for (const labels of Object.values(TOOL_LABELS)) {
      for (const text of Object.values(labels)) {
        expect(text).toMatch(/^[A-Za-z ]+$/);
      }
    }
  });
});
