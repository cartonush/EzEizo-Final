let sequence = 0;
const pending = new Map();
window.chrome.webview.addEventListener("message", ({ data }) => {
  const job = pending.get(data.id);
  if (!job) return;
  pending.delete(data.id);
  data.ok ? job.resolve(data.result) : job.reject(new Error(data.error || "שגיאת מסד נתונים"));
});
export function native(command, args = {}) {
  return new Promise((resolve, reject) => {
    const id = String(++sequence);
    pending.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, command, args });
  });
}
