// vocab.js - the vocabulary book's rules as pure functions: entries, "the same item", search, add / toggle /
// remove / clear (they return new objects and never change their input), the 5000-entry limit, the stored
// format check and the Anki text export. Loaded by the background worker (importScripts), the content script
// (before content.js), the vocabulary page and the Node tests (require).
//
// Schema version 2 adds `contexts` (sentences a word was met in) and `review` (offline review counters) to an entry,
// and lets one word have several senses (separate entries). Version 1 is still read and is written back as version 2.
//
// These are the desktop app's rules (BiliIndexTranslate.Core/Vocabulary: VocabularyEntry, VocabularyStore,
// VocabularyDetails, AnkiExport), ported so that both sides produce the same Anki file for the same entries.
(function (root) {
  "use strict";

  const SCHEMA_VERSION = 2;
  const MAX_ENTRIES = 5000;
  const WARN_AT = 4500;
  const STORAGE_KEY = "vocabulary";
  // Unreadable data kept by "Back up and start over" lives under this prefix plus the time; it is never read back.
  const BACKUP_PREFIX = "vocabularyBackup-";
// The copy of a version 1 book kept when it is first written as version 2: this prefix plus the time.
const UPGRADE_BACKUP_PREFIX = "vocabularyBackup-v1-";

  const DECK_NAME = "Bili Index Translate";
  const GUID_PREFIX = "bit-";
  const KINDS = ["sentence", "word"];

  // Limits for what a page may ask the background to store (a selection is at most 3000 characters).
  const MAX_TEXT = 3000;
  const MAX_FIELD = 4000;
  const MAX_COLLOCATIONS = 20;
  const MAX_COLLOCATION = 200;
  // Limits for a context (the sentence a word was met in) that a page may ask the background to store.
  const MAX_CONTEXT_TEXT = 600;
  const MAX_EVIDENCE = 3;
  const MAX_EVIDENCE_TEXT = 80;
  const MAX_CONTEXTS = 5; // per entry (per sense)
  const MAX_INT32 = 2147483647; // the desktop app stores these as 32-bit integers

  const STRING_FIELDS = [
    "translation", "reading", "partOfSpeech", "register", "meaning", "nuance", "memoryAid",
    "exampleSource", "exampleTarget", "sourceLanguage", "targetLanguage"
  ];

  const isObject = (v) => v !== null && typeof v === "object" && !Array.isArray(v);
  const str = (v) => (typeof v === "string" ? v : "");
  const clip = (s, n) => (s.length > n ? s.slice(0, n) : s);
  const isBlank = (s) => s === null || s === undefined || String(s).trim() === "";

  // ---- identity, search ----------------------------------------------------------------------

  /** Trims and collapses every run of whitespace to one space. */
  function normalizeText(text) {
    return String(text === null || text === undefined ? "" : text).replace(/[\s\u0085]+/g, " ").trim();
  }

  /** What makes two entries "the same item": kind, normalized text and target language. Compare with sameKey. */
  function identityKey(kind, text, targetLanguage) {
    return (kind === "word" ? "W" : "S") + "\u0001" + normalizeText(text) + "\u0001" + String(targetLanguage || "").trim();
  }

  /** The identity key folded for case-insensitive comparison (the desktop compares with OrdinalIgnoreCase). */
  function foldedKey(kind, text, targetLanguage) {
    return identityKey(kind, text, targetLanguage).toUpperCase();
  }

  function keyOf(entry) {
    return foldedKey(entry.kind, entry.text, entry.targetLanguage);
  }

  function sameItem(a, b) {
    return keyOf(a) === keyOf(b);
  }

  // ---- languages and "the same word" -----------------------------------------------------------

  // Names and codes that mean the same language, compared lowercase. The desktop app has the same table
  // (VocabularyLanguages.cs); tests/shared/vocab-languages.json is run against both.
  const LANGUAGE_ALIASES = {
    "zh-hans": ["中文", "简体中文", "汉语", "chinese", "simplified chinese", "zh", "zh-cn", "zh-sg", "zh-hans"],
    "zh-hant": ["繁体中文", "繁體中文", "traditional chinese", "zh-tw", "zh-hk", "zh-mo", "zh-hant"],
    en: ["英语", "英文", "english"],
    ja: ["日语", "日文", "日本語", "japanese"],
    ko: ["韩语", "한국어", "korean"],
    fr: ["法语", "français", "french"],
    de: ["德语", "deutsch", "german"],
    es: ["西班牙语", "español", "spanish"],
    ru: ["俄语", "русский", "russian"],
    pt: ["葡萄牙语", "português", "portuguese"],
    it: ["意大利语", "italiano", "italian"],
    vi: ["越南语", "tiếng việt", "vietnamese"],
    th: ["泰语", "ไทย", "thai"]
  };
  const LANGUAGE_BY_NAME = new Map();
  for (const code of Object.keys(LANGUAGE_ALIASES)) for (const name of LANGUAGE_ALIASES[code]) LANGUAGE_BY_NAME.set(name, code);
  const LANGUAGE_TAG = /^[a-z]{2,3}(?:-[a-z0-9]{1,8})*$/;

  /**
   * What a language value stands for, for comparing only (the stored value is never changed): "" for none, a known
   * name or code as its code (zh-hans / zh-hant for Chinese), another BCP-47 tag as its primary subtag, anything
   * else lowercased with its whitespace collapsed.
   */
  function languageKey(value) {
    const s = normalizeText(value).toLowerCase();
    if (!s) return "";
    const known = LANGUAGE_BY_NAME.get(s) || LANGUAGE_BY_NAME.get(s.replace(/_/g, "-"));
    if (known) return known;
    const tag = s.replace(/_/g, "-");
    if (!LANGUAGE_TAG.test(tag)) return s;
    const parts = tag.split("-");
    if (parts[0] !== "zh") return parts[0];
    const rest = parts.slice(1);
    if (rest.includes("hant")) return "zh-hant";
    if (rest.includes("hans")) return "zh-hans";
    return rest.some((p) => p === "tw" || p === "hk" || p === "mo") ? "zh-hant" : "zh-hans";
  }

  /** The headword key: kind, folded normalized text and the target language's key. */
  function headwordKey(kind, text, targetLanguage) {
    return (kind === "word" ? "W" : "S") + "\u0001" + normalizeText(text).toUpperCase() + "\u0001" + languageKey(targetLanguage);
  }

  /**
   * Whether two source languages can belong to the same word: when either is unknown they can, when both are
   * known they must be the same language. Not transitive, so it is only used to find what a new card matches.
   */
  function sourcesCompatible(a, b) {
    const ka = languageKey(a);
    const kb = languageKey(b);
    return ka === "" || kb === "" || ka === kb;
  }

  /** The saved entries that are the same headword as this card (see sourcesCompatible), newest first. */
  function findHeadword(entries, kind, text, sourceLanguage, targetLanguage) {
    const key = headwordKey(kind, text, targetLanguage);
    const found = entries.filter((e) => headwordKey(e.kind, e.text, e.targetLanguage) === key && sourcesCompatible(e.sourceLanguage, sourceLanguage));
    // Array.prototype.sort is stable, so entries with the same time keep their order.
    return found.sort((a, b) => Date.parse(b.addedAt) - Date.parse(a.addedAt));
  }

  /** Case-insensitive search in the text, the translation and the meaning. An empty query matches everything. */
  function matches(entry, query) {
    const q = String(query === null || query === undefined ? "" : query).trim().toLowerCase();
    if (!q) return true;
    return [entry.text, entry.translation, entry.meaning].some((s) => str(s).toLowerCase().includes(q));
  }

  /** The entries that match the query, in their order. An empty query keeps all. */
  function filter(entries, query) {
    return entries.filter((e) => matches(e, query));
  }

  // ---- making entries ------------------------------------------------------------------------

  function makeId() {
    const bytes = new Uint8Array(16);
    const c = typeof globalThis !== "undefined" ? globalThis.crypto : undefined;
    if (c && typeof c.getRandomValues === "function") c.getRandomValues(bytes);
    else for (let i = 0; i < bytes.length; i++) bytes[i] = Math.floor(Math.random() * 256);
    return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
  }

  function blankDraft(kind) {
    const d = { kind: kind, text: "" };
    for (const f of STRING_FIELDS) d[f] = "";
    d.collocations = [];
    return d;
  }

  /**
   * A sentence saved from the selection panel: the original and its translation. `sourceLanguage` is what the
   * text clearly shows ("" when it shows none); the extension has no source-language setting.
   */
  function forSentence(text, translation, sourceLanguage, targetLanguage) {
    const d = blankDraft("sentence");
    d.text = str(text).trim();
    d.translation = str(translation).trim();
    d.sourceLanguage = str(sourceLanguage);
    d.targetLanguage = str(targetLanguage);
    return d;
  }

  /** A word saved from a study card (card.term, reading, pos, ... as the extension's cards have them). */
  function forStudyCard(card, deck, targetLanguage) {
    const c = isObject(card) ? card : {};
    const d = blankDraft("word");
    d.text = str(c.term).trim();
    d.reading = str(c.reading);
    d.partOfSpeech = str(c.pos);
    d.register = str(c.register);
    d.meaning = str(c.meaning);
    d.nuance = str(c.nuance);
    d.memoryAid = str(c.memoryAid);
    d.collocations = Array.isArray(c.collocations) ? c.collocations.filter((s) => typeof s === "string") : [];
    const ex = isObject(c.example) ? c.example : {};
    d.exampleSource = str(ex.source);
    d.exampleTarget = str(ex.target);
    d.sourceLanguage = str(isObject(deck) ? deck.sourceLang : "");
    d.targetLanguage = str(targetLanguage);
    return d;
  }

  /**
   * Checks and trims a draft that came in a message. Null when it cannot be stored (no kind, no text). Only the
   * entry's own fields are kept: an address or a page title sent along is dropped.
   */
  function sanitizeDraft(raw) {
    if (!isObject(raw) || !KINDS.includes(raw.kind) || typeof raw.text !== "string") return null;
    const text = clip(raw.text.trim(), MAX_TEXT);
    if (!text) return null;
    const d = blankDraft(raw.kind);
    d.text = text;
    for (const f of STRING_FIELDS) d[f] = clip(str(raw[f]), MAX_FIELD);
    if (Array.isArray(raw.collocations)) {
      d.collocations = raw.collocations
        .filter((s) => typeof s === "string")
        .slice(0, MAX_COLLOCATIONS)
        .map((s) => clip(s, MAX_COLLOCATION));
    }
    return d;
  }

  const emptyReview = () => ({ right: 0, wrong: 0, lastAt: "" });

  function splitsSurrogatePair(text, index) {
    if (typeof text !== "string" || !Number.isInteger(index) || index <= 0 || index >= text.length) return false;
    const prev = text.charCodeAt(index - 1);
    const next = text.charCodeAt(index);
    return prev >= 0xd800 && prev <= 0xdbff && next >= 0xdc00 && next <= 0xdfff;
  }

  /**
   * Checks a context (the sentence a word was met in) that came in a message: { text, start, end, evidence }. Null
   * when it cannot be stored: a text that is blank or over 600 characters, start and end that are not integers with
   * 0 <= start < end <= text.length or that split a UTF-16 surrogate pair, more than 3 evidence phrases or a phrase over 80 characters.
   */
  function sanitizeContext(raw) {
    if (!isObject(raw) || typeof raw.text !== "string" || raw.text.trim() === "" || raw.text.length > MAX_CONTEXT_TEXT) return null;
    const { start, end } = raw;
    if (!Number.isInteger(start) || !Number.isInteger(end) || start < 0 || start >= end || end > raw.text.length) return null;
    if (splitsSurrogatePair(raw.text, start) || splitsSurrogatePair(raw.text, end)) return null;
    let evidence = [];
    if (raw.evidence !== undefined && raw.evidence !== null) {
      if (!Array.isArray(raw.evidence) || raw.evidence.length > MAX_EVIDENCE) return null;
      if (!raw.evidence.every((s) => typeof s === "string" && s.length <= MAX_EVIDENCE_TEXT)) return null;
      evidence = raw.evidence.map((s) => s.trim()).filter(Boolean);
    }
    return { text: raw.text, start: start, end: end, evidence: evidence };
  }

  /** A stored context: a checked one plus the time it was added (an ISO string). */
  function makeContext(context, addedAt) {
    return { text: context.text, start: context.start, end: context.end, evidence: context.evidence.slice(), addedAt: addedAt || new Date().toISOString() };
  }

  /** A stored entry: a draft plus its id and the time it was added (an ISO string). */
  function makeEntry(draft, id, addedAt) {
    const e = { id: id || makeId(), kind: draft.kind, text: draft.text };
    for (const f of STRING_FIELDS) e[f] = str(draft[f]);
    e.collocations = Array.isArray(draft.collocations) ? draft.collocations.slice() : [];
    e.addedAt = addedAt || new Date().toISOString();
    e.contexts = [];
    e.review = emptyReview();
    return e;
  }

  // ---- the stored format ---------------------------------------------------------------------

  // A stored context, or null when its shape is wrong. Only the types are checked: text that is too long or an
  // index outside the text is data we keep (the page just does not highlight it).
  function readContext(raw) {
    if (!isObject(raw) || typeof raw.text !== "string") return null;
    if (!Number.isInteger(raw.start) || !Number.isInteger(raw.end) || Math.abs(raw.start) > MAX_INT32 || Math.abs(raw.end) > MAX_INT32) return null;
    if (typeof raw.addedAt !== "string" || !Number.isFinite(Date.parse(raw.addedAt))) return null;
    const ev = raw.evidence;
    let evidence = [];
    if (ev !== undefined && ev !== null) {
      if (!Array.isArray(ev) || !ev.every((s) => s === null || typeof s === "string")) return null;
      evidence = ev.filter((s) => s !== null);
    }
    return { text: raw.text, start: raw.start, end: raw.end, evidence: evidence, addedAt: new Date(Date.parse(raw.addedAt)).toISOString() };
  }

  const isCount = (n) => Number.isInteger(n) && n >= 0 && n <= MAX_INT32;

  // A stored review, or null when its shape is wrong: counts are integers from 0 on, lastAt is a time or "".
  function readReview(raw) {
    if (!isObject(raw) || !isCount(raw.right) || !isCount(raw.wrong)) return null;
    const at = raw.lastAt;
    if (at === undefined || at === null || at === "") return { right: raw.right, wrong: raw.wrong, lastAt: "" };
    if (typeof at !== "string" || !Number.isFinite(Date.parse(at))) return null;
    return { right: raw.right, wrong: raw.wrong, lastAt: new Date(Date.parse(at)).toISOString() };
  }

  // A stored entry, or null when its shape is wrong (wrong kind, a field of the wrong type, no id or time).
  // withV2: the entry comes from a version 2 (or newer) book, so contexts and review are read; a version 1 entry
  // gets them empty.
  function readEntry(raw, withV2) {
    if (!isObject(raw)) return null;
    if (typeof raw.id !== "string" || raw.id.trim() === "") return null;
    if (!KINDS.includes(raw.kind) || typeof raw.text !== "string") return null;
    if (typeof raw.addedAt !== "string" || !Number.isFinite(Date.parse(raw.addedAt))) return null;
    const e = { id: raw.id, kind: raw.kind, text: raw.text };
    for (const f of STRING_FIELDS) {
      const v = raw[f];
      if (v !== undefined && v !== null && typeof v !== "string") return null;
      e[f] = v || "";
    }
    const col = raw.collocations;
    if (col === undefined || col === null) e.collocations = [];
    else if (Array.isArray(col) && col.every((s) => s === null || typeof s === "string")) e.collocations = col.filter((s) => s !== null);
    else return null;
    e.addedAt = new Date(Date.parse(raw.addedAt)).toISOString();
    e.contexts = [];
    e.review = emptyReview();
    if (withV2) {
      if (raw.contexts !== undefined && raw.contexts !== null) {
        if (!Array.isArray(raw.contexts)) return null;
        for (const c of raw.contexts) {
          const ctx = readContext(c);
          if (!ctx) return null;
          e.contexts.push(ctx);
        }
      }
      if (raw.review !== undefined && raw.review !== null) {
        const review = readReview(raw.review);
        if (!review) return null;
        e.review = review;
      }
    }
    return e;
  }

  /**
   * Reads what was stored under the "vocabulary" key: { status, schemaVersion, entries (newest first), dropped }.
   *   ok          the expected structure of this version (or nothing stored yet);
   *   readOnly    written by a newer version: read as far as it can be, never written back;
   *   unreadable  not the expected structure: the caller must not write, whatever the user does.
   * For the current version every entry must be readable, or the whole value is "unreadable" (writing it back
   * would silently lose entries). Blank entries and duplicates are left out, as the desktop does: in a version 1
   * book a duplicate is the same id or the same item; from version 2 on a word is only a duplicate by id (one word
   * can have several senses), a sentence is also a duplicate when it is the same item.
   */
  function parseStore(raw) {
    const unreadable = { status: "unreadable", schemaVersion: 0, entries: [], dropped: 0 };
    if (raw === undefined || raw === null) return { status: "ok", schemaVersion: SCHEMA_VERSION, entries: [], dropped: 0 };
    if (!isObject(raw)) return unreadable;
    const version = raw.schemaVersion;
    if (!Number.isInteger(version) || version < 1) return unreadable;
    if (!Array.isArray(raw.entries)) return unreadable;
    const newer = version > SCHEMA_VERSION;

    const withV2 = version >= 2;
    const read = [];
    for (const item of raw.entries) {
      const e = readEntry(item, withV2);
      if (e) read.push(e);
      else if (!newer) return unreadable;
    }
    read.sort((a, b) => Date.parse(b.addedAt) - Date.parse(a.addedAt)); // stable: equal times keep their order

    const ids = new Set();
    const keys = new Set();
    const entries = [];
    let dropped = raw.entries.length - read.length;
    for (const e of read) {
      const key = keyOf(e);
      const byKey = !withV2 || e.kind === "sentence";
      if (isBlank(e.text) || ids.has(e.id) || (byKey && keys.has(key))) {
        dropped++;
        continue;
      }
      ids.add(e.id);
      if (byKey) keys.add(key);
      entries.push(e);
    }
    return { status: newer ? "readOnly" : "ok", schemaVersion: version, entries: entries, dropped: dropped };
  }

  /** The value to store for these entries. */
  function makeStore(entries) {
    return {
      schemaVersion: SCHEMA_VERSION,
      entries: entries.map((e) => ({
        ...e,
        collocations: (e.collocations || []).slice(),
        contexts: (e.contexts || []).map((c) => ({ ...c, evidence: (c.evidence || []).slice() })),
        review: { ...(e.review || emptyReview()) }
      }))
    };
  }

  // ---- changes (new arrays, the input is never changed) ---------------------------------------

  /** "ok" below the warning line, "near" from 4500 entries, "full" at 5000. */
  function capacity(count) {
    return count >= MAX_ENTRIES ? "full" : count >= WARN_AT ? "near" : "ok";
  }

  /**
   * The star: removes the saved entries that are the same item as `draft`, or adds it (newest first).
   * action: "removed", "added", or "full" (adding at the limit; nothing changes).
   */
  function toggle(entries, draft, id, addedAt) {
    if (draft.kind === "word") {
      // Until the star has its menu: a saved word (any of its senses) is removed, otherwise the word is added.
      const same = new Set(findHeadword(entries, draft.kind, draft.text, draft.sourceLanguage, draft.targetLanguage));
      if (same.size > 0) return { entries: entries.filter((e) => !same.has(e)), action: "removed" };
      if (entries.length >= MAX_ENTRIES) return { entries: entries.slice(), action: "full" };
      return { entries: [makeEntry(draft, id, addedAt), ...entries], action: "added" };
    }
    const key = foldedKey(draft.kind, draft.text, draft.targetLanguage);
    const rest = entries.filter((e) => keyOf(e) !== key);
    if (rest.length !== entries.length) return { entries: rest, action: "removed" };
    if (entries.length >= MAX_ENTRIES) return { entries: entries.slice(), action: "full" };
    return { entries: [makeEntry(draft, id, addedAt), ...entries], action: "added" };
  }

  /** Adds an entry; the same item already there is kept as it is ("exists"). result: "added", "exists", "full". */
  function add(entries, draft, id, addedAt) {
    const key = foldedKey(draft.kind, draft.text, draft.targetLanguage);
    if (entries.some((e) => keyOf(e) === key)) return { entries: entries.slice(), result: "exists" };
    if (entries.length >= MAX_ENTRIES) return { entries: entries.slice(), result: "full" };
    return { entries: [makeEntry(draft, id, addedAt), ...entries], result: "added" };
  }

  const sameSentence = (a, b) => normalizeText(a).toUpperCase() === normalizeText(b).toUpperCase();
  const sameMeaning = (a, b) => normalizeText(a).toUpperCase() === normalizeText(b).toUpperCase();

  function withContext(draft, context, id, addedAt) {
    const entry = makeEntry(draft, id, addedAt);
    if (context) entry.contexts = [makeContext(context, entry.addedAt)];
    return entry;
  }

  /**
   * Saves a word the first time: nothing is added when a compatible entry (findHeadword) is already there.
   * `context` is a checked context (sanitizeContext) or null. result: "added" (with id), "exists" (with the ids of
   * the entries that are there), "full", or "invalid" (a context that does not pass sanitizeContext).
   */
  function addWord(entries, draft, context, id, addedAt) {
    const checked = context ? sanitizeContext(context) : null;
    if (context && !checked) return { entries: entries.slice(), result: "invalid" };
    const same = findHeadword(entries, draft.kind, draft.text, draft.sourceLanguage, draft.targetLanguage);
    if (same.length > 0) return { entries: entries.slice(), result: "exists", ids: same.map((e) => e.id) };
    if (entries.length >= MAX_ENTRIES) return { entries: entries.slice(), result: "full" };
    const entry = withContext(draft, checked, id, addedAt);
    return { entries: [entry, ...entries], result: "added", id: entry.id };
  }

  /**
   * Saves another sense of a word the reader chose to save separately. A sense whose meaning is the same (after
   * normalizing) as one already saved for the word is "exists" (with its id). Otherwise as addWord.
   */
  function addSense(entries, draft, context, id, addedAt) {
    const checked = context ? sanitizeContext(context) : null;
    if (context && !checked) return { entries: entries.slice(), result: "invalid" };
    const same = findHeadword(entries, draft.kind, draft.text, draft.sourceLanguage, draft.targetLanguage).filter((e) => sameMeaning(e.meaning, draft.meaning));
    if (same.length > 0) return { entries: entries.slice(), result: "exists", ids: same.map((e) => e.id) };
    if (entries.length >= MAX_ENTRIES) return { entries: entries.slice(), result: "full" };
    const entry = withContext(draft, checked, id, addedAt);
    return { entries: [entry, ...entries], result: "added", id: entry.id };
  }

  /**
   * Adds a sentence to a saved word's sense. result: "added", "exists" (that sentence is already saved there),
   * "full" (5 sentences already) or "missing" (no word with this id).
   */
  function addContext(entries, id, context, addedAt) {
    const index = entries.findIndex((e) => e.id === id && e.kind === "word");
    if (index < 0) return { entries: entries.slice(), result: "missing" };
    const checked = sanitizeContext(context);
    if (!checked) return { entries: entries.slice(), result: "invalid" };
    const entry = entries[index];
    const have = entry.contexts || [];
    if (have.some((c) => sameSentence(c.text, checked.text))) return { entries: entries.slice(), result: "exists" };
    if (have.length >= MAX_CONTEXTS) return { entries: entries.slice(), result: "full" };
    const next = entries.slice();
    next[index] = { ...entry, contexts: [...have, makeContext(checked, addedAt)] };
    return { entries: next, result: "added" };
  }

  /** Counts one review answer on an entry and remembers when. result: "recorded" or "missing". */
  function recordReview(entries, id, correct, at) {
    const index = entries.findIndex((e) => e.id === id);
    if (index < 0) return { entries: entries.slice(), result: "missing" };
    const entry = entries[index];
    const review = entry.review || emptyReview();
    const time = Number.isFinite(Date.parse(at)) ? new Date(Date.parse(at)).toISOString() : new Date().toISOString();
    const next = entries.slice();
    next[index] = {
      ...entry,
      review: {
        right: Math.min(MAX_INT32, review.right + (correct ? 1 : 0)),
        wrong: Math.min(MAX_INT32, review.wrong + (correct ? 0 : 1)),
        lastAt: time
      }
    };
    return { entries: next, result: "recorded" };
  }

  /** Removes the entries with these ids. removed is how many went. */
  function removeIds(entries, ids) {
    const set = new Set(Array.isArray(ids) ? ids.filter((i) => typeof i === "string") : []);
    const rest = entries.filter((e) => !set.has(e.id));
    return { entries: rest, removed: entries.length - rest.length };
  }

  function clear() {
    return [];
  }

  // ---- backup: the file, reading it, planning an import ---------------------------------------
  // The backup file is the same on both sides (the desktop app's VocabularyBackup.cs): { format, formatVersion,
  // schemaVersion, exportedAt, exportedBy, entries }, with the entries as they are stored. It holds the vocabulary
  // entries only: no settings, no API key, no glossary. An import only adds: it never deletes an entry and never
  // changes what a saved entry says (it only adds sentences the entry does not have yet).

  const BACKUP_FORMAT = "bili-index-translate/vocabulary-backup";
  const BACKUP_FORMAT_VERSION = 1;
  const MAX_BACKUP_BYTES = 20 * 1024 * 1024;

  /** The backup file's content for these entries (in the order given). exportedAt is an ISO string. */
  function makeBackup(entries, exportedBy, exportedAt) {
    return {
      format: BACKUP_FORMAT,
      formatVersion: BACKUP_FORMAT_VERSION,
      schemaVersion: SCHEMA_VERSION,
      exportedAt: typeof exportedAt === "string" ? exportedAt : new Date().toISOString(),
      exportedBy: str(exportedBy),
      entries: makeStore(entries).entries
    };
  }

  /**
   * Reads a backup file (its text, or the parsed value). { ok: true, formatVersion, schemaVersion, exportedAt, exportedBy,
   * entries, invalid } where invalid counts the entries that could not be read (they are skipped: an import is the
   * reader's own action and skipping never loses saved data), or { ok: false, reason }:
   *   notJson    the text is not JSON;
   *   notBackup  another format, or no readable version numbers or entries list;
   *   tooNew     the file's formatVersion or schemaVersion is newer than this program knows: refused.
   * A version 1 file is fine. Each entry is read with the same rule as a stored one (readEntry).
   */
  function readBackup(raw) {
    let doc = raw;
    if (typeof raw === "string") {
      try {
        doc = JSON.parse(raw.charCodeAt(0) === 0xfeff ? raw.slice(1) : raw);
      } catch (_) {
        return { ok: false, reason: "notJson" };
      }
    }
    if (!isObject(doc) || doc.format !== BACKUP_FORMAT) return { ok: false, reason: "notBackup" };
    const formatVersion = doc.formatVersion;
    const schemaVersion = doc.schemaVersion;
    if (!Number.isInteger(formatVersion) || formatVersion < 1 || !Number.isInteger(schemaVersion) || schemaVersion < 1) return { ok: false, reason: "notBackup" };
    if (formatVersion > BACKUP_FORMAT_VERSION || schemaVersion > SCHEMA_VERSION) return { ok: false, reason: "tooNew" };
    if (!Array.isArray(doc.entries)) return { ok: false, reason: "notBackup" };
    const entries = [];
    let invalid = 0;
    for (const item of doc.entries) {
      const e = readEntry(item, schemaVersion >= 2);
      if (e && !isBlank(e.text)) entries.push(e);
      else invalid++;
    }
    return { ok: true, formatVersion: formatVersion, schemaVersion: schemaVersion, exportedAt: str(doc.exportedAt), exportedBy: str(doc.exportedBy), entries: entries, invalid: invalid };
  }

  // What an entry says, apart from its sentences and review counts (those are merged, never compared).
  const CONTENT_FIELDS = ["kind", "text", ...STRING_FIELDS, "addedAt"];
  function sameContent(a, b) {
    for (const f of CONTENT_FIELDS) if (str(a[f]) !== str(b[f])) return false;
    const ca = Array.isArray(a.collocations) ? a.collocations : [];
    const cb = Array.isArray(b.collocations) ? b.collocations : [];
    return ca.length === cb.length && ca.every((s, i) => s === cb[i]);
  }

  // The sentences of `have` plus those of `add` it does not have yet (same sentence: case and white space do not
  // matter), up to 5, existing ones first.
  function unionContexts(have, add) {
    const out = have.slice();
    for (const c of add) {
      if (out.length >= MAX_CONTEXTS) break;
      if (!out.some((x) => sameSentence(x.text, c.text))) out.push({ ...c, evidence: (c.evidence || []).slice() });
    }
    return out;
  }

  /**
   * What importing `incoming` (the readable entries of a backup) into `existing` would do, without doing it. Every
   * incoming entry is one of:
   *   same         the same id and the same content;
   *   kept         the same id, different content: the saved one stays as it is;
   *   duplicate    another id, but the same sentence, or the same headword (findHeadword rules) with the same meaning;
   *   new          added, with its own id (so the Anki GUID stays the same too);
   *   overCapacity would be new but the book is at 5000 entries;
   *   invalid      cannot be read (`invalid` counts those readBackup skipped, plus any entry here that has no id, kind or text).
   * For same, kept and duplicate the saved entry gets the sentences it does not have yet (a word only, up to 5, the
   * saved ones first); its review counts and every other field stay. Returns { counts, entries (the whole book after
   * the import, newest first), changed }. changed is false when nothing would be written.
   */
  function planImport(existing, incoming, invalid) {
    const counts = { same: 0, kept: 0, duplicate: 0, new: 0, overCapacity: 0, invalid: Number.isInteger(invalid) && invalid > 0 ? invalid : 0 };
    const merged = existing.slice();
    const byId = new Map();
    const byHead = new Map();
    const register = (e, index) => {
      byId.set(e.id, index);
      const key = headwordKey(e.kind, e.text, e.targetLanguage);
      if (!byHead.has(key)) byHead.set(key, []);
      byHead.get(key).push(index);
    };
    merged.forEach((e, i) => register(e, i));
    // The saved entry an incoming one duplicates: the newest of the matching ones (the first when the times are equal).
    const findDuplicate = (e) => {
      const candidates = byHead.get(headwordKey(e.kind, e.text, e.targetLanguage)) || [];
      let best;
      for (const i of candidates) {
        const c = merged[i];
        if (e.kind === "word" && !(sourcesCompatible(c.sourceLanguage, e.sourceLanguage) && sameMeaning(c.meaning, e.meaning))) continue;
        if (best === undefined || Date.parse(c.addedAt) > Date.parse(merged[best].addedAt)) best = i;
      }
      return best;
    };

    let changed = false;
    let added = false;
    for (const e of incoming) {
      if (!isObject(e) || typeof e.id !== "string" || isBlank(e.id) || !KINDS.includes(e.kind) || typeof e.text !== "string" || isBlank(e.text)) {
        counts.invalid++;
        continue;
      }
      let index = byId.get(e.id);
      let bucket = null;
      if (index !== undefined) bucket = sameContent(merged[index], e) ? "same" : "kept";
      else {
        index = findDuplicate(e);
        if (index !== undefined) bucket = "duplicate";
      }
      if (bucket) {
        counts[bucket]++;
        const target = merged[index];
        if (target.kind === "word" && e.kind === "word") {
          const have = target.contexts || [];
          const contexts = unionContexts(have, Array.isArray(e.contexts) ? e.contexts : []);
          if (contexts.length !== have.length) {
            merged[index] = { ...target, contexts: contexts };
            changed = true;
          }
        }
        continue;
      }
      if (merged.length >= MAX_ENTRIES) {
        counts.overCapacity++;
        continue;
      }
      const entry = {
        ...e,
        collocations: Array.isArray(e.collocations) ? e.collocations.slice() : [],
        contexts: unionContexts([], Array.isArray(e.contexts) ? e.contexts : []),
        review: isObject(e.review) ? { ...e.review } : emptyReview()
      };
      merged.push(entry);
      register(entry, merged.length - 1);
      counts.new++;
      changed = true;
      added = true;
    }
    // Stable: saved entries keep their order, new ones go where their time puts them (after saved ones of the same time).
    if (added) merged.sort((a, b) => Date.parse(b.addedAt) - Date.parse(a.addedAt));
    return { counts: counts, entries: merged, changed: changed };
  }

  // ---- details -------------------------------------------------------------------------------

  const clean = (s) => str(s).trim();
  const firstNonEmpty = (a, b) => (clean(a) ? clean(a) : clean(b));

  /** What the details area shows for one entry: only the fields that have text, trimmed. */
  function details(entry) {
    const isWord = entry.kind === "word";
    return {
      text: normalizeText(entry.text),
      reading: clean(entry.reading),
      grammar: [clean(entry.partOfSpeech), clean(entry.register)].filter(Boolean).join(" · "),
      meaning: isWord ? firstNonEmpty(entry.meaning, entry.translation) : firstNonEmpty(entry.translation, entry.meaning),
      nuance: clean(entry.nuance),
      memoryAid: clean(entry.memoryAid),
      collocations: (Array.isArray(entry.collocations) ? entry.collocations : []).map(clean).filter(Boolean).join("; "),
      exampleSource: clean(entry.exampleSource),
      exampleTarget: clean(entry.exampleTarget),
      sourceLanguage: clean(entry.sourceLanguage),
      targetLanguage: clean(entry.targetLanguage)
    };
  }

  // ---- Anki export ---------------------------------------------------------------------------
  // Anki 2.1.54 and later text file: header lines, then one tab-separated row per entry with five double-quoted
  // fields (Front, Back, Tags, Deck, GUID). UTF-8 without a byte order mark, "\n" line ends.

  const ANKI_HEADER = [
    "#separator:Tab",
    "#html:true",
    "#columns:Front\tBack\tTags\tDeck\tGUID",
    "#tags column:3",
    "#deck column:4",
    "#guid column:5"
  ];

  /** HTML text of a field: & < > escaped, CR removed, LF as <br>, TAB as a space. */
  function ankiHtml(text) {
    if (text === null || text === undefined || text === "") return "";
    let out = "";
    for (const ch of String(text)) {
      if (ch === "&") out += "&amp;";
      else if (ch === "<") out += "&lt;";
      else if (ch === ">") out += "&gt;";
      else if (ch === "\r") continue;
      else if (ch === "\n") out += "<br>";
      else if (ch === "\t") out += " ";
      else out += ch;
    }
    return out;
  }

  function ankiQuote(field) {
    return '"' + field.split('"').join('""') + '"';
  }

  /** Lowercase, spaces to hyphens, only [a-z0-9_-] kept. */
  function tagPart(value) {
    let out = "";
    for (const ch of str(value).trim().toLowerCase()) {
      const c = ch === " " ? "-" : ch;
      if (/^[a-z0-9_-]$/.test(c)) out += c;
    }
    return out;
  }

  const BCP47 = /^[A-Za-z]{2,3}(?:[-_][A-Za-z0-9]{1,8})*$/;

  /** The language part of the tag: a BCP-47 tag keeps only its primary subtag (ja-JP -> ja, zh-Hant -> zh). */
  function languageTag(value) {
    const v = str(value).trim();
    if (BCP47.test(v)) return v.split(/[-_]/)[0].toLowerCase();
    return tagPart(v);
  }

  function ankiTags(e) {
    const tags = ["bili-index-translate", e.kind === "word" ? "word" : "sentence"];
    const lang = languageTag(e.sourceLanguage);
    if (lang.length > 0) tags.push("lang-" + lang);
    return tags.join(" ");
  }

  function ankiSentenceFields(e) {
    return [ankiHtml(e.text), ankiHtml(e.translation)];
  }

  function ankiWordFields(e) {
    const lines = [];
    const addIfAny = (html) => {
      if (html.length > 0) lines.push(html);
    };
    const joined = (list) => list.filter((s) => !isBlank(s)).map(ankiHtml).join(" · ");
    addIfAny(ankiHtml(e.reading));
    addIfAny(joined([e.partOfSpeech, e.register]));
    addIfAny(ankiHtml(e.meaning));
    addIfAny(ankiHtml(e.nuance));
    const example = [e.exampleSource, e.exampleTarget].filter((s) => !isBlank(s)).map(ankiHtml);
    if (example.length > 0) lines.push("<i>" + example.join("<br>") + "</i>");
    addIfAny(ankiHtml(e.memoryAid));
    addIfAny(joined(Array.isArray(e.collocations) ? e.collocations : []));
    return [ankiHtml(e.text), lines.join("<br>")];
  }

  /** The Anki text file for these entries, in the order given. */
  function ankiText(entries) {
    let out = "";
    for (const line of ANKI_HEADER) out += line + "\n";
    for (const e of entries) {
      const [front, back] = e.kind === "word" ? ankiWordFields(e) : ankiSentenceFields(e);
      out +=
        [ankiQuote(front), ankiQuote(back), ankiQuote(ankiTags(e)), ankiQuote(DECK_NAME), ankiQuote(GUID_PREFIX + e.id)].join("\t") + "\n";
    }
    return out;
  }

  const CLOZE_BLANK = "____";

  function isValidReviewContext(ctx) {
    return (
      isObject(ctx) &&
      typeof ctx.text === "string" &&
      !isBlank(ctx.text) &&
      Number.isInteger(ctx.start) &&
      Number.isInteger(ctx.end) &&
      ctx.start >= 0 &&
      ctx.start < ctx.end &&
      ctx.end <= ctx.text.length &&
      !splitsSurrogatePair(ctx.text, ctx.start) &&
      !splitsSurrogatePair(ctx.text, ctx.end)
    );
  }

  function contextAddedMs(ctx) {
    const raw = ctx && typeof ctx.addedAt === "string" ? ctx.addedAt : "";
    if (isBlank(raw)) return -Infinity;
    const ms = Date.parse(raw);
    return Number.isFinite(ms) ? ms : -Infinity;
  }

  // Picks the valid context with the newest addedAt; equal timestamps preserve storage order.
  // Invalid newer contexts are skipped without altering stored data.
  function latestValidReviewContext(entry) {
    if (!isObject(entry) || entry.kind !== "word" || !Array.isArray(entry.contexts)) return null;
    let best = null;
    let bestMs = -Infinity;
    for (const ctx of entry.contexts) {
      if (!isValidReviewContext(ctx)) continue;
      const ms = contextAddedMs(ctx);
      if (best === null || ms > bestMs) {
        best = ctx;
        bestMs = ms;
      }
    }
    return best;
  }

  function lastReviewedMs(entry) {
    const raw = entry && isObject(entry.review) ? entry.review.lastAt : "";
    if (typeof raw !== "string" || isBlank(raw)) return -Infinity;
    const ms = Date.parse(raw);
    return Number.isFinite(ms) ? ms : -Infinity;
  }

  function compareOrdinal(a, b) {
    return a < b ? -1 : a > b ? 1 : 0;
  }

  /**
   * Deterministic cross-platform R3 3-sentence offline review selector (exact parity with Desktop ContextReviewPlanner).
   * Selects up to maxQuestions (default 3) distinct senses with valid context sentences:
   * 1) one sense with wrong > 0, 2) one unpracticed sense (right === 0 && wrong === 0), 3) oldest lastAt remaining.
   * Within each bucket: oldest lastAt first (empty earliest), tie-breaking by ordinal id.
   * Q1 & Q3 (indices 0, 2) use mode "meaning"; Q2 (index 1) uses mode "cloze" blanking [start, end) as "____".
   */
  function planReviewRound(entries, maxQuestions = 3) {
    const limit = Math.max(1, Number.isInteger(maxQuestions) ? maxQuestions : 3);
    const eligible = [];
    for (const e of Array.isArray(entries) ? entries : []) {
      if (!isObject(e) || typeof e.id !== "string" || isBlank(e.id)) continue;
      const ctx = latestValidReviewContext(e);
      if (!ctx) continue;
      eligible.push({ entry: e, ctx: ctx, lastMs: lastReviewedMs(e) });
    }
    if (eligible.length === 0) return { questions: [], isContextRound: true, availableContextCount: 0 };

    eligible.sort((a, b) => (a.lastMs !== b.lastMs ? a.lastMs - b.lastMs : compareOrdinal(a.entry.id, b.entry.id)));

    const chosen = [];
    const chosenIds = new Set();
    const tryPick = (pred) => {
      if (chosen.length >= limit) return;
      for (const item of eligible) {
        if (chosenIds.has(item.entry.id) || !pred(item)) continue;
        chosen.push(item);
        chosenIds.add(item.entry.id);
        return;
      }
    };

    tryPick((x) => ((x.entry.review && x.entry.review.wrong) || 0) > 0);
    tryPick((x) => ((x.entry.review && x.entry.review.right) || 0) === 0 && ((x.entry.review && x.entry.review.wrong) || 0) === 0);
    for (const item of eligible) {
      if (chosen.length >= limit) break;
      if (!chosenIds.has(item.entry.id)) {
        chosenIds.add(item.entry.id);
        chosen.push(item);
      }
    }

    const questions = chosen.map((item, i) => {
      const mode = i === 1 ? "cloze" : "meaning";
      const surface = item.ctx.text.slice(item.ctx.start, item.ctx.end);
      const promptText =
        mode === "cloze"
          ? item.ctx.text.slice(0, item.ctx.start) + CLOZE_BLANK + item.ctx.text.slice(item.ctx.end)
          : item.ctx.text;
      return {
        entryId: item.entry.id,
        term: item.entry.text,
        surface: surface,
        meaning: str(item.entry.meaning),
        mode: mode,
        isContextQuestion: true,
        sentence: item.ctx.text,
        start: item.ctx.start,
        end: item.ctx.end,
        evidence: Array.isArray(item.ctx.evidence) ? item.ctx.evidence.slice() : [],
        promptText: promptText
      };
    });

    return { questions: questions, isContextRound: true, availableContextCount: eligible.length };
  }

  function planLegacyFlipRound(entries, maxQuestions = 3) {
    const limit = Math.max(1, Number.isInteger(maxQuestions) ? maxQuestions : 3);
    const list = (Array.isArray(entries) ? entries : [])
      .filter((e) => isObject(e) && typeof e.id === "string" && !isBlank(e.id) && !latestValidReviewContext(e))
      .map((e) => ({ entry: e, lastMs: lastReviewedMs(e) }))
      .sort((a, b) => (a.lastMs !== b.lastMs ? a.lastMs - b.lastMs : compareOrdinal(a.entry.id, b.entry.id)))
      .slice(0, limit)
      .map(({ entry }) => ({
        entryId: entry.id,
        term: entry.text,
        surface: entry.text,
        meaning: str(entry.meaning) || str(entry.translation),
        mode: "legacyFlip",
        isContextQuestion: false,
        sentence: "",
        start: 0,
        end: 0,
        evidence: [],
        promptText: entry.text
      }));
    return { questions: list, isContextRound: false, availableContextCount: 0 };
  }

  function createReviewSession(round, opts = {}) {
    const questions = Array.isArray(round && round.questions) ? round.questions.slice() : [];
    const readOnly = Boolean(opts.readOnly);
    const onRecord = typeof opts.recordReview === "function" ? opts.recordReview : () => ({ ok: false, reason: "failed" });
    const onReloadBeforeRetry = typeof opts.reloadBeforeRetry === "function" ? opts.reloadBeforeRetry : null;
    const ratedIds = new Set();
    let index = 0;
    let revealed = false;
    let lastSaveFailed = false;
    let rememberedCount = 0;
    let practiceAgainCount = 0;
    let skippedCount = 0;

    return {
      get isReadOnly() { return readOnly; },
      get countsTowardHistory() { return !readOnly; },
      get totalCount() { return questions.length; },
      get currentIndex() { return index; },
      get isFinished() { return index >= questions.length; },
      get isRevealed() { return revealed; },
      get lastSaveFailed() { return lastSaveFailed; },
      get rememberedCount() { return rememberedCount; },
      get practiceAgainCount() { return practiceAgainCount; },
      get skippedCount() { return skippedCount; },
      get currentQuestion() { return index < questions.length ? questions[index] : null; },
      reveal() {
        if (index >= questions.length) return false;
        revealed = true;
        return true;
      },
      rate(remembered) {
        if (index >= questions.length) return "noActiveQuestion";
        const q = questions[index];
        if (!revealed) return "notRevealed";
        if (ratedIds.has(q.entryId)) return "alreadyRated";
        if (readOnly) {
          ratedIds.add(q.entryId);
          if (remembered) rememberedCount++; else practiceAgainCount++;
          lastSaveFailed = false;
          index++;
          revealed = false;
          return "readOnlyPracticed";
        }
        if (lastSaveFailed && onReloadBeforeRetry) onReloadBeforeRetry();
        const res = onRecord(q.entryId, Boolean(remembered));
        if (res && res.ok) {
          ratedIds.add(q.entryId);
          if (remembered) rememberedCount++; else practiceAgainCount++;
          lastSaveFailed = false;
          index++;
          revealed = false;
          return "recorded";
        }
        if (res && res.reason === "missing") {
          questions.splice(index, 1);
          lastSaveFailed = false;
          revealed = false;
          return "missing";
        }
        if (res && res.reason === "readOnly") {
          lastSaveFailed = false;
          return "readOnlyPracticed";
        }
        lastSaveFailed = true;
        return "saveFailed";
      },
      skip() {
        if (index >= questions.length) return false;
        skippedCount++;
        lastSaveFailed = false;
        index++;
        revealed = false;
        return true;
      },
      close() {
        index = questions.length;
        revealed = false;
        lastSaveFailed = false;
      }
    };
  }

  const api = {
    SCHEMA_VERSION,
    MAX_ENTRIES,
    WARN_AT,
    STORAGE_KEY,
    BACKUP_PREFIX,
    UPGRADE_BACKUP_PREFIX,
    BACKUP_FORMAT,
    BACKUP_FORMAT_VERSION,
    MAX_BACKUP_BYTES,
    MAX_CONTEXTS,
    DECK_NAME,
    GUID_PREFIX,
    KINDS,
    normalizeText,
    identityKey,
    foldedKey,
    keyOf,
    sameItem,
    languageKey,
    headwordKey,
    sourcesCompatible,
    findHeadword,
    matches,
    filter,
    makeId,
    forSentence,
    forStudyCard,
    sanitizeDraft,
    sanitizeContext,
    makeContext,
    makeEntry,
    parseStore,
    makeStore,
    capacity,
    toggle,
    add,
    addWord,
    addSense,
    addContext,
    recordReview,
    splitsSurrogatePair,
    planReviewRound,
    planLegacyFlipRound,
    createReviewSession,
    CLOZE_BLANK,
    removeIds,
    clear,
    makeBackup,
    readBackup,
    planImport,
    details,
    ankiText,
    ankiHtml,
    languageTag,
    tagPart
  };
  if (typeof module !== "undefined" && module.exports) module.exports = api;
  else root.BiliVocab = api;
})(typeof globalThis !== "undefined" ? globalThis : this);
