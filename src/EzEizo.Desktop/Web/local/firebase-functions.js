import { native } from "./bridge.js";
export const getFunctions = () => ({});
export function httpsCallable(_functions, name) {
  const commands = {
    resetUserPassword: "resetPassword",
    completeTemporaryPassword: "changePassword",
    deleteTechnicianPermanently: "deleteUser"
  };
  if (!commands[name]) throw new Error("פעולה לא מוכרת");
  return async args => ({ data: await native(commands[name], args) });
}
