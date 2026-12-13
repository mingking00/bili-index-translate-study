const { describe, it } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vocab = require("../bili-index-translate/vocab.js");

const shared = JSON.parse(
  fs.readFileSync(path.join(__dirname, "shared", "review-round-sample.json"), "utf8")
);
const edgeCases = JSON.parse(
  fs.readFileSync(path.join(__dirname, "shared", "review-edge-cases.json"), "utf8")
);

describe("R3 offline 3-sentence review (cross-platform parity with Desktop ContextReviewPlanner)", () => {
  it("selects the exact same order, modes and cloze prompt as Desktop on the shared fixture", () => {
    const round = vocab.planReviewRound(shared.entries);
    assert.equal(round.isContextRound, true);
    assert.equal(round.availableContextCount, 5);
    assert.deepEqual(
      round.questions.map((q) => q.entryId),
      shared.expected.selectedIds
    );
    assert.deepEqual(
      round.questions.map((q) => q.mode),
      shared.expected.modes
    );
    assert.equal(round.questions[1].promptText, shared.expected.q2PromptText);
    assert.equal(round.questions.every((q) => q.isContextQuestion), true);
  });

  it("handles <3 contexts, empty book, and legacy flip-card fallback", () => {
    const twoValid = shared.entries.filter((e) => e.id === "e-wrong-earlier" || e.id === "e-new-a");
    const small = vocab.planReviewRound(twoValid);
    assert.equal(small.questions.length, 2);
    assert.deepEqual(small.questions.map((q) => q.mode), ["meaning", "cloze"]);

    assert.equal(vocab.planReviewRound([]).questions.length, 0);

    const legacyOnly = shared.entries.filter((e) => e.id === "e-invalid-ctx" || e.id === "e-legacy-no-ctx");
    assert.equal(vocab.planReviewRound(legacyOnly).questions.length, 0);
    const legacy = vocab.planLegacyFlipRound(legacyOnly);
    assert.equal(legacy.isContextRound, false);
    assert.equal(legacy.questions.length, 2);
    assert.equal(legacy.questions.every((q) => q.isContextQuestion === false && q.mode === "legacyFlip"), true);
  });

  it("enforces reveal-first, single write per rating, read-only offline practice, and retry after save failure", () => {
    const round = vocab.planReviewRound(shared.entries);
    const writes = [];
    let reloads = 0;
    let failNext = true;

    const session = vocab.createReviewSession(round, {
      readOnly: false,
      recordReview(id, ok) {
        if (failNext) {
          failNext = false;
          return { ok: false, reason: "failed" };
        }
        writes.push([id, ok]);
        return { ok: true };
      },
      reloadBeforeRetry() {
        reloads++;
      }
    });

    assert.equal(session.countsTowardHistory, true);
    assert.equal(session.rate(true), "notRevealed");
    assert.equal(writes.length, 0);

    assert.equal(session.reveal(), true);
    assert.equal(session.rate(false), "saveFailed");
    assert.equal(session.lastSaveFailed, true);
    assert.equal(session.currentIndex, 0);
    assert.equal(writes.length, 0);

    assert.equal(session.rate(false), "recorded");
    assert.equal(reloads, 1);
    assert.deepEqual(writes, [["e-wrong-earlier", false]]);
    assert.equal(session.currentIndex, 1);

    assert.equal(session.skip(), true);
    assert.equal(writes.length, 1);
    session.close();
    assert.equal(session.isFinished, true);
    assert.equal(writes.length, 1);

    let roWrites = 0;
    const ro = vocab.createReviewSession(round, {
      readOnly: true,
      recordReview() {
        roWrites++;
        return { ok: true };
      }
    });
    assert.equal(ro.countsTowardHistory, false);
    while (!ro.isFinished) {
      ro.reveal();
      assert.equal(ro.rate(true), "readOnlyPracticed");
    }
    assert.equal(roWrites, 0);
    assert.equal(ro.rememberedCount, 3);
  });

  it("wires vocabulary.html + vocabulary.js offline review panel (reveal, save-failure retry, cloze, read-only)", async () => {
    const vm = require("node:vm");
    const { storageArea } = require("./support/fake-storage");
    const { documentFromHtml } = require("./support/fake-dom");
    const EXT = path.resolve(__dirname, "../bili-index-translate");
    const html = fs.readFileSync(path.join(EXT, "vocabulary.html"), "utf8");
    const source = fs.readFileSync(path.join(EXT, "vocabulary.js"), "utf8");
    const i18n = require(path.join(EXT, "i18n.js"));
    const speech = require(path.join(EXT, "speech.js"));

    async function mount(storePayload, onSend) {
      const local = { [vocab.STORAGE_KEY]: storePayload };
      const sync = { uiLang: "zh-CN" };
      const doc = documentFromHtml(html);
      const sent = [];
      const ctx = {
        document: doc,
        window: { confirm: () => true, addEventListener() {} },
        URL: { createObjectURL: () => "blob:x", revokeObjectURL() {} },
        Blob,
        setTimeout: (fn, ms) => {
          const t = setTimeout(fn, ms);
          if (t.unref) t.unref();
          return t;
        },
        clearTimeout,
        console,
        BiliVocab: vocab,
        BiliI18n: i18n,
        BiliSpeech: speech,
        chrome: {
          runtime: {
            sendMessage: async (msg) => {
              sent.push(msg);
              return onSend(msg);
            }
          },
          storage: {
            local: storageArea(local),
            sync: storageArea(sync),
            onChanged: { addListener() {} }
          }
        }
      };
      vm.runInNewContext(source, ctx);
      doc.dispatch("DOMContentLoaded");
      await new Promise((r) => setTimeout(r, 20));
      return { doc, sent };
    }

    // 1. Writable store with save failure on first rate, then retry succeeds -> Q2 shows cloze blank.
    let failOnce = true;
    const { doc, sent } = await mount({ schemaVersion: 2, entries: shared.entries }, (msg) => {
      if (msg.type === "BILI_VOCAB_REVIEW") {
        if (failOnce) {
          failOnce = false;
          return { ok: false, reason: "failed" };
        }
        return { ok: true };
      }
      return { ok: true };
    });

    assert.equal(doc.getElementById("reviewStart").disabled, false);
    assert.equal(doc.getElementById("reviewPanel").hidden, true);

    doc.getElementById("reviewStart").click();
    assert.equal(doc.getElementById("reviewPanel").hidden, false);
    assert.equal(doc.getElementById("reviewAnswer").hidden, true);
    assert.equal(doc.getElementById("reviewReadOnly").hidden, true);

    doc.getElementById("reviewReveal").click();
    assert.equal(doc.getElementById("reviewAnswer").hidden, false);
    assert.equal(doc.getElementById("reviewMeaning").textContent, "推迟");

    // First click fails -> stays on Q1, error shown.
    doc.getElementById("reviewAgain").click();
    await new Promise((r) => setTimeout(r, 20));
    assert.equal(doc.getElementById("reviewError").hidden, false);
    assert.equal(doc.getElementById("reviewMeaning").textContent, "推迟");

    // Retry succeeds -> advances to Q2 cloze blank.
    doc.getElementById("reviewAgain").click();
    await new Promise((r) => setTimeout(r, 20));
    assert.equal(doc.getElementById("reviewError").hidden, true);
    assert.equal(doc.getElementById("reviewPrompt").textContent, shared.expected.q2PromptText);
    assert.equal(sent.filter((m) => m.type === "BILI_VOCAB_REVIEW").length, 2);

    // 2. Read-only (schemaVersion 3) store allows practice with 0 BILI_VOCAB_REVIEW messages.
    const ro = await mount({ schemaVersion: 3, entries: shared.entries }, () => ({ ok: true }));
    ro.doc.getElementById("reviewStart").click();
    assert.equal(ro.doc.getElementById("reviewReadOnly").hidden, false);
    for (let i = 0; i < 3; i++) {
      ro.doc.getElementById("reviewReveal").click();
      ro.doc.getElementById("reviewRemember").click();
      await new Promise((r) => setTimeout(r, 5));
    }
    assert.equal(ro.doc.getElementById("reviewPanel").hidden, true);
    assert.equal(ro.sent.filter((m) => m.type === "BILI_VOCAB_REVIEW").length, 0);
  });

  it("R4/R5/R6: preserves exact cloze surface slice, picks newest valid addedAt context, and rejects surrogate-pair splits", () => {
    // R4: exact surface slice [start, end) ("charged" vs lemma "charge", "In charge of" preserving case/spaces).
    const r4 = vocab.planReviewRound(edgeCases.r4_inflected_and_phrase);
    assert.equal(r4.questions[1].entryId, "r4-q2-charged");
    assert.equal(r4.questions[1].mode, "cloze");
    assert.equal(r4.questions[1].term, "charge");
    assert.equal(r4.questions[1].surface, "charged");
    assert.equal(r4.questions[1].promptText, "They ____ a fee for late returns.");
    assert.equal(r4.questions[2].surface, "In charge of");

    // R5: newest addedAt wins; equal addedAt keeps storage order; invalid newest falls back without mutating stored data.
    const r5 = vocab.planReviewRound(edgeCases.r5_newest_context);
    const byId5 = Object.fromEntries(r5.questions.map((q) => [q.entryId, q]));
    assert.equal(byId5["r5-newer-wins"].sentence, "Hotels charge a resort fee on Dec 11.");
    assert.equal(byId5["r5-same-time-keeps-order"].sentence, "They run a bakery.");
    assert.equal(byId5["r5-invalid-newest-falls-back"].sentence, "We walked along the river bank.");

    // R6: surrogate-pair split [0, 1) on leading "🔋" is rejected; entry with only broken surrogate falls back to legacy flip,
    // while entry with broken newer context falls back to valid older context; sanitizeContext also rejects surrogate splits.
    const r6 = vocab.planReviewRound(edgeCases.r6_surrogate_split);
    assert.equal(r6.questions.length, 1);
    assert.equal(r6.questions[0].entryId, "r6-broken-newer-falls-back-to-valid");
    assert.equal(r6.questions[0].surface, "battery");
    const r6Legacy = vocab.planLegacyFlipRound(edgeCases.r6_surrogate_split);
    assert.deepEqual(
      r6Legacy.questions.map((q) => q.entryId),
      ["r6-only-broken-surrogate"]
    );
    assert.equal(vocab.sanitizeContext({ text: "🔋 Charge the battery now.", start: 0, end: 1 }), null);
    assert.equal(vocab.sanitizeContext({ text: "🔋 Charge the battery now.", start: 1, end: 5 }), null);
  });

  it("R3 (session core): missing entry on rate removes it cleanly from the round without scoring", () => {
    const round = vocab.planReviewRound(shared.entries);
    const session = vocab.createReviewSession(round, {
      readOnly: false,
      recordReview: () => ({ ok: false, reason: "missing" })
    });
    session.reveal();
    assert.equal(session.rate(true), "missing");
    assert.equal(session.rememberedCount, 0);
    assert.equal(session.totalCount, 2);
    assert.equal(session.currentQuestion.entryId, "e-new-a");
    assert.equal(session.isRevealed, false);
  });
});
