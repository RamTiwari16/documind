/** What the status line of a streaming answer needs: fixed words and a coarse state. Never a string that came from the server. */
export interface ToolStatusView {
  readonly label: string;
  readonly outcome: 'running' | 'done' | 'failed';
}

interface ToolWords {
  /** The call is running. */
  readonly running: string;
  /** The call finished (`ok`). */
  readonly ok: string;
  /** The call was refused (`denied`) or failed (`error`). */
  readonly failed: string;
}

/**
 * The words for each tool the AI service can use (spec 4.5 and 5.2). The `tool` event carries a name and a status that come from the
 * server (a model picked the name), so they are only ever used as keys into this table: the text on the screen is written here.
 */
export const TOOL_LABELS: Readonly<Record<string, ToolWords>> = {
  list_my_folders: {
    running: 'Checking your folders',
    ok: 'Checked your folders',
    failed: 'Could not check your folders',
  },
  search_files: {
    running: 'Searching your files',
    ok: 'Searched your files',
    failed: 'Could not search your files',
  },
  get_document_info: {
    running: 'Reading document details',
    ok: 'Read document details',
    failed: 'Could not read document details',
  },
  summarize_document: {
    running: 'Summarising a document',
    ok: 'Summarised a document',
    failed: 'Could not summarise a document',
  },
  get_audit_stats: {
    running: 'Checking audit statistics',
    ok: 'Checked audit statistics',
    failed: 'Could not check audit statistics',
  },
};

const GENERIC = 'Using a tool';
const GENERIC_FAILED = 'A tool could not be completed';

/** One `tool` event to the status line. An unknown tool or status gets a generic fixed label and is never echoed. */
export function toolStatusOf(name: string, status: string): ToolStatusView {
  const words = Object.hasOwn(TOOL_LABELS, name) ? TOOL_LABELS[name] : undefined;
  const failed = status === 'denied' || status === 'error';

  if (words === undefined) {
    return failed
      ? { label: GENERIC_FAILED, outcome: 'failed' }
      : { label: GENERIC, outcome: status === 'ok' ? 'done' : 'running' };
  }

  switch (status) {
    case 'running':
      return { label: words.running, outcome: 'running' };
    case 'ok':
      return { label: words.ok, outcome: 'done' };
    case 'denied':
    case 'error':
      return { label: words.failed, outcome: 'failed' };
    default:
      return { label: GENERIC, outcome: 'running' };
  }
}
