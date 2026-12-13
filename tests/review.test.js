const { describe, it } = require("node:test");
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vocab = require("../bili-index-translate/vocab.js");

const shared = JSON.parse(
  fs.readFileSync(path.join(__dirname, "shared", "review-round-sample.json"), "utf8")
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
});
