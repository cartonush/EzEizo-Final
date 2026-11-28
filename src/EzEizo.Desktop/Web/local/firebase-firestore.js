import { native } from "./bridge.js";

const DELETE = Symbol("delete field");
const listeners = new Set();
const clone = value => JSON.parse(JSON.stringify(value));
const revive = value => {
  if (!value || typeof value !== "object") return value;
  if (Object.prototype.hasOwnProperty.call(value, "__timestamp")) return Timestamp.fromMillis(value.__timestamp);
  for (const [key, item] of Object.entries(value)) value[key] = revive(item);
  return value;
};
const snapshot = record => ({ id: record?.id || "", exists: () => Boolean(record), data: () => record ? revive(clone(record.payload)) : undefined, version: record?.updatedAt || null });

export class Timestamp {
  constructor(ms) { this.ms = ms; }
  toMillis() { return this.ms; }
  toDate() { return new Date(this.ms); }
  toJSON() { return { __timestamp: this.ms }; }
  static fromMillis(ms) { return new Timestamp(ms); }
}
export const deleteField = () => DELETE;
export const getFirestore = () => ({});
export const doc = (dbOrCollection, table, id) => dbOrCollection?.kind === "collection"
  ? { kind: "doc", table: dbOrCollection.table, id: table || crypto.randomUUID() }
  : { kind: "doc", table, id: id || crypto.randomUUID() };
export const collection = (_db, table) => ({ kind: "collection", table });
export const where = (field, operator, value) => ({ field, operator, value });
export const query = (source, ...filters) => ({ ...source, filters: [...(source.filters || []), ...filters] });

const matches = (value, filters = []) => filters.every(({ field, operator, value: expected }) => {
  const actual = field.split(".").reduce((current, part) => current?.[part], value);
  if (operator === "==") return actual === expected;
  if (operator === "array-contains") return Array.isArray(actual) && actual.includes(expected);
  throw new Error("מסנן לא נתמך: " + operator);
});
export async function getDoc(ref) { return snapshot(await native("get", { table: ref.table, id: ref.id })); }
export const getDocFromServer = getDoc;
export async function getDocsFromServer(source) {
  const records = await native("list", { table: source.table });
  return { docs: records.filter(record => matches(record.payload, source.filters)).map(snapshot) };
}
function merge(previous, changes) {
  const next = { ...previous };
  for (const [key, value] of Object.entries(changes)) {
    if (value === DELETE) delete next[key];
    else next[key] = value;
  }
  return next;
}
function announce() { for (const listener of listeners) listener(true); }
function hasActiveTypingField() {
  const focused = document.activeElement;
  return Boolean(focused?.isContentEditable || focused instanceof HTMLInputElement
    && ["text", "search", "password", "email", "tel", "url"].includes(focused.type));
}
export async function setDoc(ref, data) {
  await native("save", { table: ref.table, id: ref.id, payload: data }); announce();
}
export async function updateDoc(ref, changes) {
  const before = await getDoc(ref);
  if (!before.exists()) throw new Error("הרשומה לא נמצאה");
  await native("batch", { reads: [{ table: ref.table, id: ref.id, updatedAt: before.version }],
    writes: [{ table: ref.table, id: ref.id, operation: "set", payload: merge(before.data(), changes) }] });
  announce();
}
export async function runTransaction(_db, callback) {
  const reads = new Map(), writes = new Map();
  const transaction = {
    async get(ref) {
      const key = `${ref.table}/${ref.id}`;
      if (!reads.has(key)) reads.set(key, { ref, snap: await getDoc(ref) });
      return reads.get(key).snap;
    },
    set(ref, data) { writes.set(`${ref.table}/${ref.id}`, { ref, operation: "set", payload: data }); },
    update(ref, changes) {
      const key = `${ref.table}/${ref.id}`;
      const previous = writes.get(key)?.payload || reads.get(key)?.snap.data();
      if (!previous) throw new Error("יש לקרוא את הרשומה לפני עדכון");
      writes.set(key, { ref, operation: "set", payload: merge(previous, changes) });
    },
    delete(ref) { writes.set(`${ref.table}/${ref.id}`, { ref, operation: "delete" }); }
  };
  const result = await callback(transaction);
  if (writes.size) {
    await native("batch", { reads: [...reads.values()].map(({ ref, snap }) => ({ table: ref.table, id: ref.id, updatedAt: snap.version })),
      writes: [...writes.values()].map(({ ref, operation, payload }) => ({ table: ref.table, id: ref.id, operation, ...(payload ? { payload } : {}) })) });
    announce();
  }
  return result;
}
export function onSnapshot(ref, onChange, onError) {
  let active = true, busy = false, fingerprint;
  const refresh = async (force = false) => {
    if (!active || busy) return;
    if (!force && hasActiveTypingField()) return;
    busy = true;
    try {
      const value = ref.kind === "doc" ? await getDoc(ref) : await getDocsFromServer(ref);
      const key = ref.kind === "doc" ? JSON.stringify([value.version, value.data()]) : JSON.stringify(value.docs.map(item => [item.id, item.version]));
      if (!force && hasActiveTypingField()) return;
      if (key !== fingerprint) { fingerprint = key; onChange(value); }
    } catch (error) { onError?.(error); }
    finally { busy = false; }
  };
  const timer = setInterval(() => refresh(false), 1500);
  listeners.add(refresh); refresh();
  return () => { active = false; clearInterval(timer); listeners.delete(refresh); };
}
