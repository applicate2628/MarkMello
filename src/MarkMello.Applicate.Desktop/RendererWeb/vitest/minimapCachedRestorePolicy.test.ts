import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// THE CONTRACT: a cached minimap snapshot is adopted only if the CONTENT-BUILD policy
// owner (shouldBuildDetailedMinimapContent) still says this document may have detailed
// minimap content. The restore path was the single mount site that never asked it —
// every other one does (refreshMinimapContent, ensureDetailedMinimapContentForVisiblePath,
// the reading-preferences phase B, the minimap-policy message).
//
// WHY THE ASSERTIONS ARE SYNCHRONOUS. restoreCachedMinimapContent posts an animation
// frame that re-asks the VISIBILITY policy, and that frame is gated on
// layoutReadyGeneration, which scheduleLayoutReady also increments — the stranding the
// renderer documents in its own words at the mark comment inside that frame. So the
// frame may never run, and a test that drained frames before asserting would be testing
// the mitigation instead of the contract. Every assertion below therefore reads the
// state the restore left BEFORE any frame was drained.
//
// NO TIMERS in the code under test. The real-time awaits here drive the pre-existing
// initial-render pipeline so a document reaches the cache at all; nothing in the change
// schedules or reads a clock.
//
// Ambient inputs: none. No locale, timezone, randomness, network or filesystem ordering
// participates; document metrics and window.innerWidth are pinned per test.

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
  minimapMode: ReadingPreferencesMessage["minimapMode"] = "on",
  viewerChromeEnabled = true
): ReadingPreferencesMessage => ({
  type: "reading-preferences",
  fontFamily: "serif",
  fontSize: 16,
  lineHeight: 1.6,
  maxWidth: 720,
  minimapMode,
  viewerChromeEnabled,
  documentScrollEnabled: true,
  wheelProxyEnabled: false,
  widthResizerVisibility: "always",
});

// renderer.ts's own cache key, mirrored so a restore addresses the entry an earlier load
// stored. Same helper as minimapReadinessContract.test.ts / rendererWarmupArming.test.ts.
function rendererCacheKey(html: string, theme: "light" | "dark" | "classic-white"): string {
  let hash = 2166136261;
  for (let index = 0; index < html.length; index++) {
    hash ^= html.charCodeAt(index);
    hash = Math.imul(hash, 16777619);
  }
  return `${theme}|${html.length}|${(hash >>> 0).toString(16).padStart(8, "0")}`;
}

const CACHED_HTML = "<h1 id='cached'>Cached</h1><p>cached document body</p>";
const OTHER_HTML = "<h1 id='other'>Other</h1><p>the document switched to</p>";

describe("cached minimap restore consults the content-build policy", () => {
  let rafCallbacks: FrameRequestCallback[];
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
    vi.stubGlobal("requestAnimationFrame", (callback: FrameRequestCallback) => {
      rafCallbacks.push(callback);
      return rafCallbacks.length;
    });
    // happy-dom has no layout engine, so a real ResizeObserver would never deliver.
    // Held inert: this file asserts the synchronous restore decision, and the recovery
    // door on that observer must not be able to paper over a wrong one.
    vi.stubGlobal("ResizeObserver", class {
      constructor(_callback: ResizeObserverCallback) { /* held inert on purpose */ }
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

  function postedMinimapStates(): Array<{ visible: boolean; reservedWidth: number }> {
    return messages
      .filter((message): message is { type: string; visible: boolean; reservedWidth: number } =>
        typeof message === "object"
        && message !== null
        && (message as { type?: unknown }).type === "minimap-state")
      .map(message => ({ visible: message.visible, reservedWidth: message.reservedWidth }));
  }

  function minimapContentChildCount(): number {
    return document.querySelector(".mm-minimap-content")?.childElementCount ?? -1;
  }

  // `hidden` widened to `boolean | "until-found"` in the DOM lib; keep the element's own
  // type rather than narrowing it here, so the assertions compare what the DOM reports.
  function minimapRootHidden(): HTMLElement["hidden"] | undefined {
    return (document.querySelector(".mm-minimap") as HTMLElement | null)?.hidden;
  }

  function unrealizedBlockCount(): number {
    return document.querySelectorAll("body > main.mm-document > *:not(.mm-warmed)").length;
  }

  function bootstrap(minimapMode: ReadingPreferencesMessage["minimapMode"] = "on"): void {
    load({
      type: "minimap-policy",
      minimapPolicy: { minHostWidth: 500, minScrollableViewportRatio: 0.1, maxDetailedDocumentHeight: 240000 },
    });
    load(makePreferences(minimapMode));
    flushQueuedRafs();
  }

  // Builds a clone for CACHED_HTML, then switches away so applyLoadDocument's
  // preserveCurrentDocumentCache stores it WITH a minimap snapshot. Asserts the snapshot
  // preconditions rather than assuming them — a test whose "restore was refused" reading
  // is really "there was never anything to restore" proves nothing.
  async function cacheADocumentWithAMinimapSnapshot(): Promise<void> {
    load({
      type: "load-document",
      html: CACHED_HTML,
      documentName: "cached.md",
      theme: "light",
      hasMermaid: false,
      renderId: 301,
    });
    await new Promise(resolve => setTimeout(resolve, 700));
    flushQueuedRafs();
    // Precondition: a clone really exists, so the snapshot capture has something to take.
    // extractMinimapSnapshot returns null on an empty mount, which would make every
    // assertion below vacuous.
    expect(document.querySelector(".mm-minimap-content .mm-document")).not.toBeNull();
    expect(minimapContentChildCount()).toBeGreaterThan(0);

    load({
      type: "load-document",
      html: OTHER_HTML,
      documentName: "other.md",
      theme: "light",
      hasMermaid: false,
      renderId: 302,
    });
    await new Promise(resolve => setTimeout(resolve, 700));
    flushQueuedRafs();
  }

  function restoreTheCachedDocument(): void {
    messages.length = 0;
    load({
      type: "load-cached-document",
      cacheKey: rendererCacheKey(CACHED_HTML, "light"),
      documentName: "cached.md",
      theme: "light",
      renderId: 303,
    });
  }

  // ------------------------------------------------------------------
  // The defect: the two user settings the policy owns
  // ------------------------------------------------------------------

  it("does not reinstate a cached clone after the minimap was switched off", async () => {
    bootstrap("on");
    await cacheADocumentWithAMinimapSnapshot();

    // The user switches the minimap off while the OTHER document is on screen, so
    // nothing empties the already-captured snapshot of the cached one.
    load(makePreferences("off"));
    flushQueuedRafs();
    await new Promise(resolve => setTimeout(resolve, 300));
    flushQueuedRafs();

    restoreTheCachedDocument();

    // Synchronous, before any frame: no clone mounted, and the policy was applied
    // through its owner rather than skipped.
    expect(minimapContentChildCount()).toBe(0);
    expect(document.querySelector(".mm-minimap-content .mm-document")).toBeNull();
    expect(perfMarkDetails("mm-minimap-cache-hit")).toHaveLength(0);
    expect(perfMarkDetails("mm-minimap-refresh-skipped").at(-1))
      .toMatchObject({ reason: "mode-off", deferred: false });

    // The host is what makes this user-visible: postCachedMinimapState replayed the
    // CACHED posted state, so the host was told to reserve minimap width for a minimap
    // the user had switched off.
    expect(minimapRootHidden()).toBe(true);
    expect(document.body.classList.contains("mm-has-minimap")).toBe(false);
    expect(postedMinimapStates()).toEqual([{ visible: false, reservedWidth: 0 }]);
  });

  // The record left open whether the other gates behave like mode-off. chrome-off is the
  // second gate that is a user setting rather than a measurement, and it reaches the same
  // categorical branch.
  it("does not reinstate a cached clone while viewer chrome is off", async () => {
    bootstrap("on");
    await cacheADocumentWithAMinimapSnapshot();

    load(makePreferences("on", false));
    flushQueuedRafs();
    await new Promise(resolve => setTimeout(resolve, 300));
    flushQueuedRafs();

    restoreTheCachedDocument();

    expect(minimapContentChildCount()).toBe(0);
    expect(perfMarkDetails("mm-minimap-cache-hit")).toHaveLength(0);
    expect(perfMarkDetails("mm-minimap-refresh-skipped").at(-1))
      .toMatchObject({ reason: "chrome-off", deferred: false });
    expect(minimapRootHidden()).toBe(true);
    expect(postedMinimapStates()).toEqual([{ visible: false, reservedWidth: 0 }]);
  });

  // ------------------------------------------------------------------
  // Only-forward: the two paths that must stay exactly as they were
  // ------------------------------------------------------------------

  // The instrument's positive control. Identical setup, policy left alone: the restore
  // still takes the cheap path. Without this, "no cache hit" above would be consistent
  // with a gate that refuses everything.
  it("still reinstates the cached clone when the policy is unchanged", async () => {
    bootstrap("on");
    await cacheADocumentWithAMinimapSnapshot();

    restoreTheCachedDocument();

    expect(minimapContentChildCount()).toBeGreaterThan(0);
    expect(document.querySelector(".mm-minimap-content .mm-document")).not.toBeNull();
    expect(perfMarkDetails("mm-minimap-cache-hit")).toHaveLength(1);
    expect(perfMarkDetails("mm-minimap-refresh-skipped")).toHaveLength(0);
    expect(minimapRootHidden()).toBe(false);
    expect(postedMinimapStates()).toEqual([{ visible: true, reservedWidth: 168 }]);
  });

  // THE ONLY-FORWARD GUARD WITH TEETH. A restore is taken while the document is still
  // unrealized by construction — preserveCurrentProcessedDocument strips `mm-warmed` off
  // every cached node — so a height comparison there is a comparison against the
  // contain-intrinsic-size estimate, not a measurement. A gate on bare `!allowed` would
  // throw the cached clone away on that estimate and force a full rebuild; the refusal
  // must be FINAL to stop the restore. Narrowing the guard to `!allowed` turns this red
  // while every test above stays green.
  it("still reinstates the cached clone when the height refusal is only deferred", async () => {
    bootstrap("on");
    await cacheADocumentWithAMinimapSnapshot();

    // The estimate does not clear the viewport, so the owner is about to answer
    // not-scrollable — on the refusal side, which is where the readiness read lives.
    setDocumentMetrics(600, 600);

    restoreTheCachedDocument();

    // The carve-out is genuinely exercised rather than vacuous: the restored blocks
    // really are unrealized at the instant the decision was taken.
    expect(unrealizedBlockCount()).toBeGreaterThan(0);
    expect(minimapContentChildCount()).toBeGreaterThan(0);
    expect(perfMarkDetails("mm-minimap-cache-hit")).toHaveLength(1);
    expect(perfMarkDetails("mm-minimap-refresh-skipped")).toHaveLength(0);
  });
});
