import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { applyLoadDocument, type LoadDocumentDeps } from "../src/loadDocument";

type HostBridge = (message: unknown) => void;

type EvictionResult = {
  totalWeight: number;
  evicted: number;
  overBudget: boolean;
  staleEntries: number;
};

type RendererCacheInternals = {
  PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET: number;
  PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES: number;
  evictProcessedDocumentCacheEntries: (
    cache: Map<string, { weight: number }>,
    justStoredKey: string,
    pinnedIncomingKey: string | null | undefined,
    currentTheme: string,
  ) => EvictionResult;
};

// The eviction rule is the production owner of both caps, exported from
// renderer.ts alongside the other internals the bench drives directly. Fail
// loudly rather than silently degrading into a vacuous suite if it is gone.
function requireCacheInternals(rendererModule: object): RendererCacheInternals {
  const candidate = rendererModule as Partial<RendererCacheInternals>;
  if (typeof candidate.evictProcessedDocumentCacheEntries !== "function"
    || typeof candidate.PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET !== "number"
    || typeof candidate.PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES !== "number") {
    throw new Error("renderer.ts does not export the processed-document cache budget internals");
  }

  return candidate as RendererCacheInternals;
}

async function loadRendererWithMessages() {
  vi.resetModules();
  // Mirrors the SHIPPED shell (ApplicateHtmlDocumentTemplate BuildShell): these
  // loads carry a documentName and applyLoadDocument writes document.title,
  // which happy-dom's setter cannot do without a <head><title>.
  document.documentElement.innerHTML =
    `<head><title>MarkMello</title></head>`
    + `<body><main class="mm-document"></main></body>`;
  const messages: unknown[] = [];
  (window as unknown as { chrome: { webview: { postMessage: (m: unknown) => void } } }).chrome = {
    webview: { postMessage: (m: unknown) => messages.push(m) }
  };
  const rendererModule = await import("../src/renderer");
  const load = (window as unknown as { __mmRendererLoad: HostBridge }).__mmRendererLoad;
  return { load, messages, rendererModule };
}

async function letPipelineSettle(): Promise<void> {
  // Same budget the neighbouring cache suite uses: post-ready enhancements must
  // complete before preserveCurrentProcessedDocument will publish an entry.
  await new Promise(resolve => setTimeout(resolve, 700));
}

function perfMarkDetails(messages: unknown[], name: string): Array<Record<string, unknown>> {
  return messages
    .filter((message): message is { type: "perf-mark"; name: string; detail?: string } =>
      typeof message === "object"
      && message !== null
      && (message as { type?: unknown }).type === "perf-mark"
      && (message as { name?: unknown }).name === name)
    // `perf-mark.detail` is a JSON *string* by IPC contract, so its fields are
    // read back by parsing rather than by the contract itself.
    .map(mark => (typeof mark.detail === "string" ? JSON.parse(mark.detail) : {}) as Record<string, unknown>);
}

function requireDetail(details: Array<Record<string, unknown>>, index: number): Record<string, unknown> {
  const detail = details[index];
  if (detail === undefined) {
    throw new Error(`no perf-mark detail at index ${index} (got ${details.length})`);
  }

  return detail;
}

function weighedCache(weights: Array<[string, number]>): Map<string, { weight: number }> {
  return new Map(weights.map(([key, weight]) => [key, { weight }]));
}

// Production cache keys are built by the HOST, not by the renderer:
// ApplicateRendererDocumentCacheKeys.Create (:11) shapes them
// `{theme}|{identityHash}|{htmlLength}|{bodyHash}`, and the renderer builds its
// own `{theme}|{htmlLength}|{bodyHash}` only when the host sent none
// (renderer.ts createProcessedDocumentCacheKey). BOTH put the theme first,
// `|`-delimited, and both draw it from the same three tokens
// (ApplicateWebMarkdownDocumentView.GetThemeName:4791-4796 returns exactly
// "dark" | "classic-white" | "light"). These fixtures use the host's four-segment
// shape because that is what ships.
function themedKey(theme: string, documentName: string): string {
  return `${theme}|${documentName}|2048|deadbeef`;
}

function residentWeight(cache: Map<string, { weight: number }>): number {
  let sum = 0;
  for (const entry of cache.values()) {
    sum += entry.weight;
  }
  return sum;
}

beforeEach(() => {
  delete (window as unknown as { chrome?: unknown }).chrome;
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe("processed-document cache weight budget", () => {
  it("keeps reported weight equal to a recomputed sum of the entries that survive", async () => {
    const { rendererModule } = await loadRendererWithMessages();
    const {
      PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET: budget,
      PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES: maxStaleEntries,
      evictProcessedDocumentCacheEntries: evict,
    } = requireCacheInternals(rendererModule);

    // The sizing decision itself, pinned. 500 000 holds the operator's whole
    // RAISED to 970 000 on 2026-08-08, on the operator's decision, from a
    // measurement. The pin stays because the budget IS the memory guarantee and a
    // silent change to it must fail here — but note what this number is and is
    // not. It is NOT justified by the `<= 4 x heaviest document` ceiling this
    // comment used to cite: that ceiling is a self-authored derivation in
    // renderer.ts, not a rule from anywhere, and the operator's question about it
    // is what forced the measurement.
    //
    // What IS established is the cost. On his 14-document session, whole process
    // tree, after resident memory reached its plateau: 500 000 gave 12 evictions
    // and 3 hits per run at 1 430 MB; 970 000 gives 0 evictions and 14 hits at
    // 1 592 MB. The raise costs ~150-250 MB and buys the whole session resident.
    // 700 000 was measured and rejected — it still evicted every run, because his
    // session weight swings by over 100 000 between runs.
    expect(budget).toBe(970_000);
    // Carried over unchanged from the whole-cache cap it replaces, so the ceiling
    // can only be more permissive than what shipped — never less.
    expect(maxStaleEntries).toBe(12);

    // An arbitrary store/evict sequence: distinct weights, insertion order
    // meaningful, over budget on purpose so several entries have to go. Every
    // entry belongs to the theme on screen, so this is the budget acting alone,
    // exactly as it did before the ceiling was scoped to orphans.
    // DERIVED FROM THE BUDGET rather than written as absolutes. These were once
    // real measured document weights against a budget of 500 000; raising the
    // budget to 970 000 left the fixture under budget, so nothing was evicted and
    // the test stopped exercising eviction at all. The fractions preserve the
    // shape at any budget: the set overshoots, dropping the two oldest is the
    // LEAST that gets under, and the third must therefore survive.
    const wA = Math.round(budget * 0.18);
    const wB = Math.round(budget * 0.26);
    const wC = Math.round(budget * 0.14);
    const wD = Math.round(budget * 0.37);
    const wE = Math.round(budget * 0.485);
    const cache = weighedCache([
      [themedKey("light", "a"), wA],
      [themedKey("light", "b"), wB],
      [themedKey("light", "c"), wC],
      [themedKey("light", "d"), wD],
      [themedKey("light", "e"), wE],
    ]);
    // Over budget, and one eviction is not enough — both pinned so a fraction
    // change that quietly removes the pressure fails here rather than passing.
    expect(residentWeight(cache)).toBeGreaterThan(budget);
    expect(residentWeight(cache) - wA).toBeGreaterThan(budget);
    expect(residentWeight(cache) - wA - wB).toBeLessThan(budget);

    const result = evict(cache, themedKey("light", "e"), null, "light");

    expect([...cache.keys()]).toEqual([
      themedKey("light", "c"),
      themedKey("light", "d"),
      themedKey("light", "e"),
    ]);
    expect(result.evicted).toBe(2);
    // The accounting is maintained incrementally across the evictions rather
    // than re-summed, so this is the assertion that catches a bad decrement.
    expect(result.totalWeight).toBe(wC + wD + wE);
    expect(result.totalWeight).toBe(residentWeight(cache));
    expect(result.overBudget).toBe(false);
    expect(result.staleEntries).toBe(0);
  });

  it("stores an entry heavier than the whole budget, discloses the overshoot, and terminates", async () => {
    const { rendererModule } = await loadRendererWithMessages();
    const {
      PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET: budget,
      evictProcessedDocumentCacheEntries: evict,
    } = requireCacheInternals(rendererModule);

    // Refusing to store this would make a heavy document permanently
    // uncacheable — strictly worse than the count cap it replaces, which always
    // admitted at least one entry regardless of size.
    const cache = weighedCache([
      [themedKey("light", "old"), 40_000],
      [themedKey("light", "huge"), budget + 1],
    ]);

    const result = evict(cache, themedKey("light", "huge"), null, "light");

    expect(cache.has(themedKey("light", "huge"))).toBe(true);
    expect(cache.get(themedKey("light", "huge"))!.weight).toBe(budget + 1);
    expect(cache.has(themedKey("light", "old"))).toBe(false);
    expect(result.evicted).toBe(1);
    expect(result.totalWeight).toBe(budget + 1);
    expect(result.overBudget).toBe(true);
    expect(result.totalWeight).toBe(residentWeight(cache));
  });

  it("terminates when the just-stored and pinned entries alone exceed the budget", async () => {
    const { rendererModule } = await loadRendererWithMessages();
    const {
      PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET: budget,
      evictProcessedDocumentCacheEntries: evict,
    } = requireCacheInternals(rendererModule);

    // Both survivors are non-evictable, so the loop has no admissible victim
    // and must exit on its termination guard instead of spinning.
    const cache = weighedCache([
      [themedKey("light", "incoming"), budget],
      [themedKey("light", "filler"), 10_000],
      [themedKey("light", "stored"), budget],
    ]);

    const result = evict(cache, themedKey("light", "stored"), themedKey("light", "incoming"), "light");

    expect(cache.has(themedKey("light", "stored"))).toBe(true);
    expect(cache.has(themedKey("light", "incoming"))).toBe(true);
    expect(cache.has(themedKey("light", "filler"))).toBe(false);
    expect(result.evicted).toBe(1);
    expect(result.overBudget).toBe(true);
    expect(result.totalWeight).toBe(budget * 2);
  });

  it("keeps a whole one-theme session resident when only the entry count would have evicted it", async () => {
    const { rendererModule } = await loadRendererWithMessages();
    const {
      PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET: budget,
      PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES: maxStaleEntries,
      evictProcessedDocumentCacheEntries: evict,
    } = requireCacheInternals(rendererModule);

    // THE DEFECT, as measured on a live Release build 2026-08-05 with both
    // repetitions agreeing exactly: the operator's session holds 14 documents in
    // ONE theme, and the ceiling counted every entry — 0 hits, 28 misses, 29
    // evictions — while `overBudget` was false on all 82 stores at a peak weight
    // of 470 316 against this 500 000 budget. The budget, which is the memory
    // guarantee, never came close to binding; an entry count did, and it evicted
    // working documents to bound a failure mode that was not occurring.
    const documentCount = 14;
    const perDocumentWeight = 33_594;
    const entries: Array<[string, number]> = [];
    for (let index = 0; index < documentCount; index++) {
      entries.push([themedKey("light", `doc-${index}`), perDocumentWeight]);
    }
    const cache = weighedCache(entries);
    const justStored = themedKey("light", `doc-${documentCount - 1}`);

    // Fixture sanity: the count is over the ceiling and the weight is the
    // measured peak, comfortably under budget. Both must hold or the test proves
    // nothing about which cap fires.
    expect(documentCount).toBeGreaterThan(maxStaleEntries);
    expect(residentWeight(cache)).toBe(470_316);
    expect(residentWeight(cache)).toBeLessThan(budget);

    const result = evict(cache, justStored, null, "light");

    expect(cache.size).toBe(documentCount);
    expect([...cache.keys()]).toEqual(entries.map(([key]) => key));
    expect(result.evicted).toBe(0);
    expect(result.staleEntries).toBe(0);
    expect(result.overBudget).toBe(false);
    expect(result.totalWeight).toBe(residentWeight(cache));
  });

  it("still bounds an orphaned generation that no weight would ever evict", async () => {
    const { rendererModule } = await loadRendererWithMessages();
    const {
      PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET: budget,
      PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES: maxStaleEntries,
      evictProcessedDocumentCacheEntries: evict,
    } = requireCacheInternals(rendererModule);

    // The failure mode the ceiling exists for, and the one that must survive
    // scoping it: the key embeds the theme, so a theme switch orphans a whole
    // generation at once, and nothing about a cheap orphan's weight would ever
    // evict it in an app-lifetime host. Trading the defect above for THIS is the
    // outcome this test refuses.
    const overshoot = 8;
    const orphans: Array<[string, number]> = [];
    for (let index = 0; index < maxStaleEntries + overshoot; index++) {
      orphans.push([themedKey("dark", `orphan-${index}`), 10]);
    }
    const live: Array<[string, number]> = [
      [themedKey("light", "live-old"), 10],
      [themedKey("light", "live-new"), 10],
    ];
    const cache = weighedCache([...orphans, ...live]);
    expect(residentWeight(cache)).toBeLessThan(budget);

    const result = evict(cache, themedKey("light", "live-new"), null, "light");

    expect(result.evicted).toBe(overshoot);
    expect(result.staleEntries).toBe(maxStaleEntries);
    expect(result.overBudget).toBe(false);
    expect(result.totalWeight).toBe(residentWeight(cache));
    // The orphans that go are the least recently stored ones, and BOTH live
    // documents are untouched: the ceiling never reaches a document the theme on
    // screen can still ask for.
    expect([...cache.keys()]).toEqual([
      ...orphans.slice(overshoot).map(([key]) => key),
      ...live.map(([key]) => key),
    ]);
  });

  it("spends an orphan before a live document when the budget forces a choice", async () => {
    const { rendererModule } = await loadRendererWithMessages();
    const {
      PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET: budget,
      evictProcessedDocumentCacheEntries: evict,
    } = requireCacheInternals(rendererModule);

    // Toggling the theme and back leaves the orphaned generation sitting in the
    // MIDDLE of insertion order — newer than some live entries — so plain
    // least-recently-stored order reaches a working document first and leaves an
    // entry the current theme can never ask for standing behind it. Either single
    // eviction gets under budget, so the choice here is the preference and
    // nothing else.
    // Weights are DERIVED FROM THE BUDGET, not written as absolutes. They used to
    // be 200 000 / 150 000 / 200 000 against a budget of 500 000, and raising the
    // budget to 970 000 silently stopped them exceeding it — the fixture kept
    // passing while no longer forcing the choice it exists to test. Deriving them
    // keeps the SHAPE (total overshoots; either single eviction gets under) true
    // at any budget, so the next budget change cannot hollow this test out.
    const liveWeight = Math.round(budget * 0.4);
    const orphanWeight = Math.round(budget * 0.3);
    const liveOld = themedKey("light", "live-old");
    const orphan = themedKey("dark", "orphan");
    const liveNew = themedKey("light", "live-new");
    const cache = weighedCache([
      [liveOld, liveWeight],
      [orphan, orphanWeight],
      [liveNew, liveWeight],
    ]);
    expect(residentWeight(cache)).toBeGreaterThan(budget);
    expect(residentWeight(cache) - orphanWeight).toBeLessThan(budget);
    expect(residentWeight(cache) - liveWeight).toBeLessThan(budget);

    const result = evict(cache, liveNew, null, "light");

    expect([...cache.keys()]).toEqual([liveOld, liveNew]);
    expect(result.evicted).toBe(1);
    expect(result.staleEntries).toBe(0);
    expect(result.totalWeight).toBe(liveWeight * 2);
    expect(result.overBudget).toBe(false);
  });

  it("never evicts the incoming key, even when its generation is not the one on screen yet", async () => {
    const { rendererModule } = await loadRendererWithMessages();
    const {
      PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES: maxStaleEntries,
      evictProcessedDocumentCacheEntries: evict,
    } = requireCacheInternals(rendererModule);

    // applyLoadDocument preserves the outgoing document BEFORE it applies the
    // incoming theme (loadDocument.ts:82 then :85-87), so on a theme-changing
    // load the incoming key belongs to a generation this pass reads as stale —
    // and it sits first in insertion order, which makes it the very first thing
    // the orphan pass would take. With the ceiling scoped to orphans this is
    // where the pin does its most load-bearing work.
    const pinned = themedKey("dark", "incoming");
    const overshoot = 2;
    const entries: Array<[string, number]> = [[pinned, 10]];
    for (let index = 0; index < maxStaleEntries + overshoot; index++) {
      entries.push([themedKey("dark", `orphan-${index}`), 10]);
    }
    const justStored = themedKey("light", "just-stored");
    entries.push([justStored, 10]);
    const cache = weighedCache(entries);

    const result = evict(cache, justStored, pinned, "light");

    expect(cache.has(pinned)).toBe(true);
    expect(cache.has(justStored)).toBe(true);
    // The pin counts toward the ceiling, so the pass takes evictable orphans
    // until the ceiling is met — it must never make up the difference out of the
    // one entry the caller is about to fetch.
    expect(result.evicted).toBe(overshoot + 1);
    expect(result.staleEntries).toBe(maxStaleEntries);
    expect(cache.has(themedKey("dark", "orphan-0"))).toBe(false);
    expect(cache.has(themedKey("dark", `orphan-${maxStaleEntries + overshoot - 1}`))).toBe(true);
  });

  it("treats a key in neither producer's shape as unreachable rather than as live", async () => {
    const { rendererModule } = await loadRendererWithMessages();
    const {
      PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES: maxStaleEntries,
      evictProcessedDocumentCacheEntries: evict,
    } = requireCacheInternals(rendererModule);

    // The theme is read back out of the key, so the classification depends on a
    // key layout owned across the C#/TypeScript boundary. If that layout ever
    // drifts, every entry reads as unreachable and the ceiling degrades to the
    // whole-cache cap that shipped before this change — noisy and bounded, never
    // silently unbounded. `staleEntries` on mm-document-cache-store is the tell:
    // staleEntries === entries with no theme switch in the session means the
    // classification, not the session, is what changed.
    const overshoot = 2;
    const entries: Array<[string, number]> = [];
    for (let index = 0; index < maxStaleEntries + overshoot; index++) {
      entries.push([`unrecognised-key-${index}`, 10]);
    }
    const cache = weighedCache(entries);

    const result = evict(cache, `unrecognised-key-${maxStaleEntries + overshoot - 1}`, null, "light");

    expect(result.evicted).toBe(overshoot);
    expect(result.staleEntries).toBe(maxStaleEntries);
    expect(cache.size).toBe(maxStaleEntries);
  });

  it("passes the incoming cache key to the cache owner as non-evictable", () => {
    document.documentElement.innerHTML =
      `<head><title>MarkMello</title></head>`
      + `<body><main class="mm-document"></main></body>`;
    const preserveCalls: Array<string | null | undefined> = [];
    const deps: LoadDocumentDeps = {
      runInitialRenderPipeline: async () => {},
      cancelCurrentMathController: () => {},
      resetModuleGlobals: () => {},
      scrollWindowToTop: () => {},
      emitMark: () => {},
      ensureChromeNodes: () => {},
      applyTheme: () => {},
      debugLog: () => {},
      preserveCurrentDocumentCache: pinnedKey => preserveCalls.push(pinnedKey),
      getCachedDocumentFragment: () => undefined,
    };

    applyLoadDocument(
      { html: "<h1>doc</h1>", documentName: "doc.md", theme: "light", cacheKey: "light|11|deadbeef" },
      deps);

    // The owner is TOLD what it may not evict. Leaving this implicit in the call
    // order of this module is what the design rejected: the get at the bottom of
    // applyLoadDocument runs after the preserve above it, so without the pin a
    // budget-driven pass can delete the very entry that get is about to ask for.
    expect(preserveCalls).toEqual(["light|11|deadbeef"]);
  });

  it("keeps entries and nodeCount meaning what they meant, alongside the new eviction fields", async () => {
    const { load, messages } = await loadRendererWithMessages();
    const firstHtml =
      "<h1 id='first'>First</h1>"
      + "<table><tbody><tr><td><span>cell</span></td><td><em>other</em></td></tr></tbody></table>";
    const secondHtml = "<h1 id='second'>Second</h1><p>other document</p>";

    load({ type: "load-document", html: firstHtml, documentName: "first.md", theme: "light", hasMermaid: false, renderId: 1 });
    await letPipelineSettle();

    const main = document.querySelector<HTMLElement>("main.mm-document")!;
    const expectedNodeCount = main.childNodes.length;
    const expectedElementCount = main.querySelectorAll("*").length;
    expect(expectedElementCount).toBeGreaterThan(expectedNodeCount);

    messages.length = 0;
    load({ type: "load-document", html: secondHtml, documentName: "second.md", theme: "light", hasMermaid: false, renderId: 2 });
    await letPipelineSettle();

    const detail = requireDetail(perfMarkDetails(messages, "mm-document-cache-store"), 0);
    // Unchanged meaning — the open tab-switch filing reads its measurements
    // against exactly these two fields.
    expect(detail.nodeCount).toBe(expectedNodeCount);
    expect(detail.entries).toBe(1);
    expect(detail.elementCount).toBe(expectedElementCount);
    expect(detail.weight).toBe(expectedElementCount);
    expect(detail.totalWeight).toBe(expectedElementCount);
    // Additive.
    expect(detail.evicted).toBe(0);
    expect(detail.overBudget).toBe(false);
  });

  it("serves a revisit from cache after cycling more one-theme documents than the ceiling counted", async () => {
    const { load, messages, rendererModule } = await loadRendererWithMessages();
    const { PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES: maxStaleEntries } = requireCacheInternals(rendererModule);

    // The operator's measured session in miniature: TWO more documents than the
    // ceiling, all in one theme, cycled once and then revisited. Before the
    // ceiling was scoped to orphans, document 0 was evicted during the cycle —
    // the pin only protects the ONE key the current load is about to fetch, not
    // the one evicted two loads earlier — and this revisit rebuilt it. Every
    // document here weighs a handful of elements, so the weight budget is nowhere
    // near binding and only the count could have evicted anything.
    const documents = Array.from({ length: maxStaleEntries + 2 }, (_unused, index) => ({
      html: `<h1 id='d${index}'>Doc ${index}</h1><p>body of document ${index}</p>`,
      name: `doc${index}.md`,
    }));
    const [firstDocument] = documents;
    if (firstDocument === undefined) {
      throw new Error("the cycled document set must not be empty");
    }

    for (const [index, document_] of documents.entries()) {
      load({ type: "load-document", html: document_.html, documentName: document_.name, theme: "light", hasMermaid: false, renderId: index + 1 });
      await letPipelineSettle();
    }

    load({
      type: "load-document",
      html: firstDocument.html,
      documentName: firstDocument.name,
      theme: "light",
      hasMermaid: false,
      renderId: documents.length + 1,
    });
    await letPipelineSettle();

    const stores = perfMarkDetails(messages, "mm-document-cache-store");
    // Fixture sanity: a settle too short to publish entries would make every
    // assertion below vacuously true.
    expect(stores.length).toBe(documents.length);

    const lastStore = requireDetail(stores, stores.length - 1);
    expect(lastStore.entries).toBe(documents.length);
    expect(lastStore.evicted).toBe(0);
    expect(lastStore.staleEntries).toBe(0);
    expect(lastStore.overBudget).toBe(false);

    expect(perfMarkDetails(messages, "mm-load-document-cache-hit").length).toBe(1);
    expect(perfMarkDetails(messages, "mm-load-document-cache-miss").length).toBe(0);
    expect(document.querySelector("main.mm-document")?.textContent).toContain("Doc 0");
  }, 60_000);
});
