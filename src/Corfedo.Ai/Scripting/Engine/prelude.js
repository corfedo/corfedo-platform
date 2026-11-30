// The globals a script sees besides ss: tools, files and console. Host functions take and return strings only; __seal wraps a parsed record so
// that reading an undeclared field throws.
(function (call, file, seal, write) {
  "use strict";
  function failure(error) {
    const e = new Error(error.message);
    e.code = error.code;
    e.retryable = error.retryable;
    if (error.currentRevision !== undefined) e.currentRevision = error.currentRevision;
    if (error.candidates !== undefined) e.candidates = error.candidates;
    if (error.currentVersion !== undefined) e.currentVersion = error.currentVersion;
    return e;
  }
  function text(value) {
    if (typeof value === "string") return value;
    if (value === undefined) return "undefined";
    try { const json = JSON.stringify(value); return json === undefined ? String(value) : json; } catch { return String(value); }
  }
  function line(level) {
    return function (...values) { write(level, values.map(text).join(" ")); };
  }
  globalThis.tools = Object.freeze({
    async call(name, args) {
      const reply = JSON.parse(await call(String(name), JSON.stringify(args === undefined ? {} : args)));
      if (reply.error) throw failure(reply.error);
      return seal(reply.value, String(name));
    }
  });
  function operation(name) {
    return async function (args) {
      const reply = JSON.parse(await file(name, JSON.stringify(args === undefined ? {} : args)));
      if (reply.error) throw failure(reply.error);
      return seal(reply.value, "files." + name);
    };
  }
  globalThis.files = Object.freeze({ list: operation("list"), read: operation("read"), write: operation("write"), edit: operation("edit") });
  globalThis.console = Object.freeze({ log: line("log"), info: line("log"), warn: line("warn"), error: line("error") });
  globalThis.__text = text;
})(__call, __file, __seal, __console);
delete globalThis.__call;
delete globalThis.__file;
delete globalThis.__seal;
delete globalThis.__console;
