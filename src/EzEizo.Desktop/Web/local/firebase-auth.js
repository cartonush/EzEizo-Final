import { native } from "./bridge.js";
const instances = new Map();
const notify = auth => { for (const listener of auth.listeners) listener(auth.currentUser); };
export const inMemoryPersistence = {};
export function getAuth(app = {}) {
  const key = app.name || "primary";
  if (!instances.has(key)) instances.set(key, { currentUser: null, listeners: new Set() });
  return instances.get(key);
}
export const setPersistence = async () => {};
export function onAuthStateChanged(auth, callback, onError) {
  auth.listeners.add(callback);
  queueMicrotask(() => { try { callback(auth.currentUser); } catch (error) { onError?.(error); } });
  return () => auth.listeners.delete(callback);
}
export async function signInWithEmailAndPassword(auth, personalNumber, password) {
  const account = await native("login", { personalNumber, password });
  auth.currentUser = { uid: account.uid, personalNumber: account.personalNumber, email: account.email || "", name: account.name, authTime: new Date().toISOString() };
  notify(auth);
  return { user: auth.currentUser };
}
export async function createUserWithEmailAndPassword(auth, email, password, personalNumber = email) {
  const account = await native("registerUser", { personalNumber, password, email: email || "" });
  auth.currentUser = { uid: account.uid, personalNumber, email: email || "", authTime: new Date().toISOString() };
  notify(auth);
  return { user: auth.currentUser };
}
export async function signOut(auth) { auth.currentUser = null; if (auth === getAuth({ name: "primary" })) await native("logout"); notify(auth); }
export const getIdTokenResult = async user => ({ authTime: user.authTime });
export const deleteUser = async user => native("deleteUser", { uid: user.uid });
