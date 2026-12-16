// bg/vocab.js - the vocabulary book's writes: star toggle, add word / sense / sentence, review, delete selected,
// clear, upgrade, import a backup.
// Part of the background service worker. Loaded by importScripts in the worker and by require in Node.
//
// The book is one value in chrome.storage.local ("vocabulary": { schemaVersion, entries }). Only this module
// writes it; pages read it from storage and learn about changes from storage.onChanged. It is never put in
// chrome.storage.sync (that would upload it to the browser account). Entries hold the entry's own fields
// only: no address, no page title. Logs say what happened, never what the entries say.
(function (root) {
"use strict";
const isNode = typeof module !== "undefined" && module.exports;
const V = isNode ? require("../vocab.js") : root.BiliVocab;

const KEY = V.STORAGE_KEY;

// Every change is a read-modify-write run one after the other on this chain, so several tabs starring at the
// same moment cannot overwrite each other. A failed step does not block the next.
let writeChain = Promise.resolve();

// Runs task() after every write queued before it. A storage failure (quota, a stopped browser profile) is an
// answer too ("failed"), not an exception for the caller, and it does not block the next write.
function enqueue(task) {
  const run = writeChain.then(task);
  writeChain = run.catch(() => {});
  return run.catch(() => {
    console.warn("[Bili Index Translate] vocabulary: could not be saved");
    return { ok: false, reason: "failed" };
  });
}

// A key for the copy of a version 1 book: "vocabularyBackup-v1-<time>", with -2, -3 ... when that key is taken.
async function freeKey(base) {
  let key = base;
  for (let n = 2; ; n++) {
    const taken = await chrome.storage.local.get(key);
    if (!Object.prototype.hasOwnProperty.call(taken, key)) return key;
    key = base + "-" + n;
  }
}

// fn(entries, state) returns { entries, result }: entries (if any) are stored, result is the answer.
// Newer or unreadable data is refused before fn runs, and nothing is written then.
//
// The first write of a version 1 book that has entries also keeps the stored version 1 value under a new key
// ("vocabularyBackup-v1-<time>"), in the same set call: the copy and the upgrade are stored together or not at all.
// When that set fails the answer is noRoomForUpgrade and nothing was written (the book stays version 1, as it was).
// opts.skipSnapshot upgrades without the copy.
function updateVocabulary(fn, opts) {
  return enqueue(async () => {
    const stored = await chrome.storage.local.get(KEY);
    const state = V.parseStore(stored[KEY]);
    if (state.status !== "ok") {
      console.warn("[Bili Index Translate] vocabulary: write refused (" + state.status + ")");
      return { ok: false, reason: state.status };
    }
    const out = fn(state.entries, state);
    if (!out.entries) return out.result;
    const items = { [KEY]: V.makeStore(out.entries) };
    const hadV1Entries = state.schemaVersion < V.SCHEMA_VERSION && Array.isArray(stored[KEY].entries) && stored[KEY].entries.length > 0;
    const snapshot = hadV1Entries && !(opts && opts.skipSnapshot);
    if (snapshot) {
      const backupKey = await freeKey(V.UPGRADE_BACKUP_PREFIX + new Date().toISOString());
      items[backupKey] = stored[KEY];
      try {
        await chrome.storage.local.set(items);
      } catch (_) {
        console.warn("[Bili Index Translate] vocabulary: no room to keep a copy and upgrade; nothing was written");
        return { ok: false, reason: "noRoomForUpgrade" };
      }
      console.warn("[Bili Index Translate] vocabulary: upgraded to version " + V.SCHEMA_VERSION + ", the old data is kept as " + backupKey);
      return out.result && out.result.ok ? { ...out.result, backupKey: backupKey } : out.result;
    }
    await chrome.storage.local.set(items);
    return out.result;
  });
}

// From a page's star: removes the entry when the same item is saved, otherwise adds it.
function vocabToggle(msg) {
  const draft = V.sanitizeDraft(msg && msg.entry);
  if (!draft) return Promise.resolve({ ok: false, reason: "invalid" });
  return updateVocabulary((entries) => {
    const out = V.toggle(entries, draft, V.makeId(), new Date().toISOString());
    if (out.action === "full") return { result: { ok: false, reason: "full", count: entries.length } };
    return { entries: out.entries, result: { ok: true, action: out.action, count: out.entries.length } };
  });
}

const countOf = (entries) => entries.length;

// A context in a message: absent is fine (null), a bad one is not (undefined stands for "invalid").
function readContextArg(raw) {
  if (raw === undefined || raw === null) return null;
  return V.sanitizeContext(raw) || undefined;
}

// What addWord / addSense answered, as a reply. "exists" is an answer, not a failure: nothing is written.
function addReply(out, entries) {
  if (out.result === "full") return { result: { ok: false, reason: "full", count: entries.length } };
  if (out.result === "invalid") return { result: { ok: false, reason: "invalid" } };
  if (out.result === "exists") return { result: { ok: true, action: "exists", ids: out.ids, count: entries.length } };
  return { entries: out.entries, result: { ok: true, action: "added", id: out.id, count: out.entries.length } };
}

// From a page's star: saves a word once (nothing when a compatible entry is saved), with the sentence it was met in.
function vocabAdd(msg) {
  const draft = V.sanitizeDraft(msg && msg.entry);
  const context = readContextArg(msg && msg.context);
  if (!draft || draft.kind !== "word" || context === undefined) return Promise.resolve({ ok: false, reason: "invalid" });
  return updateVocabulary((entries) => addReply(V.addWord(entries, draft, context, V.makeId(), new Date().toISOString()), entries));
}

// From a page's star menu: saves another sense of a word (a sense with the same meaning is "exists").
function vocabAddSense(msg) {
  const draft = V.sanitizeDraft(msg && msg.entry);
  const context = readContextArg(msg && msg.context);
  if (!draft || draft.kind !== "word" || context === undefined) return Promise.resolve({ ok: false, reason: "invalid" });
  return updateVocabulary((entries) => addReply(V.addSense(entries, draft, context, V.makeId(), new Date().toISOString()), entries));
}

// From a page's star menu: adds the sentence a word was met in to a saved sense.
function vocabAddContext(msg) {
  const context = V.sanitizeContext(msg && msg.context);
  if (!msg || typeof msg.id !== "string" || msg.id === "" || !context) return Promise.resolve({ ok: false, reason: "invalid" });
  return updateVocabulary((entries) => {
    const out = V.addContext(entries, msg.id, context, new Date().toISOString());
    if (out.result === "added") return { entries: out.entries, result: { ok: true, action: "added", count: countOf(out.entries) } };
    if (out.result === "exists") return { result: { ok: true, action: "exists", count: countOf(entries) } };
    if (out.result === "full") return { result: { ok: false, reason: "contextsFull", count: countOf(entries) } };
    return { result: { ok: false, reason: out.result === "invalid" ? "invalid" : "missing" } };
  });
}

// From a page's star menu: removes one saved sense. Only that one entry goes, and only when it is a word of the
// same headword as the card the reader clicked on (a page cannot use this to delete anything else).
function vocabRemoveSense(msg) {
  const draft = V.sanitizeDraft(msg && msg.entry);
  if (!draft || draft.kind !== "word" || typeof msg.id !== "string" || msg.id === "") return Promise.resolve({ ok: false, reason: "invalid" });
  return updateVocabulary((entries) => {
    const target = entries.find((e) => e.id === msg.id);
    if (!target) return { result: { ok: false, reason: "missing" } };
    const same = V.findHeadword(entries, draft.kind, draft.text, draft.sourceLanguage, draft.targetLanguage);
    if (!same.includes(target)) return { result: { ok: false, reason: "invalid" } };
    const out = V.removeIds(entries, [msg.id]);
    if (out.removed !== 1) return { result: { ok: false, reason: "missing" } };
    return { entries: out.entries, result: { ok: true, action: "removed", count: out.entries.length } };
  });
}

const MAX_REVIEW_ATTEMPTS = 128;
const completedReviewAttempts = new Map();

function rememberReviewAttempt(attemptId, result) {
  if (!attemptId) return;
  completedReviewAttempts.delete(attemptId);
  completedReviewAttempts.set(attemptId, result);
  while (completedReviewAttempts.size > MAX_REVIEW_ATTEMPTS) {
    const oldest = completedReviewAttempts.keys().next().value;
    completedReviewAttempts.delete(oldest);
  }
}

// From the vocabulary page (the offline review): counts one answer on one entry.
// Optional attemptId deduplicates retries after a lost receipt so the same click is never counted twice.
function vocabReview(msg) {
  if (!msg || typeof msg.id !== "string" || msg.id === "" || typeof msg.correct !== "boolean") return Promise.resolve({ ok: false, reason: "invalid" });
  const attemptId = typeof msg.attemptId === "string" && msg.attemptId.trim() !== "" ? msg.attemptId.trim() : "";
  return updateVocabulary((entries) => {
    if (attemptId && completedReviewAttempts.has(attemptId)) {
      const prev = completedReviewAttempts.get(attemptId);
      const current = entries.find((e) => e.id === msg.id);
      return { result: { ok: true, deduplicated: true, review: current ? current.review : prev.review } };
    }
    const out = V.recordReview(entries, msg.id, msg.correct, new Date().toISOString());
    if (out.result !== "recorded") return { result: { ok: false, reason: "missing" } };
    const recorded = { ok: true, review: out.entries.find((e) => e.id === msg.id).review };
    rememberReviewAttempt(attemptId, recorded);
    return { entries: out.entries, result: recorded };
  });
}

// From the vocabulary page: writes a version 1 book as version 2 now. With skipSnapshot === true no copy of the old
// data is kept (the page asks the reader first); otherwise this is the same write as any first change.
function vocabUpgrade(msg) {
  const skipSnapshot = !!msg && msg.skipSnapshot === true;
  return updateVocabulary(
    (entries, state) =>
      state.schemaVersion < V.SCHEMA_VERSION
        ? { entries: entries, result: { ok: true, upgraded: true, count: entries.length } }
        : { result: { ok: true, upgraded: false, count: entries.length } },
    { skipSnapshot: skipSnapshot }
  );
}

// From the vocabulary page: imports the entries of a backup file (msg.backup is the parsed file). The file is read
// again here, and the import is planned inside the write queue against what is stored at that moment, never against
// what the page showed: the page's preview is only a preview. Import only adds; when the plan has nothing to change,
// nothing is written. A backup from a newer version is refused ("tooNew"), another kind of file is "invalid".
const MAX_IMPORT_ENTRIES = 100000;
function vocabImport(msg) {
  const backup = msg ? msg.backup : null;
  if (backup === null || typeof backup !== "object" || Array.isArray(backup)) return Promise.resolve({ ok: false, reason: "invalid" });
  if (Array.isArray(backup.entries) && backup.entries.length > MAX_IMPORT_ENTRIES) return Promise.resolve({ ok: false, reason: "invalid" });
  const read = V.readBackup(backup);
  if (!read.ok) return Promise.resolve({ ok: false, reason: read.reason === "tooNew" ? "tooNew" : "invalid" });
  return updateVocabulary((entries) => {
    const plan = V.planImport(entries, read.entries, read.invalid);
    const result = { ok: true, counts: plan.counts, changed: plan.changed, count: plan.entries.length };
    return plan.changed ? { entries: plan.entries, result: result } : { result: result };
  });
}

// From the vocabulary page: delete the entries with these ids.
function vocabDelete(msg) {
  const ids = msg && Array.isArray(msg.ids) ? msg.ids.filter((i) => typeof i === "string") : null;
  if (!ids || ids.length === 0) return Promise.resolve({ ok: false, reason: "invalid" });
  return updateVocabulary((entries) => {
    const out = V.removeIds(entries, ids);
    return { entries: out.removed > 0 ? out.entries : null, result: { ok: true, removed: out.removed, count: out.entries.length } };
  });
}

// From the vocabulary page: delete everything (the page asks the reader first).
function vocabClear() {
  return updateVocabulary((entries) => ({
    entries: entries.length > 0 ? V.clear() : null,
    result: { ok: true, removed: entries.length, count: 0 }
  }));
}

// From the vocabulary page, and only while the stored data cannot be read: keeps the stored value exactly as it
// is under a new key ("vocabularyBackup-<time>", never one that already exists) and starts an empty book, in
// one write. Readable data and data from a newer version are refused ("notUnreadable"): those are never reset.
function vocabReset() {
  return enqueue(async () => {
    const stored = await chrome.storage.local.get(KEY);
    if (V.parseStore(stored[KEY]).status !== "unreadable") return { ok: false, reason: "notUnreadable" };
    const base = V.BACKUP_PREFIX + new Date().toISOString();
    let backupKey = base;
    for (let n = 2; ; n++) {
      const taken = await chrome.storage.local.get(backupKey);
      if (!Object.prototype.hasOwnProperty.call(taken, backupKey)) break;
      backupKey = base + "-" + n;
    }
    await chrome.storage.local.set({ [backupKey]: stored[KEY], [KEY]: V.makeStore([]) });
    console.warn("[Bili Index Translate] vocabulary: unreadable data kept as " + backupKey + ", started an empty book");
    return { ok: true, backupKey: backupKey, count: 0 };
  });
}

// Waits for the writes queued so far (the page reads storage itself; tests use this to know the writes are done).
function vocabIdle() {
  return writeChain;
}

const api = { vocabToggle, vocabAdd, vocabAddSense, vocabAddContext, vocabRemoveSense, vocabReview, vocabUpgrade, vocabImport, vocabDelete, vocabClear, vocabReset, vocabIdle };
if (isNode) module.exports = api;
else (root.BiliBg = root.BiliBg || {}).vocab = api;
})(typeof globalThis !== "undefined" ? globalThis : this);
