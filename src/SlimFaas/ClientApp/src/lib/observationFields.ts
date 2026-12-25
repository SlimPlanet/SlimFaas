/** Read either JSON casing and only accept explicitly supported values in live snapshots. */
export function read(raw: unknown, key: string) {
  if (!raw || typeof raw !== 'object') return undefined;
  const fields = raw as Record<string, unknown>;
  return fields[key] ?? fields[key[0].toLowerCase() + key.slice(1)];
}
export const positive = (v: unknown): v is number => typeof v === 'number' && Number.isFinite(v) && v >= 0;
export const count = (v: unknown): v is number => positive(v) && Number.isSafeInteger(v);
export const optionalCount = (v: unknown) => count(v) ? v : null;
export const known = <T extends object>(list: T, key: unknown): key is keyof T =>
  typeof key === 'string' && Object.prototype.hasOwnProperty.call(list, key);
