// vocabulary.js - the vocabulary book page: list, search, details, reading aloud, delete, clear, the Anki export,
// the backup file (export, import with a preview) and the copies of old data kept by the background worker.
// The page reads chrome.storage.local itself and follows storage.onChanged; every change (delete, clear, import) is a
// message to the background worker, the only writer. The rules (search, details, Anki text, stored format, backup
// format and import plan) are vocab.js.
"use strict";

const V = BiliVocab;
const SPEECH = BiliSpeech;
const I18N = BiliI18n;

const VOICE_WAIT_MS = 1500;
const STATUS_CLEAR_MS = 8000;

function $(id) {
  return document.getElementById(id);
}

let uiLang = I18N.resolveLang("auto");

function tr(key, ...args) {
  return I18N.translate(uiLang, key, ...args);
}

const state = {
  status: "ok", // ok, readOnly or unreadable (see VOCAB.parseStore)
  entries: [], // newest first
  loadFailed: false,
  query: "",
  selected: new Set(),
  currentId: null,
  busy: false,
  schemaVersion: 0, // of the stored book (1 until the background writes it as version 2)
  noRoom: false, // a write failed with noRoomForUpgrade: show how to continue
  preview: null, // a backup file read and waiting for "Import": { name, backup, counts, changed }
  copies: [], // the vocabularyBackup-* values in storage: { key, time, status, count }
  review: null, // active offline 3-sentence review session state
  reviewSaving: false
};

// ---- messages to the reader --------------------------------------------------------------------

let statusTimer = null;

function say(text, isError) {
  const el = $("status");
  el.textContent = text;
  el.className = isError ? "err" : "ok";
  clearTimeout(statusTimer);
  statusTimer = setTimeout(() => {
    el.textContent = "";
    el.className = "";
  }, STATUS_CLEAR_MS);
}

function reasonText(res) {
  const reason = res && res.reason;
  if (reason === "readOnly") return tr("vocab.readOnly");
  if (reason === "unreadable") return tr("vocab.unreadable");
  if (reason === "noRoomForUpgrade") return tr("vocab.noRoomForUpgrade");
  if (reason === "tooNew") return tr("vocab.importTooNew");
  if (reason === "invalid") return tr("vocab.importNotBackup");
  if (reason === "full") return tr("vocab.full", res.count);
  return tr("vocab.saveFailed");
}

// ---- data ----------------------------------------------------------------------------------------

function applyRaw(raw) {
  const parsed = V.parseStore(raw);
  state.status = parsed.status;
  state.schemaVersion = parsed.schemaVersion;
  if (parsed.status === "ok" && parsed.schemaVersion >= V.SCHEMA_VERSION) state.noRoom = false; // upgraded (by any tab)
  state.entries = parsed.entries;
  state.loadFailed = false;
  const ids = new Set(state.entries.map((e) => e.id));
  for (const id of Array.from(state.selected)) if (!ids.has(id)) state.selected.delete(id);
  render();
}

async function load() {
  try {
    const res = await chrome.storage.local.get(V.STORAGE_KEY);
    applyRaw(res[V.STORAGE_KEY]);
  } catch (_) {
    state.loadFailed = true;
    render();
  }
}

function visibleEntries() {
  return V.filter(state.entries, state.query);
}

function canWrite() {
  return state.status === "ok" && !state.loadFailed;
}

// ---- rendering -----------------------------------------------------------------------------------

function applyStaticText() {
  document.documentElement.lang = uiLang;
  document.title = tr("vocab.title") + " - Bili Index Translate";
  for (const el of document.querySelectorAll("[data-t]")) el.textContent = tr(el.dataset.t);
  for (const el of document.querySelectorAll("[data-t-placeholder]")) el.placeholder = tr(el.dataset.tPlaceholder);
}

function bannerState() {
  if (state.loadFailed) return { text: tr("vocab.loadFailed"), error: true };
  if (state.status === "unreadable") return { text: tr("vocab.bannerUnreadable"), error: true };
  if (state.status === "readOnly") return { text: tr("vocab.bannerReadOnly"), error: false };
  const level = V.capacity(state.entries.length);
  if (level === "full") return { text: tr("vocab.isFull", state.entries.length, V.MAX_ENTRIES), error: true };
  if (level === "near") return { text: tr("vocab.nearFull", state.entries.length, V.MAX_ENTRIES), error: false };
  return { text: "", error: false };
}

function snippet(text, max) {
  const s = V.normalizeText(text);
  return s.length > max ? s.slice(0, max) + "…" : s;
}

function kindLabel(entry) {
  return tr(entry.kind === "word" ? "vocab.kindWord" : "vocab.kindSentence");
}

function renderList(visible) {
  const list = $("list");
  const active = document.activeElement;
  const focusId = active && list.contains(active) ? active.dataset.id : null;
  const focusClass = active && list.contains(active) ? (active.classList.contains("pick") ? "pick" : "open") : null;

  list.textContent = "";
  list.setAttribute("aria-label", tr("vocab.listLabel"));
  for (const entry of visible) {
    const d = V.details(entry);
    const li = document.createElement("li");

    const pick = document.createElement("input");
    pick.type = "checkbox";
    pick.className = "pick";
    pick.dataset.id = entry.id;
    pick.checked = state.selected.has(entry.id);
    pick.disabled = !canWrite();
    pick.setAttribute("aria-label", tr("vocab.pick", snippet(d.text, 60)));

    const open = document.createElement("button");
    open.type = "button";
    open.className = "open";
    open.dataset.id = entry.id;
    open.setAttribute("aria-current", entry.id === state.currentId ? "true" : "false");
    const kind = document.createElement("span");
    kind.className = "kind";
    kind.textContent = kindLabel(entry);
    const t = document.createElement("span");
    t.className = "t";
    t.textContent = snippet(d.text, 140);
    open.appendChild(kind);
    open.appendChild(t);
    // The meaning tells apart the several senses saved for one word; the sentence count says what each one has.
    const nContexts = Array.isArray(entry.contexts) ? entry.contexts.length : 0;
    const meaningLine = [d.meaning ? snippet(d.meaning, 200) : "", nContexts > 0 ? tr("vocab.menuContexts", nContexts) : ""].filter(Boolean).join(" · ");
    if (meaningLine) {
      const m = document.createElement("span");
      m.className = "m";
      m.textContent = meaningLine;
      open.appendChild(m);
    }

    li.appendChild(pick);
    li.appendChild(open);
    list.appendChild(li);
  }
  if (focusId) {
    const again = list.querySelector("." + focusClass + '[data-id="' + CSS.escape(focusId) + '"]');
    if (again) again.focus();
  }
}

function speakerIcon() {
  const NS = "http://www.w3.org/2000/svg";
  const svg = document.createElementNS(NS, "svg");
  svg.setAttribute("viewBox", "0 0 16 16");
  svg.setAttribute("fill", "none");
  svg.setAttribute("stroke", "currentColor");
  svg.setAttribute("stroke-width", "1.5");
  svg.setAttribute("stroke-linecap", "round");
  svg.setAttribute("stroke-linejoin", "round");
  svg.setAttribute("aria-hidden", "true");
  for (const d of ["M2.5 6v4h2.8L9 13V3L5.3 6H2.5Z", "M11.3 5.5a3.5 3.5 0 0 1 0 5", "M13.2 3.6a6 6 0 0 1 0 8.8"]) {
    const p = document.createElementNS(NS, "path");
    p.setAttribute("d", d);
    svg.appendChild(p);
  }
  return svg;
}

function speakButton(labelKey, text, lang) {
  const btn = document.createElement("button");
  btn.type = "button";
  btn.className = "speak";
  btn.title = tr(labelKey);
  btn.setAttribute("aria-label", tr(labelKey));
  btn.appendChild(speakerIcon());
  btn.addEventListener("click", (e) => speak(text, lang, e.shiftKey));
  return btn;
}

function addRow(dl, label, value) {
  if (!value) return;
  const dt = document.createElement("dt");
  dt.textContent = label;
  const dd = document.createElement("dd");
  if (typeof value === "string") dd.textContent = value;
  else dd.appendChild(value);
  dl.appendChild(dt);
  dl.appendChild(dd);
}

// A saved sentence as pieces of text: the chosen word in bold (<b>) and the clue phrases highlighted (<mark>).
// A position outside the text, or a clue that is not found in it, simply marks nothing: the sentence is shown as it is.
function contextNode(context) {
  const text = String(context.text);
  const marks = [];
  const evidence = Array.isArray(context.evidence) ? context.evidence : [];
  for (const phrase of evidence) {
    if (typeof phrase !== "string" || phrase === "") continue;
    const at = text.indexOf(phrase);
    if (at >= 0) marks.push([at, at + phrase.length]);
  }
  const hasBold =
    Number.isInteger(context.start) &&
    Number.isInteger(context.end) &&
    context.start >= 0 &&
    context.start < context.end &&
    context.end <= text.length &&
    !V.splitsSurrogatePair(text, context.start) &&
    !V.splitsSurrogatePair(text, context.end);
  const bold = hasBold ? [context.start, context.end] : null;
  const cuts = new Set([0, text.length]);
  for (const [a, b] of marks) {
    cuts.add(a);
    cuts.add(b);
  }
  if (bold) {
    cuts.add(bold[0]);
    cuts.add(bold[1]);
  }
  const points = Array.from(cuts).sort((x, y) => x - y);
  const line = document.createElement("div");
  line.className = "ctx";
  for (let i = 0; i + 1 < points.length; i++) {
    const a = points[i];
    const b = points[i + 1];
    const piece = text.slice(a, b);
    const isBold = !!bold && a >= bold[0] && b <= bold[1];
    const isMark = marks.some(([x, y]) => a >= x && b <= y);
    let node;
    if (isBold) {
      node = document.createElement("b");
      node.textContent = piece;
    } else {
      node = document.createElement("span");
      node.textContent = piece;
    }
    if (isMark) {
      const mark = document.createElement("mark");
      mark.appendChild(node);
      node = mark;
    }
    line.appendChild(node);
  }
  return line;
}

function renderDetail(entry) {
  const body = $("detailBody");
  body.textContent = "";
  if (!entry) {
    const p = document.createElement("p");
    p.id = "detailEmpty";
    p.textContent = tr("vocab.detailEmpty");
    body.appendChild(p);
    return;
  }
  const d = V.details(entry);
  const lang = d.sourceLanguage || SPEECH.guessLanguage(d.text);

  const head = document.createElement("div");
  head.className = "head";
  const big = document.createElement("div");
  big.className = "big";
  big.id = "detailText";
  big.textContent = d.text;
  head.appendChild(big);
  head.appendChild(speakButton("vocab.speak", d.text, lang));
  body.appendChild(head);

  const dl = document.createElement("dl");
  addRow(dl, tr("vocab.d.reading"), d.reading);
  addRow(dl, tr("vocab.d.grammar"), d.grammar);
  addRow(dl, tr(entry.kind === "word" ? "vocab.d.meaning" : "vocab.d.translation"), d.meaning);
  addRow(dl, tr("vocab.d.nuance"), d.nuance);
  addRow(dl, tr("vocab.d.memory"), d.memoryAid);
  addRow(dl, tr("vocab.d.colloc"), d.collocations);
  if (d.exampleSource || d.exampleTarget) {
    const wrap = document.createElement("div");
    if (d.exampleSource) {
      const line = document.createElement("div");
      line.className = "line";
      const span = document.createElement("span");
      span.textContent = d.exampleSource;
      line.appendChild(span);
      line.appendChild(speakButton("vocab.speakExample", d.exampleSource, lang));
      wrap.appendChild(line);
    }
    if (d.exampleTarget) {
      const tgt = document.createElement("div");
      tgt.textContent = d.exampleTarget;
      wrap.appendChild(tgt);
    }
    addRow(dl, tr("vocab.d.example"), wrap);
  }
  const contexts = Array.isArray(entry.contexts) ? entry.contexts.filter((c) => c && typeof c.text === "string" && c.text !== "") : [];
  if (contexts.length > 0) {
    const wrap = document.createElement("div");
    wrap.className = "contexts";
    for (const c of contexts) wrap.appendChild(contextNode(c));
    addRow(dl, tr("vocab.d.contexts"), wrap);
  }
  const review = entry.review;
  if (review && review.right + review.wrong > 0) addRow(dl, tr("vocab.d.review"), tr("vocab.reviewCount", review.right, review.wrong));
  addRow(dl, tr("vocab.d.source"), d.sourceLanguage);
  addRow(dl, tr("vocab.d.target"), d.targetLanguage);
  let added = entry.addedAt;
  try {
    added = new Date(entry.addedAt).toLocaleString(uiLang);
  } catch (_) {}
  addRow(dl, tr("vocab.d.added"), added);
  body.appendChild(dl);
}

function render() {
  applyStaticText();
  const visible = visibleEntries();
  const total = state.entries.length;
  const filtered = state.query.trim() !== "";

  if (!visible.some((e) => e.id === state.currentId)) state.currentId = visible.length ? visible[0].id : null;

  const banner = bannerState();
  $("banner").textContent = banner.text;
  $("banner").classList.toggle("err", banner.error);
  $("count").textContent = filtered
    ? tr("vocab.countFiltered", visible.length, total, V.MAX_ENTRIES)
    : tr("vocab.count", total, V.MAX_ENTRIES);

  renderList(visible);
  const empty = $("empty");
  empty.textContent = total === 0 ? (state.loadFailed || state.status === "unreadable" ? "" : tr("vocab.empty")) : visible.length === 0 ? tr("vocab.noMatch") : "";
  renderDetail(state.entries.find((e) => e.id === state.currentId) || null);
  renderUpgradePanel();
  renderPreview();
  renderReview();
  renderCopies();
  updateActions(visible);
}

// ---- backup: upgrade notice, import preview, copies of old data ----------------------------------

// A version 1 book that could not be upgraded because there is no room to keep a copy of it: say what to do.
function renderUpgradePanel() {
  const show = state.noRoom && state.status === "ok" && !state.loadFailed;
  $("upgradePanel").hidden = !show;
  $("upgradeText").textContent = show ? tr("vocab.noRoomPanel") : "";
}

function countsText(key, c) {
  return tr(key, c.new, c.same + c.duplicate, c.kept, c.overCapacity, c.invalid);
}

function renderPreview() {
  const p = state.preview;
  $("importPreview").hidden = !p;
  if (!p) {
    $("importTitle").textContent = "";
    $("importCounts").textContent = "";
    $("importHint").textContent = "";
    return;
  }
  $("importTitle").textContent = tr("vocab.importPreviewTitle", p.name);
  $("importCounts").textContent = countsText("vocab.importCounts", p.counts) + (p.changed ? "" : " — " + tr("vocab.importNothing"));
  $("importHint").textContent = tr("vocab.importHint");
}

const COPY_TIME = /\d{4}-\d{2}-\d{2}T[\d:.]+Z/;

// The time a copy was made, from its key (vocabularyBackup-v1-<ISO time>[-n] or vocabularyBackup-<ISO time>[-n]).
function copyTime(key) {
  const m = COPY_TIME.exec(key);
  if (!m) return "";
  try {
    return new Date(m[0]).toLocaleString(uiLang);
  } catch (_) {
    return m[0];
  }
}

function copyLabel(copy) {
  const time = copy.time || tr("vocab.copyTimeUnknown");
  if (copy.status === "ok") return tr("vocab.copyLine", time, copy.count);
  return tr(copy.status === "readOnly" ? "vocab.copyNewer" : "vocab.copyUnreadable", time);
}

function renderCopies() {
  const list = $("copyList");
  list.textContent = "";
  $("copies").hidden = state.copies.length === 0;
  for (const copy of state.copies) {
    const li = document.createElement("li");
    const label = document.createElement("span");
    label.textContent = copyLabel(copy);
    const btn = document.createElement("button");
    btn.type = "button";
    btn.className = "copyExport";
    btn.dataset.key = copy.key;
    btn.disabled = state.busy;
    btn.textContent = tr("vocab.copyExport");
    btn.setAttribute("aria-label", tr("vocab.copyExportLabel", copyLabel(copy)));
    li.appendChild(label);
    li.appendChild(btn);
    list.appendChild(li);
  }
}

// What the copy is: unreadable when the stored value is not a vocabulary book value (parseStore says so, and a missing or null value is no book).
function parseCopy(value) {
  return value === undefined || value === null ? { status: "unreadable", entries: [] } : V.parseStore(value);
}

// Lists the vocabularyBackup-* values (read-only: nothing here deletes or changes them). Newest first.
async function loadCopies() {
  try {
    const area = chrome.storage.local;
    let all;
    if (typeof area.getKeys === "function") {
      const keys = (await area.getKeys()).filter((k) => k.startsWith(V.BACKUP_PREFIX));
      all = keys.length > 0 ? await area.get(keys) : {};
    } else {
      all = await area.get(null);
    }
    const copies = [];
    for (const key of Object.keys(all)) {
      if (!key.startsWith(V.BACKUP_PREFIX)) continue;
      const parsed = parseCopy(all[key]);
      const stamp = COPY_TIME.exec(key);
      copies.push({ key: key, time: copyTime(key), status: parsed.status, count: parsed.entries.length, sort: stamp ? stamp[0] : "" });
    }
    copies.sort((a, b) => (a.sort < b.sort ? 1 : a.sort > b.sort ? -1 : a.key < b.key ? 1 : -1));
    state.copies = copies;
  } catch (_) {
    state.copies = [];
    say(tr("vocab.copiesFailed"), true);
  }
  renderCopies();
}

// The buttons that depend on the selection and the list, without rebuilding the list.
function updateActions(visible) {
  visible = visible || visibleEntries();
  const filtered = state.query.trim() !== "";
  const selectedVisible = visible.filter((e) => state.selected.has(e.id));

  $("export").textContent = tr(filtered ? "vocab.exportFiltered" : "vocab.exportAll", visible.length);
  $("export").disabled = state.busy || state.loadFailed || state.status === "unreadable" || visible.length === 0;
  if ($("reviewStart")) $("reviewStart").disabled = state.busy || state.loadFailed || state.status === "unreadable" || state.entries.length === 0;
  // A backup is the whole book as version 2. A book from a newer version is not backed up here (that would drop what
  // the newer version added); its copies, if any, are exported as they are.
  const canBackup = !state.busy && !state.loadFailed && state.status === "ok" && state.entries.length > 0;
  $("backupExport").disabled = !canBackup;
  $("upgradeBackup").disabled = !canBackup;
  $("upgradeSkip").disabled = state.busy || !canWrite();
  $("backupImport").disabled = state.busy || !canWrite();
  $("importConfirm").disabled = state.busy || !canWrite() || !state.preview || !state.preview.changed;
  $("importCancel").disabled = state.busy;
  for (const btn of $("copyList").querySelectorAll("button.copyExport")) btn.disabled = state.busy;
  $("delete").disabled = state.busy || !canWrite() || selectedVisible.length === 0;
  $("clear").disabled = state.busy || !canWrite() || state.entries.length === 0;
  // Only unreadable data can be backed up and replaced by an empty book; newer data waits for an update.
  $("reset").hidden = state.loadFailed || state.status !== "unreadable";
  $("reset").disabled = state.busy;
  const all = $("selectAll");
  all.disabled = !canWrite() || visible.length === 0;
  all.checked = visible.length > 0 && selectedVisible.length === visible.length;
}

// ---- reading aloud -------------------------------------------------------------------------------

let speechSeq = 0;

// Like the panels in the page: a voice of the text's language, or nothing and a notice (a voice of another
// language would read the text as garbage).
function speak(text, lang, slow) {
  if (!text) return;
  const seq = ++speechSeq;
  try {
    if ("speechSynthesis" in window) window.speechSynthesis.cancel();
  } catch (_) {}
  if (!("speechSynthesis" in window) || typeof SpeechSynthesisUtterance === "undefined") {
    say(tr("study.noSpeech"), true);
    return;
  }
  SPEECH.waitForVoices(window.speechSynthesis, VOICE_WAIT_MS).then((voices) => {
    if (seq !== speechSeq) return;
    const voice = SPEECH.pickVoice(voices, lang);
    if (!voice) {
      say(tr("speech.noVoice", SPEECH.languageName(lang, uiLang)), true);
      return;
    }
    try {
      const utter = new SpeechSynthesisUtterance(text);
      utter.lang = lang;
      utter.voice = voice;
      utter.rate = slow ? 0.68 : 0.96;
      window.speechSynthesis.speak(utter);
    } catch (_) {
      say(tr("study.speechBlocked"), true);
    }
  });
}

// ---- actions -------------------------------------------------------------------------------------

function pad(n) {
  return String(n).padStart(2, "0");
}

function dateStamp() {
  const now = new Date();
  return now.getFullYear() + pad(now.getMonth() + 1) + pad(now.getDate());
}

// Saves text as a file through a link with a download name (needs no extra permission). A string becomes UTF-8 without a byte
// order mark: a mark in front of #separator can break Anki's header, and a JSON file does not need one.
function saveText(name, text, type) {
  const blob = new Blob([text], { type: type });
  const url = URL.createObjectURL(blob);
  const a = document.createElement("a");
  a.href = url;
  a.download = name;
  a.hidden = true;
  document.body.appendChild(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10000);
}

function exportAnki() {
  const entries = visibleEntries();
  if (entries.length === 0) return;
  const name = "BiliIndexTranslate-anki-" + dateStamp() + ".txt";
  saveText(name, V.ankiText(entries), "text/plain;charset=utf-8");
  say(tr("vocab.exported", entries.length, name), false);
}

function exportedBy() {
  try {
    return "extension " + chrome.runtime.getManifest().version;
  } catch (_) {
    return "extension";
  }
}

const JSON_TYPE = "application/json;charset=utf-8";

// The whole book (not the filtered list) as a backup file: only the vocabulary entries, nothing else.
function exportBackup() {
  if (state.loadFailed || state.status !== "ok" || state.entries.length === 0) return;
  const name = "bili-index-translate-vocabulary-" + dateStamp() + ".json";
  const backup = V.makeBackup(state.entries, exportedBy(), new Date().toISOString());
  saveText(name, JSON.stringify(backup, null, 2), JSON_TYPE);
  say(tr("vocab.backupExported", state.entries.length, name), false);
}

// A copy of old data as a file. A readable one becomes a backup file (import restores it); one that cannot be read, or
// that a newer version wrote, is saved exactly as stored inside a small wrapper that says it is raw data.
async function exportCopy(key) {
  let value;
  try {
    const got = await chrome.storage.local.get(key);
    if (!Object.prototype.hasOwnProperty.call(got, key)) throw new Error("gone");
    value = got[key];
  } catch (_) {
    say(tr("vocab.copiesFailed"), true);
    await loadCopies();
    return;
  }
  const parsed = parseCopy(value);
  const at = new Date().toISOString();
  if (parsed.status === "ok") {
    const name = "bili-index-translate-vocabulary-copy-" + dateStamp() + ".json";
    saveText(name, JSON.stringify(V.makeBackup(parsed.entries, exportedBy(), at), null, 2), JSON_TYPE);
    say(tr("vocab.copyExported", parsed.entries.length, name), false);
    return;
  }
  const name = "bili-index-translate-vocabulary-raw-" + dateStamp() + ".json";
  const raw = {
    format: "bili-index-translate/vocabulary-raw-data",
    note: "Raw data exactly as it was stored in the browser. This is not a vocabulary backup and cannot be imported. 这是浏览器里原样存下的原始数据，不是生词本备份，不能导入。",
    storageKey: key,
    exportedAt: at,
    exportedBy: exportedBy(),
    data: value === undefined ? null : value
  };
  saveText(name, JSON.stringify(raw, null, 2), JSON_TYPE);
  say(tr("vocab.copyExportedRaw", name), false);
}

async function send(message) {
  state.busy = true;
  updateActions();
  try {
    const res = await chrome.runtime.sendMessage(message);
    if (res && res.reason === "noRoomForUpgrade") state.noRoom = true;
    return res;
  } catch (_) {
    return null;
  } finally {
    state.busy = false;
  }
}

// Review saves use their own per-session saving lock instead of global state.busy so closing and
// immediately starting a new review round is never blocked by a draining request from an older session.
async function sendReview(message) {
  try {
    const res = await chrome.runtime.sendMessage(message);
    if (res && res.reason === "noRoomForUpgrade") state.noRoom = true;
    return res;
  } catch (_) {
    return null;
  }
}

async function deleteSelected() {
  const ids = visibleEntries().filter((e) => state.selected.has(e.id)).map((e) => e.id);
  if (ids.length === 0) return;
  const res = await send({ type: "BILI_VOCAB_DELETE", ids: ids });
  if (res && res.ok) {
    for (const id of ids) state.selected.delete(id);
    say(tr("vocab.deleted", res.removed), false);
  } else {
    say(reasonText(res), true);
  }
  await load();
}

async function clearAll() {
  if (state.entries.length === 0) return;
  if (!window.confirm(tr("vocab.clearConfirm", state.entries.length))) return;
  const res = await send({ type: "BILI_VOCAB_CLEAR" });
  if (res && res.ok) {
    state.selected.clear();
    say(tr("vocab.cleared"), false);
  } else {
    say(reasonText(res), true);
  }
  await load();
}

// Unreadable data: the background keeps it under a backup key exactly as it is and starts an empty book.
async function resetBook() {
  if (state.status !== "unreadable") return;
  if (!window.confirm(tr("vocab.resetConfirm"))) return;
  const res = await send({ type: "BILI_VOCAB_RESET" });
  if (res && res.ok) {
    state.selected.clear();
    say(tr("vocab.resetDone", res.backupKey), false);
  } else {
    say(reasonText(res), true);
  }
  await load();
}

// The chosen backup file: read it, say what an import would do (a preview; nothing is sent yet).
async function chooseBackup() {
  const input = $("importFile");
  const file = input.files && input.files[0];
  input.value = ""; // choosing the same file again must fire "change" again
  state.preview = null;
  render();
  if (!file || !canWrite()) return;
  if (file.size > V.MAX_BACKUP_BYTES) {
    say(tr("vocab.importTooBig", V.MAX_BACKUP_BYTES / (1024 * 1024)), true);
    return;
  }
  let text;
  try {
    text = await file.text();
  } catch (_) {
    say(tr("vocab.importReadFailed"), true);
    return;
  }
  let backup;
  try {
    backup = JSON.parse(text.charCodeAt(0) === 0xfeff ? text.slice(1) : text);
  } catch (_) {
    say(tr("vocab.importNotBackup"), true);
    return;
  }
  const read = V.readBackup(backup);
  if (!read.ok) {
    say(reasonText({ reason: read.reason === "tooNew" ? "tooNew" : "invalid" }), true);
    return;
  }
  const plan = V.planImport(state.entries, read.entries, read.invalid);
  state.preview = { name: String(file.name || ""), backup: backup, counts: plan.counts, changed: plan.changed };
  render();
}

function cancelImport() {
  state.preview = null;
  render();
}

// Only now is anything sent. The background plans the import again against what is stored at that moment.
async function confirmImport() {
  const p = state.preview;
  if (!p || !p.changed || !canWrite()) return;
  const res = await send({ type: "BILI_VOCAB_IMPORT", backup: p.backup });
  if (res && res.ok) {
    state.preview = null;
    say(res.changed ? countsText("vocab.importDone", res.counts) : tr("vocab.importNoChange"), false);
  } else {
    if (res && (res.reason === "tooNew" || res.reason === "invalid")) state.preview = null;
    say(reasonText(res), true);
  }
  await load();
}

// The reader chose to upgrade a version 1 book although no copy of it could be kept.
async function upgradeWithoutCopy() {
  if (!canWrite()) return;
  if (!window.confirm(tr("vocab.upgradeSkipConfirm"))) return;
  const res = await send({ type: "BILI_VOCAB_UPGRADE", skipSnapshot: true });
  if (res && res.ok) {
    state.noRoom = false;
    say(tr("vocab.upgradeDone"), false);
  } else {
    say(reasonText(res), true);
  }
  await load();
}

// ---- R3 offline 3-sentence review ----------------------------------------------------------------

let reviewSessionSeq = 0;
let reviewAttemptSeq = 0;

function nextReviewAttemptId(sessionId, entryId) {
  return "rev-" + sessionId + "-" + (++reviewAttemptSeq) + "-" + entryId;
}

function startReview() {
  if (state.entries.length === 0) {
    say(tr("vocab.reviewEmpty"), true);
    return;
  }
  let round = V.planReviewRound(state.entries);
  if (round.questions.length === 0) {
    round = V.planLegacyFlipRound(state.entries);
  } else if (round.questions.length < 3) {
    say(tr("vocab.reviewNeedMore", round.questions.length), false);
  }
  if (round.questions.length === 0) {
    say(tr("vocab.reviewEmpty"), true);
    return;
  }
  const sessionId = ++reviewSessionSeq;
  state.reviewSaving = false;
  state.review = {
    sessionId: sessionId,
    questions: round.questions.slice(),
    readOnly: state.status !== "ok",
    index: 0,
    revealed: false,
    errorKind: null, // null | "saveFailed" | "unknown"
    attemptId: null,
    ratedIds: new Set(),
    remembered: 0,
    again: 0,
    skipped: 0
  };
  renderReview();
}

function formatClozeReveal(q) {
  const answer = q.surface || q.term;
  const showLemma = q.term && q.term.toLowerCase() !== answer.toLowerCase();
  return answer + (showLemma ? " (" + q.term + ")" : "") + " — " + q.meaning;
}

function renderReview() {
  const panel = $("reviewPanel");
  if (!panel) return;
  const r = state.review;
  if (!r || r.index >= r.questions.length) {
    panel.hidden = true;
    return;
  }
  const q = r.questions[r.index];
  panel.hidden = false;
  $("reviewTitle").textContent = tr(
    q.isContextQuestion ? "vocab.reviewProgress" : "vocab.reviewProgressLegacy",
    r.index + 1,
    r.questions.length
  );
  $("reviewReadOnly").hidden = !r.readOnly;
  const promptEl = $("reviewPrompt");
  promptEl.textContent = "";
  if (q.mode === "meaning" && q.isContextQuestion && q.start >= 0 && q.end <= q.sentence.length) {
    if (q.start > 0) {
      const pre = document.createElement("span");
      pre.textContent = q.sentence.slice(0, q.start);
      promptEl.appendChild(pre);
    }
    const b = document.createElement("b");
    b.textContent = q.sentence.slice(q.start, q.end);
    promptEl.appendChild(b);
    if (q.end < q.sentence.length) {
      const post = document.createElement("span");
      post.textContent = q.sentence.slice(q.end);
      promptEl.appendChild(post);
    }
  } else {
    promptEl.textContent = q.promptText;
  }

  const blockRate = state.reviewSaving || r.errorKind === "unknown";
  $("reviewAnswer").hidden = !r.revealed;
  $("reviewReveal").hidden = r.revealed;
  $("reviewRemember").hidden = !r.revealed;
  $("reviewAgain").hidden = !r.revealed;
  $("reviewRemember").disabled = blockRate;
  $("reviewAgain").disabled = blockRate;
  $("reviewSkip").disabled = state.reviewSaving;
  $("reviewError").hidden = !r.errorKind;
  $("reviewError").textContent =
    r.errorKind === "unknown"
      ? tr("vocab.reviewUnknown")
      : r.errorKind === "saveFailed"
        ? tr("vocab.reviewSaveFailed")
        : "";

  if (r.revealed) {
    $("reviewMeaning").textContent = q.mode === "cloze" ? formatClozeReveal(q) : q.meaning;
    const evEl = $("reviewEvidence");
    if (Array.isArray(q.evidence) && q.evidence.length > 0) {
      evEl.hidden = false;
      evEl.textContent = tr("vocab.reviewEvidence", q.evidence.join(" · "));
    } else {
      evEl.hidden = true;
      evEl.textContent = "";
    }
  }
}

function revealReview() {
  if (!state.review || state.reviewSaving) return;
  state.review.revealed = true;
  renderReview();
}

async function rateReview(remembered) {
  const r = state.review;
  if (!r || !r.revealed || state.reviewSaving || r.errorKind === "unknown" || r.index >= r.questions.length) return;
  const q = r.questions[r.index];
  if (r.ratedIds.has(q.entryId)) return;

  if (r.readOnly) {
    r.ratedIds.add(q.entryId);
    if (remembered) r.remembered++; else r.again++;
    r.errorKind = null;
    r.attemptId = null;
    r.index++;
    r.revealed = false;
    finishOrRenderReview();
    return;
  }

  const capturedSessionId = r.sessionId;
  const capturedIndex = r.index;
  const capturedEntryId = q.entryId;
  const attemptId = r.attemptId || nextReviewAttemptId(capturedSessionId, capturedEntryId);
  r.attemptId = attemptId;

  state.reviewSaving = true;
  renderReview();
  try {
    if (r.errorKind === "saveFailed") await load();
    if (state.review !== r || r.sessionId !== capturedSessionId || r.index !== capturedIndex || r.questions[capturedIndex] !== q) return;

    const res = await sendReview({ type: "BILI_VOCAB_REVIEW", id: capturedEntryId, correct: Boolean(remembered), attemptId: attemptId });
    // Drop late callbacks if the session was closed, restarted, or moved while awaiting.
    if (state.review !== r || r.sessionId !== capturedSessionId || r.index !== capturedIndex || r.questions[capturedIndex] !== q) return;

    if (res && res.ok) {
      r.ratedIds.add(capturedEntryId);
      if (remembered) r.remembered++; else r.again++;
      r.errorKind = null;
      r.attemptId = null;
      r.index++;
      r.revealed = false;
      finishOrRenderReview();
      return;
    }

    if (res && res.reason === "missing") {
      r.questions.splice(capturedIndex, 1);
      r.errorKind = null;
      r.attemptId = null;
      r.revealed = false;
      say(tr("vocab.reviewMissing"), false);
      if (r.index >= r.questions.length) {
        state.review = null;
      }
      renderReview();
      return;
    }

    if (res && res.reason === "readOnly") {
      r.readOnly = true;
      r.errorKind = null;
      r.attemptId = null;
      say(tr("vocab.reviewReadOnly"), false);
      renderReview();
      return;
    }

    if (res && res.ok === false) {
      // Explicit write rejection ("failed" / "noRoomForUpgrade"): safe to retry with the same attemptId.
      r.errorKind = "saveFailed";
      renderReview();
      return;
    }

    // res is null/undefined: receipt lost, commit state is unknown. Reload first; do NOT allow blind double-count retry.
    await load();
    if (state.review !== r || r.sessionId !== capturedSessionId || r.index !== capturedIndex || r.questions[capturedIndex] !== q) return;
    if (!state.entries.some((e) => e.id === capturedEntryId)) {
      r.questions.splice(capturedIndex, 1);
      r.errorKind = null;
      r.attemptId = null;
      r.revealed = false;
      say(tr("vocab.reviewMissing"), false);
      if (r.index >= r.questions.length) state.review = null;
      renderReview();
      return;
    }
    r.errorKind = "unknown";
    renderReview();
  } finally {
    if (state.review === r && r.sessionId === capturedSessionId) {
      state.reviewSaving = false;
      renderReview();
    }
  }
}

function skipReview() {
  const r = state.review;
  if (!r || state.reviewSaving || r.index >= r.questions.length) return;
  r.skipped++;
  r.errorKind = null;
  r.attemptId = null;
  r.index++;
  r.revealed = false;
  finishOrRenderReview();
}

function closeReview() {
  reviewSessionSeq++;
  state.reviewSaving = false;
  state.review = null;
  renderReview();
}

function finishOrRenderReview() {
  const r = state.review;
  if (r && r.index >= r.questions.length) {
    say(tr("vocab.reviewDone", r.remembered, r.again, r.skipped), false);
    state.review = null;
  }
  renderReview();
}

// ---- start ---------------------------------------------------------------------------------------

function applyLanguage(setting) {
  uiLang = I18N.resolveLang(setting);
  render();
}

document.addEventListener("DOMContentLoaded", async () => {
  try {
    const cfg = await chrome.storage.sync.get({ uiLang: "auto" });
    uiLang = I18N.resolveLang(cfg.uiLang);
  } catch (_) {}
  applyStaticText();

  $("search").addEventListener("input", () => {
    state.query = $("search").value;
    const visible = new Set(visibleEntries().map((e) => e.id));
    for (const id of Array.from(state.selected)) if (!visible.has(id)) state.selected.delete(id);
    render();
  });
  $("list").addEventListener("click", (e) => {
    const open = e.target.closest && e.target.closest("button.open");
    if (!open) return;
    state.currentId = open.dataset.id;
    for (const b of $("list").querySelectorAll("button.open")) b.setAttribute("aria-current", b === open ? "true" : "false");
    renderDetail(state.entries.find((x) => x.id === state.currentId) || null);
  });
  $("list").addEventListener("change", (e) => {
    const pick = e.target;
    if (!pick || !pick.classList || !pick.classList.contains("pick")) return;
    if (pick.checked) state.selected.add(pick.dataset.id);
    else state.selected.delete(pick.dataset.id);
    updateActions();
  });
  $("selectAll").addEventListener("change", () => {
    const visible = visibleEntries();
    if ($("selectAll").checked) for (const e of visible) state.selected.add(e.id);
    else for (const e of visible) state.selected.delete(e.id);
    for (const box of $("list").querySelectorAll("input.pick")) box.checked = state.selected.has(box.dataset.id);
    updateActions(visible);
  });
  if ($("reviewStart")) $("reviewStart").addEventListener("click", startReview);
  if ($("reviewReveal")) $("reviewReveal").addEventListener("click", revealReview);
  if ($("reviewRemember")) $("reviewRemember").addEventListener("click", () => rateReview(true));
  if ($("reviewAgain")) $("reviewAgain").addEventListener("click", () => rateReview(false));
  if ($("reviewSkip")) $("reviewSkip").addEventListener("click", skipReview);
  if ($("reviewClose")) $("reviewClose").addEventListener("click", closeReview);
  $("export").addEventListener("click", exportAnki);
  $("delete").addEventListener("click", deleteSelected);
  $("clear").addEventListener("click", clearAll);
  $("reset").addEventListener("click", resetBook);
  $("backupExport").addEventListener("click", exportBackup);
  $("upgradeBackup").addEventListener("click", exportBackup);
  $("upgradeSkip").addEventListener("click", upgradeWithoutCopy);
  $("backupImport").addEventListener("click", () => $("importFile").click());
  $("importFile").addEventListener("change", chooseBackup);
  $("importConfirm").addEventListener("click", confirmImport);
  $("importCancel").addEventListener("click", cancelImport);
  $("copyList").addEventListener("click", (e) => {
    const btn = e.target.closest && e.target.closest("button.copyExport");
    if (btn && btn.dataset.key) exportCopy(btn.dataset.key);
  });

  chrome.storage.onChanged.addListener((changes, area) => {
    if (area === "local" && changes[V.STORAGE_KEY]) applyRaw(changes[V.STORAGE_KEY].newValue);
    if (area === "local" && Object.keys(changes).some((k) => k.startsWith(V.BACKUP_PREFIX))) loadCopies();
    if (area === "sync" && changes.uiLang) applyLanguage(changes.uiLang.newValue);
  });

  await load();
  await loadCopies();
});
