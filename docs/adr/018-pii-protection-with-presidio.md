# ADR-018: PII protection with Presidio (and why audit stays text-free)

- Status: Accepted (M5 merged into `main` locally, 2026-11-24). Point 10 (audit stays text-free) departs from the wording of spec component 19 and is **awaiting the owner's confirmation**.
- Date: 2026-11-20
- Milestone: M5

## Context

Spec component 15 asks for Presidio with India recognisers (Aadhaar, PAN), e-mail and phone; masking in logs, audit and answers (configurable); questions
scanned; no PII in memories. ADR-012 said the full masked question and answer would be added to the audit row "with PII masking in M5".

## Decision

1. **Presidio analyzer 2.2.366 with a blank spaCy pipeline.** No language model is downloaded: the pattern recognisers only need tokens. A spike showed it
   builds in about 0.3 s and answers in about 1 ms. Four recognisers: e-mail, phone, `IN_AADHAAR` (Verhoeff-checked) and `IN_PAN`; score threshold 0.4. There is
   no `presidio-anonymizer` (replacing spans is a few lines). It sits behind `adapters/pii/base.py` (`PiiDetector`); `core/` and `services/` never import it.
2. **Three corrections to plain Presidio, each pinned by a test.** A spaced phone number next to a citation marker (`98765 43210 [1]`) is missed, so
   `[n]` markers are blanked with spaces before analysing; a bare 10-digit amount is read as a phone number, so a phone span is kept only if it starts with
   `+` or its national number starts with 6 to 9; a GUID tail can pass the Aadhaar checksum, so an Aadhaar span next to hyphen-joined characters is dropped.
   The e-mail recogniser validates with an offline `tldextract` (no list download, no cache file).
3. **Known false positive:** an amount of ten digits starting with 6 to 9 looks exactly like an Indian mobile number and is masked. Accepted.
4. **Masks** are `‹AADHAAR›`, `‹PAN›`, `‹EMAIL›`, `‹PHONE›`: no brackets or angle brackets, which mean something to the markdown and HTML filters.
5. **Answers.** After the output filter, a streaming masker holds text back to a sentence end or a newline (force-flushing after 600 characters, never inside a
   detected value) and masks the released text, so the same text gives the same output however it is cut. `PII_MASK_ANSWERS` (default true). While it is on,
   tokens arrive a sentence at a time.
6. **Questions** are scanned and flagged (`input_pii_detected`), never masked and never logged: a lookup by PAN must still work, and the user typed it.
7. **Logs.** In the AI service's API process a logging filter masks the message and the exception text of every record; if the detector fails the line is withheld (fail closed). **This covers the chat API only.** The ingestion worker's logging has no PII filter: it logs ids and error codes only, never document text, and that is what keeps it clean. A change that makes the worker log text must add the filter first.
8. **Memories.** The AI service refuses a memory with PII; the .NET API repeats it with a pattern backstop (e-mail, phone, Aadhaar, PAN). Both sides also apply the same two extra rules, because Presidio is not asked about cards, accounts or credentials: a run of ten or more digits (after single spaces and hyphens between digits are removed) and a credential statement (password, passcode, pin, otp, cvv, api key, secret or token followed within twenty characters by `is`, `:`, `=` or three digits). `tests/memory_samples.py` (Python) and its copy in the .NET tests are the list both sides must agree on. A refusal uses the PII reply and the flag `memory_rejected_pii`.
9. **Start-up fails closed.** The detector is built eagerly and the service refuses to start if it cannot: there is no silent unmasked mode.
10. **Audit stays text-free (this revises the last sentence of ADR-012 point 2).** An audit row keeps ids, counts, flags and timings; PII reaches it only as the
    flags `input_pii_detected` and `answer_pii_masked`. Reason: the four recognisers cover four kinds of data. A "masked" question would still hold names,
    addresses, diagnoses and everything else Presidio is not asked to find, in a table every Admin can read and that is kept for as long as the retention
    setting says. Masked text would look safe without being safe. The spec's "masked in audit" therefore holds because there is nothing to mask; a test proves
    that a question with an Aadhaar number leaves none of its digits in any audit column. **This departs from the wording of spec component 19** (question and
    answer in audit) and is listed for the owner to confirm.

## Hardening after review round 1

- **Time.** Presidio's phone parser takes time in proportion to the square of a run of `+` or `(` (2,000 `+` took 1.4 s, 4,000 took 3.9 s: a way for any signed-in user to block the event loop). The text that is analysed (a "shadow", same length, so offsets stay valid) keeps only the last two characters of such a run, and a long text is analysed in windows of 4,000 characters that overlap by 200, so cost grows with length. Nothing is skipped: a failing analysis raises and the callers fail closed.
- **GUIDs.** An Aadhaar-looking number is dropped only when it sits inside a real GUID (hex groups 8-4-4-4-12). The earlier rule dropped any number next to a hyphen, which let `Aadhaar-553374068124` through.
- **Normalisation.** The shadow folds Unicode decimal digits (Hindi and others) to ASCII, applies NFKC character by character where the length stays the same (full-width digits, letters and `@`, no-break and thin spaces), and reads a tab, a line break, a no-break space or a full stop between two digits as a space, so `5533.7406.8124` still groups like an Aadhaar number.
- **Locking.** The detector's lock is re-entrant: the analyzer logs, and the log filter calls `find` again on the same thread.
- **Time, round 2.** Round 1 shortened only runs of `+` and `(`; other separators were just as slow (`(.` repeated 1,000 times took 1.3 s, `(.(` repeated 1,333 times 6.3 s), and a 4,000-character window is not a bound because the phone parser's cost grows with roughly the square of a window. The fix is structural: in the shadow, every run of four or more characters that are neither letters nor digits (punctuation and white space in any mix) keeps only its last three characters, and Presidio analyses windows of 400 characters that overlap by 200, so the cost of a text is linear in its length (after the fix, all of those inputs take about a millisecond to ten milliseconds). The detector also loads the metadata of every phone region and runs one analysis when it is built, so no request pays for that once-per-process cost.
- **Line breaks in a stream.** The stream masker does not cut at a line break that follows a digit until the next character is known and is not a digit: a number that wraps at a line end is one number to the detector and must not be cut into two halves.

## Known gaps

Masking is **defence in depth**, not a guarantee. It finds only what Presidio's four recognisers find, and the numbers must pass the checksum by design (an Aadhaar number with a wrong digit is not masked, which is also what keeps ordinary 12-digit numbers readable). Not found today:

- an Aadhaar number written as 6 + 6 digits, or one digit per group;
- a ten-digit mobile number written with a leading `+` and no country code (`x +9876543210`): it is read as a number with another country code and is not an Indian mobile number, so it is not masked;
- the opposite error: a full stop between two digit groups is read as a space (so that `5533.7406.8124` groups like an Aadhaar number), which means `98765.43210` is masked as a phone number although it may be a decimal;
- an address spelled around its `@` (`name (at) example (dot) com`);
- a number with a wrong Verhoeff digit, and a PAN whose fourth letter is not a valid holder type;
- names, addresses, card and account numbers and anything else Presidio is not asked to find;
- values split by anything but one space, tab, line break, full stop or hyphen;
- groups separated by three or more spaces or blank lines (`5533    7406    8124`): a run of four or more non-alphanumeric characters is shortened to its last three before analysis (so a hostile string cannot make the phone parser slow), and groups that far apart are intentionally not joined;
- a spaced `5 + 5` mobile number that follows another digit token (`98765 43210 98765 43210`, `12345 98765 43210`): the phone parser reads the digits as one longer number. The same list separated by a comma is masked. A fix would be to split on whitespace-delimited five-digit groups first (round 3 security review, accepted for M5).

The answer masker, the log filter and the question flag share these gaps. The audit row never holds text (decision 10), so it does not depend on masking.

## Consequences

- An Admin can still see that PII was involved, and when, but never what it was.
- Investigating one answer needs the chat owner's own `ChatMessages` row (which holds the stored, already masked answer and the question as typed).
- The AI service image grows by spaCy and its dependencies (measured after the build and recorded in `docs/dependencies.md`).
- Names, addresses and other free-text PII are not detected. Presidio's NER models could do it; they need a model download and are not part of M5.

## Alternatives considered

- **Mask the question before it reaches the model:** protects the user from the free-tier training note, but breaks lookups by an identifier and the documents
  themselves are sent anyway (public data only, spec section 7).
- **Store the masked text in audit (as ADR-012 anticipated):** see point 10.
- **A regex-only masker:** simpler and free of dependencies, but the spec asks for Presidio and the checksum and phone parsing are what make it precise.
- **`en_core_web_sm` for the NLP engine:** adds a model download for entities (people, places) that M5 does not mask.
