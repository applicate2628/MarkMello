// Drag-time CONTENT pin, at the DOM level.
//
// During a minimap panning drag, updateMinimapViewport is suppressed for the whole
// gesture (269cc51), so any minimap surface the drag does not pin itself simply
// freezes until pointerup. The indicator has been pinned since 250bd01; the content
// was not, which froze the thumbnail under a moving indicator.
//
// WHY THIS IS A SEPARATE FILE FROM rendererMinimapDragSuppress.test.ts
// That suite cannot reach this code, for two independent, separately-sufficient
// reasons:
//   1. it loads viewerChromeEnabled:false, so shouldShowMinimap is false at
//      renderer.ts:3878, updateMinimapViewportCore leaves currentMinimapLayout null
//      (renderer.ts:4176), the guard at renderer.ts:4416 fails, and the drag takes the
//      legacy linear fallback (renderer.ts:4457) instead of the block-anchor path;
//   2. even with the minimap shown, its geometry (minimapWidth 80 / documentWidth 720
//      -> scale 1/9; clone scrollHeight 2400 -> projected 266.67 < minimap height 300)
//      gives overflowHeight 0, so the content has no room to pan at all and a "content
//      moves" assertion would stay RED no matter how correct the code is.
// This file re-fixtures both: chrome on, and a clone tall enough to overflow
// (scrollHeight 4500 -> projected 500 vs window 300 -> overflowHeight 200).
//
// It is a separate FILE, not a second describe, because renderer.ts registers
// document/window listeners at import time. A second renderer instance in the same
// file keeps answering scroll events from the first instance, which is not dragging —
// its unsuppressed postScroll then queues a canonical minimap update and inflates the
// mm-minimap-viewport-update count. Vitest isolates files, and the listener teardown
// below isolates the tests inside this one, so neither assertion depends on run order.
//
// AMBIENT INPUTS
// Nothing here is time-, order-, or environment-dependent, so there is no seed or
// clock to pin. requestAnimationFrame is fully synthetic: callbacks are queued into an
// array and drained explicitly, and flushQueuedRafs throws rather than looping if the
// queue fails to settle, so no assertion can straddle an unobserved frame boundary. No
// setTimeout is ever fired, no Date/Math.random/Intl/locale/timezone value is read, and
// no filesystem order is involved. Every geometry the renderer reads is stubbed to a
// constant. Cross-test order is neutralised by the listener teardown in afterEach; the
// only ambient input that ever mattered here was the leaked listener, and it is owned.
//
// WHAT IS AND IS NOT COVERED HERE
// vitest/minimapLayout.test.ts "drag-time content pin" already owns the ARITHMETIC
// identity (pin == canonical contentTranslateY across the whole track, in three
// geometries, including the minimum-thumb-height regime where feeding the CLAMPED
// indicator top diverges). None of that is re-derived here. This file covers only
// what pure arithmetic cannot see: that the gesture actually WRITES the pin to the
// DOM, once per pointermove, synchronously, and that the release flush lands on the
// same value.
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

// Restated from the fixture numbers, deliberately NOT imported from minimapLayout:
// this suite must go red if the renderer stops agreeing with the layout module, so it
// may not share the module's arithmetic. scale 1/9; projected 500; overflow 200;
// maxScroll 3900; thumbSlope = scale - overflow/maxScroll.
const SCALE = MINIMAP_WIDTH / DOCUMENT_WIDTH;
const OVERFLOW_HEIGHT = DOCUMENT_HEIGHT * SCALE - MINIMAP_HEIGHT;
const MAX_SCROLL = DOCUMENT_HEIGHT - VIEWPORT_HEIGHT;
const THUMB_SLOPE = SCALE - OVERFLOW_HEIGHT / MAX_SCROLL;

const DOCUMENT_HTML = Array.from({ length: BLOCK_COUNT }, (_, index) =>
  `<p data-mm-block-index="${index}" data-mm-source-line="${index * 10 + 1}" `
  + `data-mm-source-end-line="${index * 10 + 9}">Block ${index}</p>`).join("\n");

// pointerdown lands at clientY 10 on an at-rest thumb (thumbTop 0), so the grab offset
// is 10 and desiredThumbTop is clientY-10 on every move. Every step clears the 4px
// tentative->panning threshold, and the last one (desired 230) still sits below
// thumbTravel 233.33, so NOTHING in this drag is clamped: each move must produce a
// distinct, unclamped pin. A drag that ran into the clamp would let a frozen content
// transform pass as "correct at the limit".
const DRAG_CLIENT_YS = [30, 70, 120, 180, 240];
const GRAB_CLIENT_Y = 10;

describe("renderer minimap panning content pin", () => {
  let rafCallbacks: FrameRequestCallback[];
  let postedHostMessages: unknown[];
  let liveBlockRectReadCount: number;
  let detachGlobalListeners: Array<() => void>;

  beforeEach(async () => {
    vi.resetModules();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.documentElement.innerHTML =
      `<body><main class="mm-document">${DOCUMENT_HTML}</main></body>`;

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
    Object.defineProperty(document.documentElement, "scrollHeight", {
      configurable: true,
      value: DOCUMENT_HEIGHT,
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

    liveBlockRectReadCount = 0;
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
        // The block-anchor drag reads a LIVE block's rect once per move, at
        // docScrollTopForCloneY (renderer.ts:4086). The sibling suite's
        // liveBlockLayoutReadCount counts only offsetTop/offsetHeight and is
        // structurally blind to this read.
        if (!inMinimapClone) liveBlockRectReadCount++;
        const top = blockIndex * BLOCK_HEIGHT
          - (inMinimapClone ? 0 : document.documentElement.scrollTop);
        return rect(120, top, DOCUMENT_WIDTH, BLOCK_HEIGHT);
      }
      if (element.classList.contains("mm-document")) {
        return rect(
          120,
          inMinimapClone ? 0 : -document.documentElement.scrollTop,
          DOCUMENT_WIDTH,
          DOCUMENT_HEIGHT);
      }
      return rect(0, 0, 0, 0);
    });

    // renderer.ts attaches document/window listeners at import time and never removes
    // them. Without this, the PREVIOUS test's module instance keeps handling scroll
    // events raised by THIS test's drag; not being in a drag itself, its postScroll is
    // unsuppressed and queues a canonical minimap update, so the suppression assertion
    // below would pass or fail depending on how many tests ran before it. Record every
    // listener added from here on and detach them in afterEach.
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
  });

  afterEach(() => {
    const hostWindow = window as unknown as DragPerfWindow;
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

  function flushQueuedRafs(limit = 40): void {
    for (let frame = 0; frame < limit && rafCallbacks.length > 0; frame++) {
      const callback = rafCallbacks.shift()!;
      callback(performance.now());
    }
    if (rafCallbacks.length > 0) {
      throw new Error("requestAnimationFrame queue did not settle");
    }
  }

  function perfMessages(name: string): unknown[] {
    return postedHostMessages.filter(message =>
      typeof message === "object"
      && message !== null
      && (message as { type?: unknown }).type === "perf-mark"
      && (message as { name?: unknown }).name === name);
  }

  type MinimapFixture = {
    minimap: HTMLElement;
    content: HTMLElement;
    viewport: HTMLElement;
    contentWrites: string[];
    viewportWrites: string[];
  };

  // Record every assignment to one element's style.transform. Comparing the first and
  // last value cannot separate "moved on each of 5 frames" from "moved once at the
  // end", which is exactly the shape of the bug being covered — so counting the writes
  // is the point of instrumenting the setter rather than sampling the value.
  function recordTransformWrites(element: HTMLElement): string[] {
    const writes: string[] = [];
    let value = element.style.transform;
    Object.defineProperty(element.style, "transform", {
      configurable: true,
      get: () => value,
      set: (next: string) => {
        value = next;
        writes.push(next);
      },
    });
    return writes;
  }

  async function prepareOverflowingMinimap(): Promise<MinimapFixture> {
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
      // The one flag that decides whether this suite exercises the block-anchor path
      // at all: false here makes shouldShowMinimap return early at renderer.ts:3878.
      viewerChromeEnabled: true,
      documentScrollEnabled: true,
      wheelProxyEnabled: false,
      widthResizerVisibility: "always",
    });
    flushQueuedRafs();

    const minimap = document.querySelector<HTMLElement>(".mm-minimap");
    const content = document.querySelector<HTMLElement>(".mm-minimap-content");
    const viewport = document.querySelector<HTMLElement>(".mm-minimap-viewport");
    const documentElement = document.querySelector<HTMLElement>("body > main.mm-document");
    expect(minimap).not.toBeNull();
    expect(content).not.toBeNull();
    expect(viewport).not.toBeNull();
    expect(documentElement).not.toBeNull();

    Object.defineProperty(minimap!, "clientWidth", { configurable: true, value: MINIMAP_WIDTH });
    Object.defineProperty(minimap!, "clientHeight", { configurable: true, value: MINIMAP_HEIGHT });
    // 4500 * (80/720) = 500 > 300, so overflowHeight is 200 and the content can pan.
    Object.defineProperty(content!, "scrollHeight", { configurable: true, value: DOCUMENT_HEIGHT });
    Object.defineProperty(documentElement!, "clientWidth", { configurable: true, value: DOCUMENT_WIDTH });
    Object.defineProperty(minimap!, "setPointerCapture", { configurable: true, value: vi.fn() });
    Object.defineProperty(minimap!, "releasePointerCapture", { configurable: true, value: vi.fn() });

    for (const block of Array.from(document.querySelectorAll<HTMLElement>("[data-mm-block-index]"))) {
      const blockIndex = Number.parseInt(block.dataset["mmBlockIndex"] ?? "0", 10);
      const inMinimapClone = block.closest(".mm-minimap-content") !== null;
      Object.defineProperty(block, "offsetTop", {
        configurable: true,
        get: () => blockIndex * BLOCK_HEIGHT,
      });
      Object.defineProperty(block, "offsetHeight", {
        configurable: true,
        get: () => BLOCK_HEIGHT,
      });
      if (inMinimapClone) {
        // The DOM has no layout here, so offsetParent is null and
        // elementTopWithinContainer (topVisibleBlockIndex.ts:171) would bail before
        // reaching the container, leaving the clone-space layout EMPTY. That makes
        // docScrollTopForCloneY return null and silently drops the drag onto the
        // legacy fallback — the exact false-negative this suite exists to avoid.
        // Point offsetParent at the content container so the offsetTop above IS the
        // clone-space top.
        Object.defineProperty(block, "offsetParent", { configurable: true, get: () => content! });
      }
    }

    document.dispatchEvent(new Event("scroll"));
    flushQueuedRafs();

    return {
      minimap: minimap!,
      content: content!,
      viewport: viewport!,
      contentWrites: recordTransformWrites(content!),
      viewportWrites: recordTransformWrites(viewport!),
    };
  }

  type DragObservation = {
    contentTranslateYPerMove: number[];
    contentWritesPerMove: number[];
    viewportWritesPerMove: number[];
  };

  // Drives the gesture, sampling SYNCHRONOUSLY inside each pointermove dispatch —
  // deliberately before any rAF is flushed.
  //
  // That timing is the discriminator, not an implementation detail. The canonical
  // updateMinimapViewport writes the very same expression for the same scroll
  // position, so a value sampled after a frame boundary cannot tell the drag-time pin
  // from the scroll-driven update, and would stay green with the pin deleted. A write
  // observed before any frame runs can only have come from handleMinimapPointerMove.
  function dragThrough(fixture: MinimapFixture): DragObservation {
    const contentTranslateYPerMove: number[] = [];
    const contentWritesPerMove: number[] = [];
    const viewportWritesPerMove: number[] = [];

    fixture.minimap.dispatchEvent(pointerEvent("pointerdown", GRAB_CLIENT_Y));
    for (const clientY of DRAG_CLIENT_YS) {
      const contentBefore = fixture.contentWrites.length;
      const viewportBefore = fixture.viewportWrites.length;
      fixture.minimap.dispatchEvent(pointerEvent("pointermove", clientY));
      contentWritesPerMove.push(fixture.contentWrites.length - contentBefore);
      viewportWritesPerMove.push(fixture.viewportWrites.length - viewportBefore);
      contentTranslateYPerMove.push(readTranslateY(fixture.content.style.transform));
      flushQueuedRafs();
    }
    return { contentTranslateYPerMove, contentWritesPerMove, viewportWritesPerMove };
  }

  it("pins the minimap content once per panning pointermove, on the block-anchor path", async () => {
    const fixture = await prepareOverflowingMinimap();
    (window as unknown as DragPerfWindow).__mmMathObserverPerfEnabled = true;
    postedHostMessages.length = 0;
    fixture.contentWrites.length = 0;
    fixture.viewportWrites.length = 0;
    liveBlockRectReadCount = 0;

    const drag = dragThrough(fixture);

    // PATH PROOF, asserted before anything is claimed about the content. The legacy
    // fallback (renderer.ts:4457-4462) only calls window.scrollTo: it writes neither
    // transform and reads no live block rect. Both signals are therefore positive only
    // on the block-anchor branch, and without them the content assertions below could
    // pass vacuously on a fixture that never entered the code under test.
    expect(drag.viewportWritesPerMove).toEqual(DRAG_CLIENT_YS.map(() => 1));
    expect(liveBlockRectReadCount).toBeGreaterThanOrEqual(DRAG_CLIENT_YS.length);

    // 1. Exactly one content write DURING each pointermove dispatch. The count, not a
    // first-vs-last comparison, is what separates "repaints every frame" from "repaints
    // once"; and being synchronous is what keeps a fast flick free of a one-frame lag.
    expect(drag.contentWritesPerMove).toEqual(DRAG_CLIENT_YS.map(() => 1));

    // Dragging DOWN the minimap scrolls the document DOWN, so the projected content
    // pans UP: translateY strictly decreases and never leaves [-overflowHeight, 0].
    const perMove = drag.contentTranslateYPerMove;
    for (let index = 0; index < perMove.length; index++) {
      expect(perMove[index]).toBeLessThan(index === 0 ? 0 : perMove[index - 1]!);
      expect(perMove[index]).toBeGreaterThan(-OVERFLOW_HEIGHT);
    }

    // Absolute values, not just "it moved": each is what the canonical forward map
    // produces for the clone position this move actually asked for.
    for (let index = 0; index < perMove.length; index++) {
      const cloneY = (DRAG_CLIENT_YS[index]! - GRAB_CLIENT_Y) / THUMB_SLOPE;
      expect(perMove[index]).toBeCloseTo(-(cloneY / MAX_SCROLL) * OVERFLOW_HEIGHT, 6);
    }

    // Every write keeps the cached scale; a pin that dropped it would blow the
    // thumbnail up to full size for the duration of the gesture.
    for (const write of fixture.contentWrites) {
      expect(write).toContain(`scale(${SCALE})`);
    }

    // 3. The canonical path stayed suppressed for the whole gesture: the pin is an
    // optimistic overlay, not a reintroduction of the per-frame work 269cc51 removed.
    // This is the sibling suite's sentry (rendererMinimapDragSuppress.test.ts:245)
    // re-asserted on the path that sentry cannot reach.
    expect(perfMessages("mm-minimap-viewport-update")).toHaveLength(0);
  });

  it("releases without a snap: the last pinned content translateY survives the flush", async () => {
    const fixture = await prepareOverflowingMinimap();
    (window as unknown as DragPerfWindow).__mmMathObserverPerfEnabled = true;
    postedHostMessages.length = 0;
    fixture.contentWrites.length = 0;

    const drag = dragThrough(fixture);
    const lastPinned = drag.contentTranslateYPerMove[drag.contentTranslateYPerMove.length - 1]!;
    const writesDuringDrag = fixture.contentWrites.length;

    fixture.minimap.dispatchEvent(pointerEvent("pointerup", DRAG_CLIENT_YS[DRAG_CLIENT_YS.length - 1]!));
    flushQueuedRafs();

    // The release really did re-run the canonical update over this element — otherwise
    // "no snap" would only mean "nothing rewrote the value", which is equally true of a
    // fix that never ran. Asserted on the element's own write log rather than on a perf
    // mark, because the mark at renderer.ts:4162 is emitted even when
    // updateMinimapViewportCore early-returns without touching the DOM.
    expect(fixture.contentWrites).toHaveLength(writesDuringDrag + 1);
    expect(perfMessages("mm-minimap-viewport-update")).toHaveLength(1);

    const afterFlush = readTranslateY(fixture.content.style.transform);
    // Zero-snap is the property the whole design rests on: the drag pins from cached
    // constants, the flush recomputes from the block-anchor layout, and the two must
    // land on the same place or the thumbnail visibly jumps on every mouse release.
    //
    // Two assertions, two different contracts. The first is the product requirement —
    // no perceptible jump. The second pins the DESIGN claim that the flush writes the
    // same value "by construction": measured on this fixture the two paths agree to the
    // bit (delta exactly 0), despite computing it by different routes — the pin as
    // desiredThumbTop - cloneY*scale, the flush as -scrollProgress*overflowHeight. If a
    // change ever makes these differ by a sub-pixel epsilon the first assertion still
    // holds and only the second fires, which is the signal to re-derive the identity
    // deliberately rather than to widen a tolerance by reflex.
    expect(Math.abs(afterFlush - lastPinned)).toBeLessThan(0.5);
    expect(afterFlush).toBe(lastPinned);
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
