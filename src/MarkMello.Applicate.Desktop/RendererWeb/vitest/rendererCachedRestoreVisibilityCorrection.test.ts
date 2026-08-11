import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// THE FRAME THAT CORRECTS A CACHED RESTORE, AND THE TOKEN THAT DECIDES WHETHER IT RUNS.
//
// `restoreCachedMinimapContent` reinstates the OUTGOING document's posted minimap state
// verbatim (`postCachedMinimapState`), then schedules one animation frame that re-asks the
// LIVE visibility policy (`updateMinimapVisibility(true)`). The cached state is a snapshot
// of a decision taken under the conditions of another document at another moment; the
// frame is what makes the restore agree with the conditions now.
//
// Two separate things are pinned here, because two separate things can break:
//
//   1. THE CORRECTION ITSELF. Nothing held it: deleting the `updateMinimapVisibility(true)`
//      call from that frame left the whole renderer suite green. Case 1 below flips one
//      ambient condition the cached state cannot know about -- host width, which
//      `shouldShowMinimap` reads and `shouldBuildDetailedMinimapContent` does not -- so the
//      cached "visible" is wrong at restore time and only the frame can say so.
//
//   2. THE GUARD THE CORRECTION RUNS UNDER. The frame was gated on `layoutReadyGeneration`,
//      a counter that answers "has a layout-ready been scheduled", not "is this restore
//      still the current document". It increments in TWO places -- the document-lifecycle
//      owner AND every `scheduleLayoutReady` -- and the second one fires on this very path:
//      a cached fragment still holding unrendered math takes the fallback pipeline, whose
//      `initialVisibleReady` resolves in a microtask and schedules layout-ready BEFORE the
//      frame runs. The frame then aborted against its own load. Case 2 reproduces exactly
//      that ordering; case 3 is its only-forward half -- a real supersession must still
//      abort the frame.
//
// Ambient inputs: `window.innerWidth`, `document.documentElement.clientHeight/scrollHeight`
// and `getBoundingClientRect` are all pinned explicitly below, and every animation frame is
// captured rather than delivered by the environment. No clock is advanced past a frame
// boundary and no timer decides any assertion.

type HostBridge = (message: unknown) => void;

// `minHostWidth` is the lever: `shouldShowMinimap` gates on it (renderer.ts:4051) while
// `shouldBuildDetailedMinimapContent` never reads it, so narrowing the window flips the
// VISIBILITY decision without touching the CONTENT decision. That separation is what makes
// case 1 a test of the correction rather than of the build gate above it.
const MIN_HOST_WIDTH = 1100;
const WIDE_HOST_WIDTH = 1600;
const NARROW_HOST_WIDTH = 900;

const CACHED_HTML = "<h1 id='first'>First</h1><p>cached document</p>";
const CACHED_MATH_HTML =
  "<h1 id='first'>First</h1><p>cached document</p>"
  + "<p><span class=\"math-inline\" data-tex=\"x^2\">x^2</span></p>";
const OTHER_HTML = "<h1 id='second'>Second</h1><p>other document</p>";
// Never seeded into the cache, so the load that supersedes the restore in case 3 takes the
// COLD path. A document that is already cached would restore its own snapshot and emit the
// very mark that case asserts is absent -- which is how the first draft of it went green
// for the wrong reason.
const UNCACHED_HTML = "<h1 id='third'>Third</h1><p>never stored</p>";

function makePolicy() {
  return {
    type: "minimap-policy",
    minimapPolicy: {
      minHostWidth: MIN_HOST_WIDTH,
      minScrollableViewportRatio: 1.5,
      maxDetailedDocumentHeight: 240_000.0,
    },
  };
}

function makePreferences() {
  return {
    type: "reading-preferences",
    fontFamily: "serif",
    fontSize: 16,
    lineHeight: 1.6,
    maxWidth: 720,
    // "auto" is the mode whose decision depends on host width at all. "on" would make
    // `shouldShowMinimap` return true unconditionally and the flip below unobservable.
    minimapMode: "auto",
    viewerChromeEnabled: true,
    documentScrollEnabled: true,
    wheelProxyEnabled: false,
    widthResizerVisibility: "always",
  };
}

// Mirrors createProcessedDocumentCacheKey so the restore addresses the entry the outgoing
// store wrote. A wrong key is a cache MISS, which returns from applyLoadDocument before
// anything under test runs -- hence the explicit cache-hit assertions in every case.
function rendererCacheKey(html: string, theme: "light" | "dark" | "classic-white"): string {
  let hash = 2166136261;
  for (let index = 0; index < html.length; index++) {
    hash ^= html.charCodeAt(index);
    hash = Math.imul(hash, 16777619);
  }
  return `${theme}|${html.length}|${(hash >>> 0).toString(16).padStart(8, "0")}`;
}

let frames: FrameRequestCallback[] = [];
let messages: unknown[] = [];

function setHostWidth(width: number): void {
  Object.defineProperty(window, "innerWidth", { configurable: true, value: width });
}

// Runs ONLY the frames already queued, never the ones those frames queue. Draining
// transitively would let the warm-up chain and the viewport pipeline run, and either could
// re-apply the visibility policy on its own -- which would keep case 1 green with the
// correction deleted, i.e. exactly the vacuity this file exists to remove.
function runQueuedFrames(): number {
  const queued = frames;
  frames = [];
  for (const callback of queued) {
    callback(0);
  }
  return queued.length;
}

function hasPerfMark(name: string): boolean {
  return messages.some(message =>
    typeof message === "object"
    && message !== null
    && (message as { type?: unknown }).type === "perf-mark"
    && (message as { name?: unknown }).name === name);
}

function minimapStates(): Array<{ visible: boolean; reservedWidth: number }> {
  return messages
    .filter((message): message is { type: string; visible: boolean; reservedWidth: number } =>
      typeof message === "object"
      && message !== null
      && (message as { type?: unknown }).type === "minimap-state")
    .map(message => ({ visible: message.visible, reservedWidth: message.reservedWidth }));
}

function minimapRoot(): HTMLElement {
  const root = document.querySelector<HTMLElement>(".mm-minimap");
  if (!root) {
    throw new Error("expected the minimap root to be mounted");
  }
  return root;
}

async function loadRenderer(): Promise<HostBridge> {
  vi.resetModules();
  document.documentElement.innerHTML =
    `<head><title>MarkMello</title></head>`
    + `<body><main class="mm-document"></main></body>`;
  // happy-dom reports 0 for every geometry; a non-scrolling document is denied by
  // `shouldBuildDetailedMinimapContent` with "not-scrollable" and no clone is ever built.
  Object.defineProperty(document, "scrollingElement", {
    configurable: true,
    get: () => document.documentElement,
  });
  Object.defineProperty(document.documentElement, "clientHeight", { configurable: true, value: 600 });
  Object.defineProperty(document.documentElement, "scrollHeight", { configurable: true, value: 2400 });
  document.documentElement.style.setProperty("--mm-minimap-width", "136px");
  document.documentElement.style.setProperty("--mm-minimap-gap", "16px");
  setHostWidth(WIDE_HOST_WIDTH);

  frames = [];
  vi.stubGlobal("requestAnimationFrame", (callback: FrameRequestCallback) => {
    frames.push(callback);
    return frames.length;
  });
  vi.stubGlobal("ResizeObserver", class {
    constructor(_callback: ResizeObserverCallback) { /* held, never delivered */ }
    observe(): void { /* no-op */ }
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
  return (window as unknown as { __mmRendererLoad: HostBridge }).__mmRendererLoad;
}

// The cold load's own settle path is timer- and promise-backed; this lets it complete so the
// outgoing store carries a real minimap snapshot. It bounds SET-UP only -- no assertion
// below depends on how long this waits.
async function letLoadSettle(): Promise<void> {
  await new Promise(resolve => setTimeout(resolve, 700));
  runQueuedFrames();
  runQueuedFrames();
}

// Seeds the cache with `html` under a minimap-visible policy, then leaves another document
// on screen. Returns the key the restore must address.
async function seedCachedDocument(load: HostBridge, html: string): Promise<string> {
  load(makePolicy());
  load(makePreferences());
  runQueuedFrames();

  load({ type: "load-document", html, documentName: "first.md", theme: "light", hasMermaid: false, renderId: 1 });
  await letLoadSettle();
  load({ type: "load-document", html: OTHER_HTML, documentName: "second.md", theme: "light", hasMermaid: false, renderId: 2 });
  await letLoadSettle();
  return rendererCacheKey(html, "light");
}

beforeEach(() => {
  delete (window as unknown as { chrome?: unknown }).chrome;
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe("cached restore minimap visibility correction", () => {
  it("re-asks the live visibility policy instead of keeping the cached decision", async () => {
    const load = await loadRenderer();
    const cacheKey = await seedCachedDocument(load, CACHED_HTML);

    // The host window narrows below the policy's minimum while the OTHER document is on
    // screen. Nothing in the cached snapshot can know this happened.
    setHostWidth(NARROW_HOST_WIDTH);

    messages = [];
    load({
      type: "load-cached-document",
      cacheKey,
      documentName: "first.md",
      theme: "light",
      hasMermaid: false,
      renderId: 3,
    });

    // Anti-vacuity 1: a cache MISS returns before anything under test, and the snapshot
    // path specifically must have been taken -- without it there is no frame at all.
    expect(hasPerfMark("mm-load-document-cache-hit"), "the restore must hit the document cache").toBe(true);
    expect(hasPerfMark("mm-minimap-cache-hit"), "the restore must take the minimap snapshot path").toBe(true);
    // Anti-vacuity 2: the reinstated state really is the stale one. If the synchronous
    // burst already left the minimap hidden, the assertion after the frame would hold with
    // the correction deleted and prove nothing.
    expect(
      minimapRoot().hidden,
      "the cached state is reinstated verbatim, so the restore starts from the stale 'visible'"
    ).toBe(false);

    const ranFrames = runQueuedFrames();
    expect(ranFrames, "the restore must have queued the frame this test runs").toBeGreaterThan(0);

    expect(
      minimapRoot().hidden,
      "the restore's frame must re-ask shouldShowMinimap; the host is now too narrow for the minimap"
    ).toBe(true);
    expect(
      minimapStates().at(-1),
      "and the host must be told, or it keeps reserving width for a minimap that is not shown"
    ).toEqual({ visible: false, reservedWidth: 0 });
  });

  it("is not stranded by a layout-ready scheduled for its own document", async () => {
    const load = await loadRenderer();
    // The cached fragment still holds unrendered math, so `completeCachedDocumentLoad`
    // enters `runLoadDocumentInitialRenderPipeline` instead of the fully-rendered exit.
    const cacheKey = await seedCachedDocument(load, CACHED_MATH_HTML);

    setHostWidth(NARROW_HOST_WIDTH);

    messages = [];
    load({
      type: "load-cached-document",
      cacheKey,
      documentName: "first.md",
      theme: "light",
      hasMermaid: false,
      renderId: 3,
    });

    expect(hasPerfMark("mm-load-document-cache-hit"), "the restore must hit the document cache").toBe(true);
    expect(hasPerfMark("mm-minimap-cache-hit"), "the restore must take the minimap snapshot path").toBe(true);
    // Anti-vacuity: this must be the FALLBACK-PIPELINE restore, not the fully-rendered one.
    // The fully-rendered exit posts `mm-restore-math-scan-end` and never schedules a
    // layout-ready, so it could not strand anything and would make this case vacuous.
    expect(
      hasPerfMark("mm-restore-math-scan-end"),
      "unrendered math must send this restore down the fallback pipeline, not the fully-rendered exit"
    ).toBe(false);

    // One macrotask hop: the pipeline's `initialVisibleReady` is already resolved, so its
    // await chain settles in microtasks and `scheduleLayoutReady` increments the layout-ready
    // counter here -- strictly before the frame queued during the synchronous burst runs.
    await new Promise(resolve => setTimeout(resolve, 0));
    expect(
      hasPerfMark("mm-initial-visible-ready"),
      "the fallback pipeline must have reached the point where it schedules layout-ready"
    ).toBe(true);

    runQueuedFrames();

    expect(
      hasPerfMark("mm-restore-minimap-frame-end"),
      "a layout-ready scheduled for THIS document must not abort THIS document's restore frame"
    ).toBe(true);
  });

  // Only-forward: the guard must still abort. A restore superseded by another document load
  // has to stay silent -- the frame would otherwise write chrome state for a document that
  // is no longer on screen.
  it("still aborts the frame when another document load supersedes the restore", async () => {
    const load = await loadRenderer();
    const cacheKey = await seedCachedDocument(load, CACHED_HTML);

    load({
      type: "load-cached-document",
      cacheKey,
      documentName: "first.md",
      theme: "light",
      hasMermaid: false,
      renderId: 3,
    });
    expect(hasPerfMark("mm-minimap-cache-hit"), "the restore must take the minimap snapshot path").toBe(true);

    // The user switches away again before the restore's frame is delivered.
    messages = [];
    load({ type: "load-document", html: UNCACHED_HTML, documentName: "third.md", theme: "light", hasMermaid: false, renderId: 4 });

    // Anti-vacuity: the superseding load must NOT itself be a cache hit, or it would take
    // the snapshot path and emit the mark this case asserts is absent.
    expect(hasPerfMark("mm-load-document-cache-hit"), "the superseding load must be a cold load").toBe(false);
    expect(hasPerfMark("mm-minimap-cache-hit"), "the superseding load must not restore a snapshot").toBe(false);

    runQueuedFrames();

    expect(
      hasPerfMark("mm-restore-minimap-frame-end"),
      "a superseded restore's frame must not run against the document that replaced it"
    ).toBe(false);
  });
});
