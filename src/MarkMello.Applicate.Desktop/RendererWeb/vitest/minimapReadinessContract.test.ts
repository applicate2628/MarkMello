import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// The readiness contract between the minimap decision and the producers of document
// height. Two halves, one contract:
//
//   DECISION half — a refusal taken while a top-level block has never been laid out
//   is taken against the contain-intrinsic-size placeholder total
//   (renderer.css:388-391), not against a measurement of this document. Such a
//   refusal still refuses, but it is DEFERRED: it does not record itself into
//   minimapSourceReady (the latch shouldShowMinimap treats as a permanent no) or into
//   minimapDocumentHeight (which reaches the document-cache snapshot).
//
//   VALUE half — once a clone exists, minimapDocumentHeight is a measurement taken at
//   build time that had no invalidation edge at all (renderer.ts names that gap itself
//   in the phase-B comment). One sink refreshes it, from two deterministic edges.
//
// HOW THE TWO EDGES ARE DRIVEN HERE. happy-dom has no layout engine, so a real
// ResizeObserver would never deliver. The observer is therefore stubbed at the
// constructor and its callback invoked explicitly — that is the production layout edge
// under test, not a substitute for it. The warm-up's terminal frame is driven by
// draining the manual requestAnimationFrame queue, and with the observer callback held
// back a build in that window is attributable to the warm-up edge alone.
//
// NO TIMERS in the code under test. `vi.advanceTimersByTimeAsync` drives the
// PRE-EXISTING 160ms deferred content-refresh debounce, which this change neither adds
// nor touches.
//
// Ambient inputs: none beyond that fake timer. No clock, locale, timezone, randomness,
// network or filesystem ordering participates.

type HostBridge = (msg: unknown) => void;

type ReadingPreferencesMessage = {
  type: "reading-preferences";
  fontFamily: "serif";
  fontSize: number;
  lineHeight: number;
  maxWidth: number;
  minimapMode: "off" | "auto" | "on";
  viewerChromeEnabled: boolean;
  documentScrollEnabled: boolean;
  wheelProxyEnabled: boolean;
  widthResizerVisibility: "on-hover" | "always";
};

const makePreferences = (
  minimapMode: ReadingPreferencesMessage["minimapMode"] = "on"
): ReadingPreferencesMessage => ({
  type: "reading-preferences",
  fontFamily: "serif",
  fontSize: 16,
  lineHeight: 1.6,
  maxWidth: 720,
  minimapMode,
  viewerChromeEnabled: true,
  documentScrollEnabled: true,
  wheelProxyEnabled: false,
  widthResizerVisibility: "always",
});

// renderer.ts's own cache key, mirrored so a restore addresses the entry an earlier
// load stored. Same helper as rendererWarmupArming.test.ts.
function rendererCacheKey(html: string, theme: "light" | "dark" | "classic-white"): string {
  let hash = 2166136261;
  for (let index = 0; index < html.length; index++) {
    hash ^= html.charCodeAt(index);
    hash = Math.imul(hash, 16777619);
  }
  return `${theme}|${html.length}|${(hash >>> 0).toString(16).padStart(8, "0")}`;
}

describe("minimap readiness contract", () => {
  let rafCallbacks: FrameRequestCallback[];
  let rafStub: (callback: FrameRequestCallback) => number;
  let resizeObserverCallbacks: ResizeObserverCallback[];
  let messages: unknown[];

  function setDocumentMetrics(documentHeight: number, viewportHeight: number): void {
    Object.defineProperty(document.documentElement, "clientHeight", {
      configurable: true,
      value: viewportHeight,
    });
    Object.defineProperty(document.documentElement, "scrollHeight", {
      configurable: true,
      value: documentHeight,
    });
  }

  beforeEach(async () => {
    vi.resetModules();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.documentElement.innerHTML =
      `<head><title>MarkMello</title></head>`
      + `<body><main class="mm-document"><p>Loaded document</p></main></body>`;
    Object.defineProperty(document, "scrollingElement", {
      configurable: true,
      get: () => document.documentElement,
    });
    setDocumentMetrics(2400, 600);
    Object.defineProperty(window, "innerWidth", { configurable: true, value: 1600 });
    document.documentElement.style.setProperty("--mm-minimap-width", "136px");
    document.documentElement.style.setProperty("--mm-minimap-gap", "16px");

    rafCallbacks = [];
    rafStub = (callback: FrameRequestCallback) => {
      rafCallbacks.push(callback);
      return rafCallbacks.length;
    };
    vi.stubGlobal("requestAnimationFrame", rafStub);

    // The layout edge, held under test control. Nothing else in this bench can
    // deliver it, so every call below is deliberate.
    resizeObserverCallbacks = [];
    vi.stubGlobal("ResizeObserver", class {
      constructor(callback: ResizeObserverCallback) {
        resizeObserverCallbacks.push(callback);
      }
      observe(): void { /* no layout engine to observe */ }
      unobserve(): void { /* no-op */ }
      disconnect(): void { /* no-op */ }
    });

    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockImplementation(() => ({
      x: 120, y: 0, width: 720, height: 100, top: 0, right: 840, bottom: 100, left: 120,
      toJSON: () => ({}),
    } as DOMRect));

    messages = [];
    (window as unknown as { chrome: { webview: { postMessage: (m: unknown) => void } } }).chrome = {
      webview: { postMessage: (message: unknown) => messages.push(message) }
    };

    await import("../src/renderer");
    // renderer.ts installs the ResizeObserver inside its DOMContentLoaded listener
    // (renderer.ts:6785), and under vitest the document is already complete when the
    // module is imported, so that listener never runs on its own. Dispatching the
    // event is what puts the shipped layout edge into this bench at all.
    document.dispatchEvent(new Event("DOMContentLoaded"));
  });

  afterEach(() => {
    (window as unknown as { __mmRendererLoad?: HostBridge }).__mmRendererLoad?.({ type: "clear-document" });
    if (vi.isFakeTimers()) {
      vi.clearAllTimers();
    }
    vi.useRealTimers();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  function load(message: unknown): void {
    (window as unknown as { __mmRendererLoad: HostBridge }).__mmRendererLoad(message);
  }

  function flushQueuedRafs(limit = 120): void {
    for (let frame = 0; frame < limit && rafCallbacks.length > 0; frame++) {
      rafCallbacks.shift()!(0);
    }
  }

  function fireLayoutEdge(): void {
    expect(resizeObserverCallbacks.length).toBeGreaterThan(0);
    for (const callback of resizeObserverCallbacks) {
      callback([], {} as ResizeObserver);
    }
  }

  function perfMarkDetails(name: string): Array<Record<string, unknown>> {
    return messages
      .filter((message): message is { type: string; name: string; detail: string } =>
        typeof message === "object"
        && message !== null
        && (message as { type?: unknown }).type === "perf-mark"
        && (message as { name?: unknown }).name === name
        && typeof (message as { detail?: unknown }).detail === "string")
      .map(message => JSON.parse(message.detail) as Record<string, unknown>);
  }

  function unrealizedBlockCount(): number {
    return document.querySelectorAll("body > main.mm-document > *:not(.mm-warmed)").length;
  }

  function loadMinimapPolicy(maxDetailedDocumentHeight: number): void {
    load({
      type: "minimap-policy",
      minimapPolicy: { minHostWidth: 500, minScrollableViewportRatio: 0.1, maxDetailedDocumentHeight },
    });
  }

  function bootstrap(
    minimapMode: ReadingPreferencesMessage["minimapMode"],
    maxDetailedDocumentHeight: number
  ): void {
    loadMinimapPolicy(maxDetailedDocumentHeight);
    load(makePreferences(minimapMode));
    // applyReadingPreferences defers its own application to a frame
    // (flushPendingReadingPreferences). Drain it here, while the warm-up is still
    // unarmed and warmupSlice therefore cannot be scheduled, so that later phases can
    // hold frames back to keep the document unrealized without also withholding the
    // host preferences the decision depends on.
    flushQueuedRafs();
  }

  // Reaches a state where the pipeline has completed (so the warm-up is ARMED) but no
  // animation frame has been drained since the last unwarmed blocks were appended, so
  // the document is still unrealized. Returns with the deferred content refresh from
  // the append already fired.
  async function reachUnrealizedRefusalWindow(
    renderId: number,
    metricsBeforeRefusal?: { documentHeight: number; viewportHeight: number }
  ): Promise<void> {
    load({
      type: "load-document",
      html: "<p>First chunk</p>",
      documentName: "race.md",
      theme: "light",
      hasMermaid: false,
      renderId,
    });
    // Real time: lets the initial-render pipeline reach post-ready-enhancements, which
    // is what arms the warm-up. Frames stay undrained, so warmupSlice cannot run.
    await new Promise(resolve => setTimeout(resolve, 700));

    // Optional second height, applied AFTER every pre-existing writer of
    // minimapDocumentHeight has already run at the first height. That separation is
    // what makes the refusal branch the only candidate author of the value observed
    // afterwards — phase B's geometry sink writes the live scroll height too, and
    // without it both writers would be indistinguishable.
    if (metricsBeforeRefusal) {
      setDocumentMetrics(metricsBeforeRefusal.documentHeight, metricsBeforeRefusal.viewportHeight);
    }

    messages.length = 0;
    load({
      type: "append-document",
      html: "<p>Second chunk</p><p>Third chunk</p>",
      hasMermaid: false,
      renderId,
      isFinal: true,
      cacheKey: null,
    });
    expect(unrealizedBlockCount()).toBeGreaterThan(0);
    // The append's own 160ms deferred content refresh.
    await new Promise(resolve => setTimeout(resolve, 260));
  }

  // ------------------------------------------------------------------
  // DECISION half
  // ------------------------------------------------------------------

  it("labels a not-scrollable refusal DEFERRED while a top-level block is still unrealized", async () => {
    // The placeholder total does not clear the viewport, so the height comparison is
    // about to answer "no" — the refusal side, the only side the readiness read is on.
    // 900 first so every pre-existing writer records 900; 1235 is then the number ONLY
    // the refusal branch could have written.
    setDocumentMetrics(900, 1235);
    bootstrap("on", 240000);
    await reachUnrealizedRefusalWindow(101, { documentHeight: 1235, viewportHeight: 1235 });

    const skipped = perfMarkDetails("mm-minimap-refresh-skipped").at(-1);
    expect(skipped).toBeDefined();
    expect(skipped).toMatchObject({ reason: "not-scrollable", deferred: true });

    // POINT OF THE WHOLE CHANGE, directly observed. mm-minimap-progressive-append-end
    // reports minimapDocumentHeight on the statement after refreshMinimapContent
    // returned, so it is the value the deferred refusal left behind. The refusal read
    // 1235 (asserted above via the mark's own documentHeight) and must NOT have stored
    // it: that number is what reaches the document-cache snapshot and feeds
    // isPolicyHeavyMinimapDocument. Reinstating the unconditional write in the refusal
    // branch turns this red.
    expect(skipped!["documentHeight"]).toBe(1235);
    const appendEnd = perfMarkDetails("mm-minimap-progressive-append-end").at(-1);
    expect(appendEnd).toBeDefined();
    expect(appendEnd!["documentHeight"]).not.toBe(1235);

    // The refusal still refuses, and it still clears the mount: after a document swap
    // minimapContent can hold the PREVIOUS document's clone, so "defer leaves it empty
    // anyway" is not a premise this design is allowed to rest on.
    expect(document.querySelector(".mm-minimap-content .mm-document")).toBeNull();
    expect(document.body.classList.contains("mm-has-minimap")).toBe(false);
  });

  // THE EMPTY-ROOT WINDOW, found by the cold-start campaign and not by reasoning.
  // A refusal taken while main.mm-document has no children is the most provisional
  // refusal there is — nothing has been measured at all — yet
  // querySelector("...:not(.mm-warmed)") returns null there exactly as it does for a
  // fully warmed document. The campaign showed the decisive cold-start refusal
  // landing 0.1ms BEFORE mm-load-document, escaping the contract and latching.
  it("defers a not-scrollable refusal taken while the document root is still empty", async () => {
    setDocumentMetrics(1235, 1235);
    bootstrap("on", 240000);

    load({
      type: "load-document",
      html: "<p>First chunk</p>",
      documentName: "empty-window.md",
      theme: "light",
      hasMermaid: false,
      renderId: 105,
    });
    await new Promise(resolve => setTimeout(resolve, 700));

    // Arm the deferred content refresh, then empty the root inside its delay, so the
    // refusal is taken against a root with no children at all — the state the
    // campaign caught 0.1ms before mm-load-document.
    messages.length = 0;
    load({
      type: "append-document",
      html: "<p>Second chunk</p>",
      hasMermaid: false,
      renderId: 105,
      isFinal: true,
      cacheKey: null,
    });
    const documentRoot = document.querySelector("main.mm-document")!;
    documentRoot.replaceChildren();
    expect(documentRoot.firstElementChild).toBeNull();
    // The trap: the unwarmed-block query cannot tell this state from a warmed one.
    expect(document.querySelector("body > main.mm-document > *:not(.mm-warmed)")).toBeNull();

    await new Promise(resolve => setTimeout(resolve, 260));

    const skipped = perfMarkDetails("mm-minimap-refresh-skipped")
      .filter(detail => detail["reason"] === "not-scrollable");
    expect(skipped.length).toBeGreaterThan(0);
    expect(skipped.at(-1)).toMatchObject({ reason: "not-scrollable", deferred: true });
  });

  // The only-forward half of the same branch: when the placeholder estimate ALREADY
  // clears the viewport, today's build is correct and immediate, and readiness must not
  // touch that path. This is the regression that killed the gate-above-the-comparisons
  // shape — same setup as the test above, only the metrics differ.
  it("builds immediately on an unrealized document whose estimate already clears the viewport", async () => {
    setDocumentMetrics(2400, 600);
    bootstrap("on", 240000);
    await reachUnrealizedRefusalWindow(102);

    // Still unrealized at the moment of that decision, and it built anyway.
    expect(unrealizedBlockCount()).toBeGreaterThan(0);
    expect(perfMarkDetails("mm-minimap-refresh-skipped")
      .filter(detail => detail["reason"] === "not-scrollable")).toHaveLength(0);
    expect(perfMarkDetails("mm-minimap-refresh-end").length).toBeGreaterThan(0);
    expect(document.querySelector(".mm-minimap-content .mm-document")).not.toBeNull();
  });

  // Edge 1 — the layout owner. This is the shipped recovery door, now reached through
  // the single sink; the assertion is that routing it through the sink did not cost it
  // its decision half.
  it("builds the deferred minimap when the layout edge fires after the height is realized", async () => {
    setDocumentMetrics(1235, 1235);
    bootstrap("on", 240000);
    await reachUnrealizedRefusalWindow(103);
    expect(document.querySelector(".mm-minimap-content .mm-document")).toBeNull();

    // The warm-up realizes the blocks and the document reaches its real height.
    for (const block of document.querySelectorAll("body > main.mm-document > *")) {
      block.classList.add("mm-warmed");
    }
    setDocumentMetrics(68287, 1235);

    fireLayoutEdge();
    flushQueuedRafs();

    expect(document.querySelector(".mm-minimap-content .mm-document")).not.toBeNull();
    expect(document.querySelector(".mm-minimap-content")!.childElementCount).toBeGreaterThan(0);
    expect(document.body.classList.contains("mm-has-minimap")).toBe(true);
  });

  // Edge 2 — the warm-up's own terminal frame. The layout edge is deliberately NOT
  // fired here, so a build is attributable to this edge alone. This is the edge that
  // covers a growth swallowed by the widthHandleDragging gate.
  it("builds the deferred minimap on the warm-up's terminal frame without any layout edge", async () => {
    setDocumentMetrics(1235, 1235);
    bootstrap("on", 240000);
    await reachUnrealizedRefusalWindow(104);
    expect(document.querySelector(".mm-minimap-content .mm-document")).toBeNull();

    // Draining frames runs warmupSlice, which realizes the blocks; the height the
    // realized document reports is what the terminal frame then re-asks against.
    setDocumentMetrics(68287, 1235);
    flushQueuedRafs();

    expect(unrealizedBlockCount()).toBe(0);
    expect(document.querySelector(".mm-minimap-content .mm-document")).not.toBeNull();
    expect(document.querySelector(".mm-minimap-content")!.childElementCount).toBeGreaterThan(0);
    expect(document.body.classList.contains("mm-has-minimap")).toBe(true);
  });

  // ------------------------------------------------------------------
  // VALUE half
  // ------------------------------------------------------------------

  // minimapDocumentHeight is what reaches the document-cache snapshot. A producer that
  // grows the document after the clone was built must move the number that gets cached;
  // without the sink the snapshot keeps the build-time height forever.
  it("refreshes the cached document height when a producer grows the document after the build", async () => {
    const FIRST_HTML = "<h1 id='first'>First</h1><p>cached document</p>";
    setDocumentMetrics(2400, 600);
    bootstrap("on", 240000);

    load({
      type: "load-document",
      html: FIRST_HTML,
      documentName: "first.md",
      theme: "light",
      hasMermaid: false,
      renderId: 111,
    });
    await new Promise(resolve => setTimeout(resolve, 700));
    flushQueuedRafs();
    expect(document.querySelector(".mm-minimap-content .mm-document")).not.toBeNull();

    // A late producer grows the document; the layout edge is the owner that notices.
    setDocumentMetrics(5000, 600);
    fireLayoutEdge();
    flushQueuedRafs();

    messages.length = 0;
    load({
      type: "load-document",
      html: "<h1 id='second'>Second</h1><p>other document</p>",
      documentName: "second.md",
      theme: "light",
      hasMermaid: false,
      renderId: 112,
    });
    await new Promise(resolve => setTimeout(resolve, 700));
    flushQueuedRafs();

    load({
      type: "load-cached-document",
      cacheKey: rendererCacheKey(FIRST_HTML, "light"),
      documentName: "first.md",
      theme: "light",
      renderId: 113,
    });
    await new Promise(resolve => setTimeout(resolve, 300));
    flushQueuedRafs();

    const cacheHit = perfMarkDetails("mm-minimap-cache-hit").at(-1);
    expect(cacheHit).toBeDefined();
    expect(cacheHit!["documentHeight"]).toBe(5000);
  });

  // The other side of the same sink: a layout edge that does not move the height must
  // not write anything. Guards against the sink degrading into an unconditional
  // per-tick write on the resize path.
  it("leaves the cached document height alone when the layout edge reports no change", async () => {
    const FIRST_HTML = "<h1 id='steady'>Steady</h1><p>unchanged document</p>";
    setDocumentMetrics(2400, 600);
    bootstrap("on", 240000);

    load({
      type: "load-document",
      html: FIRST_HTML,
      documentName: "steady.md",
      theme: "light",
      hasMermaid: false,
      renderId: 121,
    });
    await new Promise(resolve => setTimeout(resolve, 700));
    flushQueuedRafs();

    fireLayoutEdge();
    fireLayoutEdge();
    flushQueuedRafs();

    messages.length = 0;
    load({
      type: "load-document",
      html: "<h1 id='other'>Other</h1><p>second document</p>",
      documentName: "other.md",
      theme: "light",
      hasMermaid: false,
      renderId: 122,
    });
    await new Promise(resolve => setTimeout(resolve, 700));
    flushQueuedRafs();

    load({
      type: "load-cached-document",
      cacheKey: rendererCacheKey(FIRST_HTML, "light"),
      documentName: "steady.md",
      theme: "light",
      renderId: 123,
    });
    await new Promise(resolve => setTimeout(resolve, 300));
    flushQueuedRafs();

    const cacheHit = perfMarkDetails("mm-minimap-cache-hit").at(-1);
    expect(cacheHit).toBeDefined();
    expect(cacheHit!["documentHeight"]).toBe(2400);
  });
});
