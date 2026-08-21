// The RESIZE edge, during a minimap panning drag.
//
// 269cc51 gives the panning drag one property: while the gesture is live the renderer
// performs no per-frame block-index search, no math-observation-window recompute, no
// source-line IPC and no updateMinimapViewport. Two sibling suites cover that property
// on the SCROLL edge (rendererMinimapDragSuppress.test.ts) and on the drag's own pin
// (rendererMinimapDragContentPin.test.ts). Neither can reach the LAYOUT edge: neither
// installs a ResizeObserver, and renderer.ts creates it inside its DOMContentLoaded
// listener, which under vitest never fires on its own.
//
// The layout edge is where the property was being violated. The ResizeObserver on
// main.mm-document + document.body gated only on `widthHandleDragging`, and below that
// gate sat three sinks that each reach canonical work:
//   * queueMinimapRefreshAfterLayoutSettles -> 100 ms debounce -> queueMinimapViewportUpdate
//   * scheduleResizeReactions              -> rAF            -> queueMinimapViewportUpdate
//   * requestAnimationFrame(() => postScroll())  — with NO suppression argument, while
//     the scroll coalescer next to it passes postScroll(isMinimapPanningDrag())
// That regime is not exotic: content-visibility blocks realize their real heights as the
// document scrolls, which moves body height, which IS this observer's trigger. A pan on
// an unwarmed document fires it repeatedly.
//
// The fourth call below that gate — reconcileMinimapWithDocumentHeight — is deliberately
// NOT suppressed, and the last test here pins that decision behaviourally rather than
// leaving it to a comment.
//
// HOW THE EDGE IS DRIVEN. happy-dom has no layout engine, so a real ResizeObserver would
// never deliver. It is stubbed at the constructor and its callback invoked explicitly —
// the production layout edge under test, not a substitute for it (same technique as
// vitest/minimapReadinessContract.test.ts).
//
// AMBIENT INPUTS. requestAnimationFrame is fully synthetic and drained explicitly;
// flushQueuedRafs throws rather than looping if the queue fails to settle. The only
// clock is vi's fake setTimeout/clearTimeout, used solely to drive the PRE-EXISTING
// 100 ms minimap-refresh debounce; no shipped code path here schedules a timer of its
// own. No Date/Math.random/Intl/locale/timezone/filesystem value is read. Cross-file
// listener leakage is neutralised by the addEventListener recorder below.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

type HostBridge = (message: unknown) => void;

type DragPerfWindow = Window & {
  __mmMathObserverPerfEnabled?: boolean;
  __mmRendererLoad: HostBridge;
  katex?: {
    render: () => void;
  };
  chrome?: {
    webview?: {
      postMessage: HostBridge;
    };
  };
};

const BLOCK_COUNT = 5;
const BLOCK_HEIGHT = 900;
const DOCUMENT_HEIGHT = BLOCK_COUNT * BLOCK_HEIGHT; // 4500
const VIEWPORT_HEIGHT = 600;
const MINIMAP_WIDTH = 80;
const MINIMAP_HEIGHT = 300;
const DOCUMENT_WIDTH = 720;

// renderer.ts MINIMAP_REFRESH_DEBOUNCE_MS — restated, not imported, so a change to the
// shipped debounce shows up here as a failing wait, not as a silently-retuned test.
// Citations in this file name SYMBOLS, not line numbers: anchors in renderer.ts drift.
const MINIMAP_REFRESH_DEBOUNCE_MS = 100;

const DOCUMENT_HTML = Array.from({ length: BLOCK_COUNT }, (_, index) =>
  `<p data-mm-block-index="${index}" data-mm-source-line="${index * 10 + 1}" `
  + `data-mm-source-end-line="${index * 10 + 9}">Block ${index}</p>`).join("\n");

// pointerdown at clientY 10 on an at-rest thumb (thumbTop 0) => grab offset 10, so
// desiredThumbTop is clientY-10 on every move. Both moves clear the 4px
// tentative->panning threshold, so the gesture is genuinely `panning` before any layout
// edge is fired.
const GRAB_CLIENT_Y = 10;
const DRAG_CLIENT_YS = [40, 90];

describe("renderer minimap panning suppression on the layout edge", () => {
  let rafCallbacks: FrameRequestCallback[];
  let resizeObserverCallbacks: ResizeObserverCallback[];
  let postedHostMessages: unknown[];
  let liveBlockOffsetReadCount: number;
  let minimapContentHeightReadCount: number;
  let documentScrollHeight: number;
  let detachGlobalListeners: Array<() => void>;

  beforeEach(async () => {
    vi.resetModules();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.documentElement.innerHTML =
      `<body><main class="mm-document">${DOCUMENT_HTML}</main></body>`;

    documentScrollHeight = DOCUMENT_HEIGHT;
    Object.defineProperty(document, "scrollingElement", {
      configurable: true,
      get: () => document.documentElement,
    });
    Object.defineProperty(document.documentElement, "scrollTop", {
      configurable: true,
      writable: true,
      value: 0,
    });
    Object.defineProperty(document.documentElement, "clientHeight", {
      configurable: true,
      value: VIEWPORT_HEIGHT,
    });
    // A GETTER, not a fixed value: the last test grows the document mid-gesture, which
    // is the exact producer this observer exists to catch.
    Object.defineProperty(document.documentElement, "scrollHeight", {
      configurable: true,
      get: () => documentScrollHeight,
    });
    Object.defineProperty(window, "innerWidth", { configurable: true, value: 1600 });
    Object.defineProperty(window, "innerHeight", { configurable: true, value: VIEWPORT_HEIGHT });
    Object.defineProperty(window, "scrollY", {
      configurable: true,
      get: () => document.documentElement.scrollTop,
    });

    rafCallbacks = [];
    vi.stubGlobal("requestAnimationFrame", (callback: FrameRequestCallback) => {
      rafCallbacks.push(callback);
      return rafCallbacks.length;
    });

    class FakeIntersectionObserver {
      constructor(_callback: IntersectionObserverCallback) {}
      observe(): void {}
      unobserve(): void {}
      disconnect(): void {}
    }
    vi.stubGlobal("IntersectionObserver", FakeIntersectionObserver as unknown as typeof IntersectionObserver);

    // The layout edge, held under test control. Nothing else in this bench can deliver
    // it, so every fireLayoutEdge() below is deliberate.
    resizeObserverCallbacks = [];
    vi.stubGlobal("ResizeObserver", class {
      constructor(callback: ResizeObserverCallback) {
        resizeObserverCallbacks.push(callback);
      }
      observe(): void { /* no layout engine to observe */ }
      unobserve(): void { /* no-op */ }
      disconnect(): void { /* no-op */ }
    });

    postedHostMessages = [];
    const hostWindow = window as unknown as DragPerfWindow;
    hostWindow.katex = { render: vi.fn() };
    hostWindow.chrome = {
      webview: {
        postMessage: (message) => postedHostMessages.push(message),
      },
    };

    vi.spyOn(window, "scrollTo").mockImplementation((options?: ScrollToOptions | number, y?: number) => {
      const requestedTop = typeof options === "number"
        ? (y ?? options)
        : (options?.top ?? document.documentElement.scrollTop);
      document.documentElement.scrollTop = requestedTop;
      document.dispatchEvent(new Event("scroll"));
    });

    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockImplementation(function (this: HTMLElement) {
      const element = this;
      const inMinimapClone = element.closest(".mm-minimap-content") !== null;
      if (element.classList.contains("mm-minimap")) {
        return rect(0, 0, MINIMAP_WIDTH, MINIMAP_HEIGHT);
      }
      if (element.classList.contains("mm-minimap-viewport")) {
        const top = readTranslateY(element.style.transform);
        return rect(0, top, MINIMAP_WIDTH, Number.parseFloat(element.style.height) || 67);
      }
      if (element.hasAttribute("data-mm-block-index")) {
        const blockIndex = Number.parseInt(element.dataset["mmBlockIndex"] ?? "0", 10);
        const top = blockIndex * BLOCK_HEIGHT
          - (inMinimapClone ? 0 : document.documentElement.scrollTop);
        return rect(120, top, DOCUMENT_WIDTH, BLOCK_HEIGHT);
      }
      if (element.classList.contains("mm-document")) {
        return rect(
          120,
          inMinimapClone ? 0 : -document.documentElement.scrollTop,
          DOCUMENT_WIDTH,
          documentScrollHeight);
      }
      return rect(0, 0, 0, 0);
    });

    // renderer.ts attaches document/window listeners at import time and never removes
    // them; a previous file's instance would keep answering this file's scroll events
    // from outside a drag and inflate every count below. Record and detach.
    detachGlobalListeners = [];
    for (const target of [document, window] as EventTarget[]) {
      const add = target.addEventListener.bind(target);
      vi.spyOn(target, "addEventListener").mockImplementation((
        type: string,
        listener: EventListenerOrEventListenerObject | null,
        options?: boolean | AddEventListenerOptions,
      ) => {
        detachGlobalListeners.push(() => target.removeEventListener(type, listener, options));
        add(type, listener, options);
      });
    }

    await import("../src/renderer");
    // renderer.ts installs the ResizeObserver inside its DOMContentLoaded listener, and
    // under vitest the document is already complete when the module is imported, so that
    // listener never runs on its own. Dispatching the event is what puts the shipped
    // layout edge into this bench at all.
    document.dispatchEvent(new Event("DOMContentLoaded"));
  });

  afterEach(() => {
    const hostWindow = window as unknown as DragPerfWindow;
    if (vi.isFakeTimers()) {
      vi.clearAllTimers();
    }
    vi.useRealTimers();
    hostWindow.__mmRendererLoad?.({ type: "clear-document" });
    for (const detach of detachGlobalListeners) detach();
    detachGlobalListeners = [];
    delete hostWindow.__mmMathObserverPerfEnabled;
    delete hostWindow.katex;
    delete hostWindow.chrome;
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  function load(message: unknown): void {
    (window as unknown as DragPerfWindow).__mmRendererLoad(message);
  }

  function flushQueuedRafs(limit = 60): void {
    for (let frame = 0; frame < limit && rafCallbacks.length > 0; frame++) {
      const callback = rafCallbacks.shift()!;
      callback(performance.now());
    }
    if (rafCallbacks.length > 0) {
      throw new Error("requestAnimationFrame queue did not settle");
    }
  }

  function fireLayoutEdge(): void {
    expect(resizeObserverCallbacks.length).toBeGreaterThan(0);
    for (const callback of resizeObserverCallbacks) {
      callback([], {} as ResizeObserver);
    }
  }

  function messagesOfType(type: string): unknown[] {
    return postedHostMessages.filter(message =>
      typeof message === "object"
      && message !== null
      && (message as { type?: unknown }).type === type);
  }

  function viewportUpdateCount(): number {
    return postedHostMessages.filter(message =>
      typeof message === "object"
      && message !== null
      && (message as { type?: unknown }).type === "perf-mark"
      && (message as { name?: unknown }).name === "mm-minimap-viewport-update").length;
  }

  type Fixture = {
    minimap: HTMLElement;
    content: HTMLElement;
    handleLeftWrites: string[];
  };

  async function prepareOverflowingMinimap(): Promise<Fixture> {
    load({
      type: "minimap-policy",
      minimapPolicy: {
        minHostWidth: 500,
        minScrollableViewportRatio: 0.1,
        maxDetailedDocumentHeight: 10000,
      },
    });
    load({ type: "load-document", html: DOCUMENT_HTML, hasMermaid: false });
    await Promise.resolve();
    await Promise.resolve();
    flushQueuedRafs();
    load({
      type: "mode-settle-probe",
      fontFamily: "serif",
      fontSize: 16,
      lineHeight: 1.6,
      maxWidth: DOCUMENT_WIDTH,
      minimapMode: "on",
      // Chrome ON: shouldShowMinimap must be able to return true, or the drag falls onto
      // the legacy linear branch and the width handle never leaves `hidden`.
      viewerChromeEnabled: true,
      documentScrollEnabled: true,
      wheelProxyEnabled: false,
      widthResizerVisibility: "always",
    });
    flushQueuedRafs();

    const minimap = document.querySelector<HTMLElement>(".mm-minimap");
    const content = document.querySelector<HTMLElement>(".mm-minimap-content");
    const documentElement = document.querySelector<HTMLElement>("body > main.mm-document");
    expect(minimap).not.toBeNull();
    expect(content).not.toBeNull();
    expect(documentElement).not.toBeNull();

    Object.defineProperty(minimap!, "clientWidth", { configurable: true, value: MINIMAP_WIDTH });
    Object.defineProperty(minimap!, "clientHeight", { configurable: true, value: MINIMAP_HEIGHT });
    // 4500 * (80/720) = 500 > 300, so overflowHeight is 200 and the content can pan.
    // Counted, because a re-read of this getter is how a cleared minimapContentHeight
    // cache (read inside updateMinimapViewportCore) becomes observable from outside.
    minimapContentHeightReadCount = 0;
    Object.defineProperty(content!, "scrollHeight", {
      configurable: true,
      get: () => {
        minimapContentHeightReadCount++;
        return DOCUMENT_HEIGHT;
      },
    });
    Object.defineProperty(documentElement!, "clientWidth", { configurable: true, value: DOCUMENT_WIDTH });
    Object.defineProperty(minimap!, "setPointerCapture", { configurable: true, value: vi.fn() });
    Object.defineProperty(minimap!, "releasePointerCapture", { configurable: true, value: vi.fn() });

    liveBlockOffsetReadCount = 0;
    for (const block of Array.from(document.querySelectorAll<HTMLElement>("[data-mm-block-index]"))) {
      const blockIndex = Number.parseInt(block.dataset["mmBlockIndex"] ?? "0", 10);
      const inMinimapClone = block.closest(".mm-minimap-content") !== null;
      Object.defineProperty(block, "offsetTop", {
        configurable: true,
        get: () => {
          // Only LIVE blocks: the clone's offsets belong to the clone-space map, which
          // the drag itself builds and which is not the work under suppression.
          if (!inMinimapClone) liveBlockOffsetReadCount++;
          return blockIndex * BLOCK_HEIGHT;
        },
      });
      Object.defineProperty(block, "offsetHeight", {
        configurable: true,
        get: () => {
          if (!inMinimapClone) liveBlockOffsetReadCount++;
          return BLOCK_HEIGHT;
        },
      });
      if (inMinimapClone) {
        // No layout in happy-dom, so offsetParent is null and elementTopWithinContainer
        // would bail, leaving the clone-space map empty and silently dropping the drag
        // onto the legacy fallback.
        Object.defineProperty(block, "offsetParent", { configurable: true, get: () => content! });
      }
    }

    document.dispatchEvent(new Event("scroll"));
    flushQueuedRafs();

    return { minimap: minimap!, content: content!, handleLeftWrites: recordLeftWrites() };
  }

  // Records every write to the width handle's inline `left`. Both handle-position
  // branches (updateWidthHandlePosition and updateWidthHandlePositionFromCssModel) end
  // in that one assignment, so this is a branch-independent witness that it ran.
  function recordLeftWrites(): string[] {
    const handle = document.querySelector<HTMLElement>(".mm-width-handle");
    expect(handle).not.toBeNull();
    const writes: string[] = [];
    let value = handle!.style.left;
    Object.defineProperty(handle!.style, "left", {
      configurable: true,
      get: () => value,
      set: (next: string) => {
        value = next;
        writes.push(next);
      },
    });
    return writes;
  }

  // Drives the gesture into `panning` and drains everything it queued, so that anything
  // observed after this call is attributable to the layout edge alone.
  function beginPanningDrag(fixture: Fixture): void {
    fixture.minimap.dispatchEvent(pointerEvent("pointerdown", GRAB_CLIENT_Y));
    for (const clientY of DRAG_CLIENT_YS) {
      fixture.minimap.dispatchEvent(pointerEvent("pointermove", clientY));
      flushQueuedRafs();
    }
  }

  it("keeps the width-handle reposition but drops the canonical minimap update on a resize tick", async () => {
    const fixture = await prepareOverflowingMinimap();
    (window as unknown as DragPerfWindow).__mmMathObserverPerfEnabled = true;
    beginPanningDrag(fixture);
    postedHostMessages.length = 0;
    fixture.handleLeftWrites.length = 0;

    // scheduleResizeReactions reached through its OTHER caller, so this test observes it
    // without the debounce and the postScroll rAF riding along.
    window.dispatchEvent(new Event("resize"));
    flushQueuedRafs();

    // POSITIVE CONTROL FIRST. If the handle write were 0 the suppression assertion below
    // would pass vacuously — on a fixture where the rAF simply never ran. It is also the
    // load-bearing half of the design: the minimap-pan release path runs no handle
    // reconciliation (unlike handleWidthHandlePointerUp / cancelWidthHandleDrag, which
    // both call updateWidthHandlePosition on release), so gating the
    // whole rAF would strand the handle at a stale x after a mid-pan resize.
    expect(fixture.handleLeftWrites.length).toBeGreaterThan(0);
    expect(viewportUpdateCount()).toBe(0);

    // And the deferred work is not lost: the release flush runs it once.
    fixture.minimap.dispatchEvent(pointerEvent("pointerup", DRAG_CLIENT_YS[DRAG_CLIENT_YS.length - 1]!));
    flushQueuedRafs();
    expect(viewportUpdateCount()).toBe(1);
  });

  it("drops the 100 ms debounced minimap refresh that a resize tick armed mid-drag", async () => {
    const fixture = await prepareOverflowingMinimap();
    (window as unknown as DragPerfWindow).__mmMathObserverPerfEnabled = true;
    beginPanningDrag(fixture);

    // Fake timers only from here, and only setTimeout/clearTimeout: rAF stays the
    // synthetic queue above, so the two schedulers never fight.
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    postedHostMessages.length = 0;

    fireLayoutEdge();
    // Drain the SAME-TICK sinks (scheduleResizeReactions, the postScroll rAF) before the
    // debounce fires, so the count taken here isolates the debounce from them. The drag
    // is deliberately still live across the whole window.
    flushQueuedRafs();
    const beforeDebounce = viewportUpdateCount();

    vi.advanceTimersByTime(MINIMAP_REFRESH_DEBOUNCE_MS);
    flushQueuedRafs();

    expect(viewportUpdateCount()).toBe(beforeDebounce);
    // The whole point of arming inside the window: the drag started BEFORE the timer and
    // is still running when it fires, so an arm-time read would have missed it.
    expect(beforeDebounce).toBe(0);

    fixture.minimap.dispatchEvent(pointerEvent("pointerup", DRAG_CLIENT_YS[DRAG_CLIENT_YS.length - 1]!));
    flushQueuedRafs();
    expect(viewportUpdateCount()).toBe(1);
  });

  it("posts the resize-tick scroll position without the block-index search behind it", async () => {
    const fixture = await prepareOverflowingMinimap();
    (window as unknown as DragPerfWindow).__mmMathObserverPerfEnabled = true;
    beginPanningDrag(fixture);
    postedHostMessages.length = 0;
    liveBlockOffsetReadCount = 0;

    fireLayoutEdge();
    flushQueuedRafs();

    // POSITIVE CONTROL: the observer's postScroll DID run — the suppressed branch still
    // publishes scrollTop/scrollHeight/clientHeight on its suppressed branch, so the host
    // scrollbar overlay keeps tracking a document that resizes mid-pan. Exactly one:
    // nothing else in this window raises a scroll event.
    expect(messagesOfType("scroll")).toHaveLength(1);
    // ...and it ran SUPPRESSED: findTopVisibleBlockIndex / findBottomVisibleBlockIndex
    // are the only readers of a live block's offsetTop/offsetHeight on this path.
    expect(liveBlockOffsetReadCount).toBe(0);

    // The instrument can produce a positive: the same counter goes up on the release
    // flush, which runs the same postScroll unsuppressed.
    fixture.minimap.dispatchEvent(pointerEvent("pointerup", DRAG_CLIENT_YS[DRAG_CLIENT_YS.length - 1]!));
    flushQueuedRafs();
    expect(liveBlockOffsetReadCount).toBeGreaterThan(0);
  });

  it("still reconciles the cached minimap document height when the document grows mid-drag", async () => {
    const fixture = await prepareOverflowingMinimap();
    (window as unknown as DragPerfWindow).__mmMathObserverPerfEnabled = true;
    beginPanningDrag(fixture);
    postedHostMessages.length = 0;
    minimapContentHeightReadCount = 0;

    // The producer this observer exists to catch: content-visibility blocks realizing
    // their real heights mid-gesture.
    documentScrollHeight = DOCUMENT_HEIGHT + BLOCK_HEIGHT;
    fireLayoutEdge();
    flushQueuedRafs();

    // This layout edge is the only refresh minimapDocumentHeight can get inside a
    // panning gesture — the sink's other caller, the warm-up's terminal frame, only
    // fires when a warm-up run terminates — and the release flush cannot supply one:
    // it passes a
    // layoutState, which takes the non-invalidating branch of
    // queueMinimapViewportUpdate. So if the recovery door were
    // folded into the suppression, the cache cleared here would never be cleared at all
    // and the next canonical update would reuse a stale measured height — a backward
    // step this suite refuses. The observable: a cleared minimapContentHeight forces the
    // next update to re-read minimapContent.scrollHeight.
    fixture.minimap.dispatchEvent(pointerEvent("pointerup", DRAG_CLIENT_YS[DRAG_CLIENT_YS.length - 1]!));
    flushQueuedRafs();
    expect(viewportUpdateCount()).toBe(1);
    expect(minimapContentHeightReadCount).toBeGreaterThan(0);
  });
});

function pointerEvent(type: string, clientY: number): MouseEvent {
  const event = new MouseEvent(type, {
    bubbles: true,
    cancelable: true,
    button: 0,
    clientY,
  });
  Object.defineProperty(event, "pointerId", {
    configurable: true,
    value: 1,
  });
  return event;
}

function rect(left: number, top: number, width: number, height: number): DOMRect {
  return {
    x: left,
    y: top,
    width,
    height,
    top,
    right: left + width,
    bottom: top + height,
    left,
    toJSON: () => ({}),
  } as DOMRect;
}

function readTranslateY(transform: string): number {
  const match = /translateY\((-?\d+(?:\.\d+)?)px\)/.exec(transform);
  return match ? Number.parseFloat(match[1]!) : 0;
}
