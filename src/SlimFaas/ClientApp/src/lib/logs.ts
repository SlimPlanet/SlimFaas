export interface LogLine { Id: number; Text: string; TimestampMs: number | null; Truncated: boolean }
export interface LogSource { Id: string; Name: string; Container: string }
export interface LogState { Status: string; Session: string; DroppedLines: number; MaxLines: number; MaxBytes: number }
export interface LogTarget { kind: 'function' | 'job' | 'slimfaas'; name: string; replica: string }
export const LOG_LINES = 10_000;
export const LOG_BYTES = 8 * 1024 * 1024;
export const LOG_LINE_BYTES = 16 * 1024;
const encoder = new TextEncoder();
const escape = String.fromCharCode(0x1b);
const bell = String.fromCharCode(0x07);
const ansiSequence = String.raw`${escape}(?:\][^${bell}${escape}]*(?:${bell}|${escape}\\)|\[[0-?]*[ -/]*[@-~]|[@-_])`;
const unsafeLogText = new RegExp(String.raw`${ansiSequence}|[\x00-\x08\x0b-\x1f\x7f]`, 'g');

export function cleanLogText(value: string) {
  return value.replace(unsafeLogText, '');
}

/** The server cursor orders lines within a session; identical text is never a duplicate. */
export class LogBuffer {
  private items: { line: LogLine; bytes: number }[] = [];
  private offset = 0;
  private bytes = 0;
  private lastId = 0;
  discarded = 0;
  append(incoming: LogLine[]) {
    for (const input of incoming) {
      if (!Number.isSafeInteger(input.Id) || input.Id <= this.lastId || typeof input.Text !== 'string') continue;
      this.lastId = input.Id;
      let text = cleanLogText(input.Text.slice(0, LOG_LINE_BYTES));
      if (input.Text.length > LOG_LINE_BYTES && /[\uD800-\uDBFF]$/.test(text)) text = text.slice(0, -1);
      const encoded = encoder.encode(text);
      const truncated = input.Truncated || input.Text.length > LOG_LINE_BYTES || encoded.length > LOG_LINE_BYTES;
      if (encoded.length > LOG_LINE_BYTES) {
        let end = LOG_LINE_BYTES;
        while (end > 0 && (encoded[end] & 0xc0) === 0x80) end--;
        text = new TextDecoder().decode(encoded.subarray(0, end));
      }
      const bytes = encoder.encode(text).length;
      this.items.push({ line: { ...input, Text: text, Truncated: truncated }, bytes }); this.bytes += bytes;
      while (this.items.length - this.offset > LOG_LINES || this.bytes > LOG_BYTES) {
        this.bytes -= this.items[this.offset].bytes;
        this.items[this.offset++] = undefined!; // Release evicted text immediately, before array compaction.
        this.discarded++;
      }
      if (this.offset >= LOG_LINES) { this.items = this.items.slice(this.offset); this.offset = 0; }
    }
  }
  get lines() { return this.items.slice(this.offset).map(item => item.line); }
  get byteLength() { return this.bytes; }
}

export function filterLogs(lines: LogLine[], include: string, exclude: string, sensitive: boolean) {
  const term = sensitive ? include : include.toLowerCase(), omit = sensitive ? exclude : exclude.toLowerCase();
  return lines.filter(line => {
    const text = sensitive ? line.Text : line.Text.toLowerCase();
    return (!term || text.includes(term)) && (!omit || !text.includes(omit));
  });
}

export interface LogTextPart { text: string; match: boolean }

/** Split only rendered lines, using the same literal, case-sensitive rules as the filter. */
export function highlightLogText(text: string, include: string, sensitive: boolean): LogTextPart[] {
  const term = sensitive ? include : include.toLowerCase();
  const searchable = sensitive ? text : text.toLowerCase();
  if (!term || !searchable.includes(term)) return [{ text, match: false }];

  // Lowercasing can expand characters (İ → i + combining dot). Map folded offsets
  // back to the original text so highlights never shift or change copied output.
  let starts: number[] | undefined, ends: number[] | undefined;
  if (searchable.length !== text.length) {
    starts = []; ends = [];
    let offset = 0;
    for (const character of text) {
      const width = character.toLowerCase().length;
      for (let i = 0; i < width; i++) { starts.push(offset); ends.push(offset + character.length); }
      offset += character.length;
    }
  }
  const parts: LogTextPart[] = [];
  let cursor = 0;
  for (let index = searchable.indexOf(term); index >= 0; index = searchable.indexOf(term, index + term.length)) {
    const start = Math.max(cursor, starts ? starts[index] : index);
    const end = ends ? ends[index + term.length - 1] : index + term.length;
    if (end <= cursor) continue;
    if (start > cursor) parts.push({ text: text.slice(cursor, start), match: false });
    parts.push({ text: text.slice(start, end), match: true });
    cursor = end;
  }
  if (cursor < text.length) parts.push({ text: text.slice(cursor), match: false });
  return parts;
}

export const LOG_ROW_HEIGHT = 24;
export function logWindow(length: number, scrollTop: number, viewportHeight = 360) {
  const visible = Math.max(1, Math.ceil(viewportHeight / LOG_ROW_HEIGHT));
  const first = Math.min(Math.max(0, length - visible), Math.max(0, Math.floor(scrollTop / LOG_ROW_HEIGHT)));
  const start = Math.max(0, first - 5);
  const end = Math.min(length, first + visible + 6);
  return { start, end, before: start * LOG_ROW_HEIGHT, after: (length - end) * LOG_ROW_HEIGHT };
}
