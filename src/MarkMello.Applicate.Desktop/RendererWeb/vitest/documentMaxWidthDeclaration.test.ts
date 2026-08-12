// WHERE --mm-document-max-width IS DECLARED, and what depends on that.
//
// The property is declared on the LIVE document root (`body > main.mm-document`),
// not on `document.documentElement`. It is an UNREGISTERED custom property, so a
// write on an element rewrites the inherited-variable map every descendant's
// ComputedStyle carries and rebuilds every one of them whether or not it reads the
// variable. On a heavy document the DOM is two same-sized halves — the live
// document and the minimap's 1:1 clone of it — so a write on the root dirtied
// both. Measured on the live application via CDP: 247,599 element recalcs in 3
// passes from the root against 123,793 in 1 pass from the live root, exactly 50.0%
// fewer, with the clone's computed max-width unchanged.
//
// WHY EVERY READER IS PINNED SEPARATELY. Each reader has a fallback chain —
// inline declaration, then `lastAppliedReadingPreferences.maxWidth`, then the
// `:root` default of 820px (renderer.css:171). A reader left pointing at
// documentElement therefore does NOT throw and does NOT read empty: it silently
// slides one rung down the chain and returns a plausible width. That is the worst
// available failure mode, because it presents as an unrelated layout bug. So every
// test below engineers the inline declaration, the tracked preference, and the
// 820px default to be THREE DISTINCT VALUES, and asserts both which one was read
// and which ones were not. A test that let two of them coincide could not tell a
// working reader from a mis-pointed one.
//
// AMBIENT INPUTS. requestAnimationFrame is fully synthetic — callbacks are queued
// into an array and drained explicitly, and the drain throws rather than looping if
// the queue fails to settle, so no assertion can straddle an unobserved frame
// boundary. No setTimeout is fired and no clock, locale, or random value is read.
// renderer.ts attaches document/window listeners at import time and never removes
// them, so every listener added from `beforeEach` onward is recorded and detached
// in `afterEach`; without that the previous test's module instance keeps answering
// this test's events.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { calculateWidthHandleLeft } from "../src/widthHandleLayout";

type HostBridge = (message: unknown) => void;

type RendererWindow = Window & {
  __mmRendererLoad: HostBridge;
  chrome?: { webview?: { postMessage: HostBridge } };
};

const MAX_WIDTH_PROPERTY = "--mm-document-max-width";

// The three values the fallback chain can produce, deliberately distinct.
//   SEEDED   — what the inline declaration on the live root holds.
//   TRACKED  — `lastAppliedReadingPreferences.maxWidth`, rung two.
//   ROOT_DEFAULT — renderer.css:171, rung three, and the value a fully unhooked
//                  reader lands on. Restated here rather than imported: this suite
//                  must go red if the stylesheet default and the code disagree.
const SEEDED_MAX_WIDTH = 993;
const TRACKED_MAX_WIDTH = 720;
const ROOT_DEFAULT_MAX_WIDTH = 820;

// happy-dom loads no stylesheet, so every readRootPixelVariable call resolves to
// its literal fallback. These are those fallbacks, restated from their call sites
// so a change to either side shows up here as a failure rather than as agreement.
const BASE_PADDING_X = 72;
const WIDTH_HANDLE_HIT_AREA = 24;
// `--mm-minimap-width` falls back to 0 in readConfiguredMinimapReservedWidth, so
// the reservation is 0 throughout this suite.
const MINIMAP_RESERVED_WIDTH = 0;

const VIEWPORT_WIDTH = 1600;
const VIEWPORT_HEIGHT = 600;

const BLOCK_COUNT = 5;
const BLOCK_HEIGHT = 900;
const DOCUMENT_HEIGHT = BLOCK_COUNT * BLOCK_HEIGHT; // 4500
const MINIMAP_WIDTH = 80;
const MINIMAP_HEIGHT = 300;
// The live root's own clientWidth. The DETAILED branch measures this instead of
// reading the declaration, which is why it is deliberately different from every
// value in the fallback chain: a detailed-branch assertion must not be able to pass
// by accidentally agreeing with a declaration it never read.
const SOURCE_CONTENT_WIDTH = 664;

const DOCUMENT_HTML = Array.from({ length: BLOCK_COUNT }, (_, index) =>
  `<p data-mm-block-index="${index}" data-mm-source-line="${index * 10 + 1}" `
  + `data-mm-source-end-line="${index * 10 + 9}">Block ${index}</p>`).join("\n");

// The policy-heavy minimap derives the column's content width from the CSS model
// instead of measuring the source element, so this is the arithmetic that carries
// the reader's answer out to an observable DOM write
// (`minimapContent.style.width`). Restated from calculateDocumentContentWidthFromCssModel.
function expectedPolicyHeavyContentWidth(maxWidth: number): number {
  const borderBoxWidth = Math.min(VIEWPORT_WIDTH, maxWidth + MINIMAP_RESERVED_WIDTH);
  return Math.max(1, borderBoxWidth - BASE_PADDING_X * 2 - MINIMAP_RESERVED_WIDTH);
}

// Same idea for the other CSS-model reader: its answer lands in
// `widthHandleRoot.style.left`. The pure function is imported rather than
// re-derived — this suite is about which width goes IN, not about the geometry.
function expectedPolicyHeavyHandleLeft(maxWidth: number): number {
  const borderBoxWidth = Math.min(
    Math.max(0, VIEWPORT_WIDTH),
    Math.max(0, maxWidth + MINIMAP_RESERVED_WIDTH),
  );
  return Math.round(calculateWidthHandleLeft({
    documentRight: (Math.max(0, VIEWPORT_WIDTH) + borderBoxWidth) / 2,
    documentPaddingRight: BASE_PADDING_X + MINIMAP_RESERVED_WIDTH,
    hitArea: WIDTH_HANDLE_HIT_AREA,
    minimapReservedWidth: MINIMAP_RESERVED_WIDTH,
    viewportWidth: VIEWPORT_WIDTH,
  }));
}

function makePreferences(overrides: Record<string, unknown> = {}) {
  return {
    type: "reading-preferences",
    fontFamily: "serif",
    fontSize: 16,
    lineHeight: 1.6,
    maxWidth: TRACKED_MAX_WIDTH,
    minimapMode: "off",
    viewerChromeEnabled: true,
    documentScrollEnabled: true,
    wheelProxyEnabled: false,
    widthResizerVisibility: "always",
    ...overrides,
  };
}

function pointerEvent(type: string, clientX: number): MouseEvent {
  const event = new MouseEvent(type, { bubbles: true, cancelable: true, button: 0, clientX });
  Object.defineProperty(event, "pointerId", { configurable: true, value: 1 });
  return event;
}

function rect(left: number, top: number, width: number, height: number): DOMRect {
  return {
    x: left, y: top, width, height,
    top, right: left + width, bottom: top + height, left,
    toJSON: () => ({}),
  } as DOMRect;
}

describe("--mm-document-max-width declaration site", () => {
  let rafCallbacks: FrameRequestCallback[];
  let postedHostMessages: unknown[];
  let detachGlobalListeners: Array<() => void>;

  beforeEach(async () => {
    vi.resetModules();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    // Mirrors the shipped shell (ApplicateHtmlDocumentTemplate.cs): `main.mm-document`
    // is a DIRECT child of body and is present before any message arrives, which is
    // what lets the declaration live on it from the very first preferences write.
    document.documentElement.innerHTML =
      `<head><title>MarkMello</title></head>`
      + `<body><main class="mm-document"></main></body>`;

    Object.defineProperty(document, "scrollingElement", {
      configurable: true,
      get: () => document.documentElement,
    });
    Object.defineProperty(document.documentElement, "scrollTop", {
      configurable: true, writable: true, value: 0,
    });
    Object.defineProperty(document.documentElement, "clientHeight", {
      configurable: true, value: VIEWPORT_HEIGHT,
    });
    Object.defineProperty(document.documentElement, "scrollHeight", {
      configurable: true, value: DOCUMENT_HEIGHT,
    });
    Object.defineProperty(window, "innerWidth", { configurable: true, value: VIEWPORT_WIDTH });
    Object.defineProperty(window, "innerHeight", { configurable: true, value: VIEWPORT_HEIGHT });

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

    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockImplementation(function (this: HTMLElement) {
      const element = this;
      if (element.classList.contains("mm-minimap")) return rect(0, 0, MINIMAP_WIDTH, MINIMAP_HEIGHT);
      if (element.classList.contains("mm-document")) {
        return rect(120, 0, TRACKED_MAX_WIDTH, DOCUMENT_HEIGHT);
      }
      return rect(0, 0, 0, 0);
    });

    postedHostMessages = [];
    const hostWindow = window as unknown as RendererWindow;
    hostWindow.chrome = { webview: { postMessage: message => postedHostMessages.push(message) } };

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
    const hostWindow = window as unknown as RendererWindow;
    hostWindow.__mmRendererLoad?.({ type: "clear-document" });
    for (const detach of detachGlobalListeners) detach();
    detachGlobalListeners = [];
    delete hostWindow.chrome;
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  function load(message: unknown): void {
    (window as unknown as RendererWindow).__mmRendererLoad(message);
  }

  function flushQueuedRafs(limit = 60): void {
    for (let frame = 0; frame < limit && rafCallbacks.length > 0; frame++) {
      rafCallbacks.shift()!(0);
    }
    if (rafCallbacks.length > 0) {
      throw new Error("requestAnimationFrame queue did not settle");
    }
  }

  function liveRoot(): HTMLElement {
    const element = document.querySelector<HTMLElement>("body > main.mm-document");
    if (!element) throw new Error("expected the live document root to be mounted");
    return element;
  }

  function declaredOnLiveRoot(): string {
    return liveRoot().style.getPropertyValue(MAX_WIDTH_PROPERTY);
  }

  function declaredOnDocumentElement(): string {
    return document.documentElement.style.getPropertyValue(MAX_WIDTH_PROPERTY);
  }

  function widthHandle(): HTMLElement {
    const handle = document.querySelector<HTMLElement>(".mm-width-handle");
    if (!handle) throw new Error("expected the width handle to be mounted");
    Object.defineProperty(handle, "setPointerCapture", { configurable: true, value: vi.fn() });
    Object.defineProperty(handle, "releasePointerCapture", { configurable: true, value: vi.fn() });
    return handle;
  }

  // Puts the inline declaration and the tracked preference at DIFFERENT values —
  // exactly the state a width drag leaves behind, since the drag writes the
  // declaration directly and `lastAppliedReadingPreferences` is not re-synced until
  // pointerup. Every reader assertion in this suite needs that divergence: with the
  // two equal, a reader pointed at documentElement returns the right number by
  // accident and the test proves nothing.
  function seedDivergentDeclaration(): void {
    liveRoot().style.setProperty(MAX_WIDTH_PROPERTY, `${SEEDED_MAX_WIDTH}px`);
  }

  // Mounts a minimap over the fixture document. `maxDetailedDocumentHeight` selects
  // the branch: below DOCUMENT_HEIGHT is policy-heavy (width derived from the CSS
  // model), above it is detailed (width measured from the source element). Both
  // build a clone.
  //
  // The message order is load-bearing and is the one rendererMinimapDragContentPin
  // established: policy, then the document, then two microtask turns so the load's
  // own continuations run, then the preferences as a `mode-settle-probe` — which
  // reaches the same publishReadingPreferences writer but also settles the layout,
  // so the width handle is not left hidden. The element metrics are stubbed only
  // AFTER the nodes exist.
  async function mountMinimap(maxDetailedDocumentHeight: number): Promise<{
    content: HTMLElement;
    clone: HTMLElement;
  }> {
    load({
      type: "minimap-policy",
      minimapPolicy: {
        minHostWidth: 500,
        minScrollableViewportRatio: 0.1,
        maxDetailedDocumentHeight,
      },
    });
    load({ type: "load-document", html: DOCUMENT_HTML, hasMermaid: false });
    await Promise.resolve();
    await Promise.resolve();
    flushQueuedRafs();
    load({ ...makePreferences({ minimapMode: "on" }), type: "mode-settle-probe" });
    flushQueuedRafs();

    const minimap = document.querySelector<HTMLElement>(".mm-minimap");
    const content = document.querySelector<HTMLElement>(".mm-minimap-content");
    expect(minimap, "the minimap must be mounted").not.toBeNull();
    expect(content, "the minimap content mount must exist").not.toBeNull();
    expect(minimap!.hidden, "a hidden minimap runs none of the code under test").toBe(false);

    Object.defineProperty(minimap!, "clientWidth", { configurable: true, value: MINIMAP_WIDTH });
    Object.defineProperty(minimap!, "clientHeight", { configurable: true, value: MINIMAP_HEIGHT });
    Object.defineProperty(content!, "scrollHeight", { configurable: true, value: DOCUMENT_HEIGHT });
    Object.defineProperty(liveRoot(), "clientWidth", { configurable: true, value: SOURCE_CONTENT_WIDTH });

    document.dispatchEvent(new Event("scroll"));
    flushQueuedRafs();

    const clone = document.querySelector<HTMLElement>(".mm-minimap-content main.mm-document");
    expect(clone, "the minimap must have built a clone").not.toBeNull();
    return { content: content!, clone: clone! };
  }

  // ---- the two writers -----------------------------------------------------

  it("the preferences echo declares the column width on the live document root, never on documentElement", () => {
    load(makePreferences({ maxWidth: 940 }));

    expect(declaredOnLiveRoot()).toBe("940px");
    expect(
      declaredOnDocumentElement(),
      "documentElement must carry no declaration at all — a stale one there would keep "
      + "re-dirtying the minimap clone on every write",
    ).toBe("");

    // Anti-vacuity, and a scope assertion in one. The same Phase-A block writes
    // font-size and line-height, and those stay on documentElement because their
    // consumers are not confined to the live root. If this were empty the test above
    // would be passing on a message that was never processed; if it had MOVED, this
    // change would have been wider than the one measured.
    expect(document.documentElement.style.getPropertyValue("--mm-document-font-size")).toBe("16px");
    expect(document.documentElement.style.getPropertyValue("--mm-document-line-height")).toBe("1.6");
  });

  it("the width-drag preview declares the column width on the live document root, never on documentElement", () => {
    load(makePreferences());
    flushQueuedRafs();

    const handle = widthHandle();
    handle.dispatchEvent(pointerEvent("pointerdown", 100));
    handle.dispatchEvent(pointerEvent("pointermove", 110));
    flushQueuedRafs();

    // The column is centre-aligned, so a 10px cursor delta grows the column by 20px.
    expect(declaredOnLiveRoot()).toBe(`${TRACKED_MAX_WIDTH + 20}px`);
    expect(
      declaredOnDocumentElement(),
      "the drag bypasses publishReadingPreferences entirely; if it still wrote the "
      + "root, every drag frame would re-dirty the clone and the relocation would be "
      + "half-done in the one path that writes most often",
    ).toBe("");
  });

  // ---- the readers ---------------------------------------------------------

  it("the pointerdown snapshot reads the live root's declaration, not documentElement and not the 820px default", () => {
    load(makePreferences());
    flushQueuedRafs();
    seedDivergentDeclaration();

    const handle = widthHandle();
    handle.dispatchEvent(pointerEvent("pointerdown", 100));
    handle.dispatchEvent(pointerEvent("pointermove", 110));
    flushQueuedRafs();

    expect(declaredOnLiveRoot()).toBe(`${SEEDED_MAX_WIDTH + 20}px`);
    // The two wrong answers, named. A reader pointed at documentElement reads empty
    // and slides to the tracked preference; one that lost the tracked preference too
    // slides to the stylesheet default. Both are plausible widths, which is why they
    // are asserted against explicitly rather than left to the equality above.
    expect(declaredOnLiveRoot()).not.toBe(`${TRACKED_MAX_WIDTH + 20}px`);
    expect(declaredOnLiveRoot()).not.toBe(`${ROOT_DEFAULT_MAX_WIDTH + 20}px`);
  });

  it("the pointerup sync reads the live root's declaration, so the next host echo is diffed against the truth", () => {
    load(makePreferences());
    flushQueuedRafs();
    seedDivergentDeclaration();

    const handle = widthHandle();
    handle.dispatchEvent(pointerEvent("pointerdown", 100));
    handle.dispatchEvent(pointerEvent("pointermove", 110));
    flushQueuedRafs();
    handle.dispatchEvent(pointerEvent("pointerup", 110));
    flushQueuedRafs();

    // The host now re-echoes the width it still believes is current. The sync on
    // pointerup exists precisely so this echo is seen as a CHANGE (tracked is the
    // dragged-to width, not the pre-drag one) and re-applied. A sync that read
    // documentElement finds nothing, leaves the tracked value at the pre-drag
    // TRACKED_MAX_WIDTH, sees "no change", and skips the write — leaving the column
    // at the dragged width while the host believes it is at its own. That is the
    // handle/document desync the sync was written to prevent.
    load(makePreferences({ maxWidth: TRACKED_MAX_WIDTH }));
    flushQueuedRafs();

    expect(declaredOnLiveRoot()).toBe(`${TRACKED_MAX_WIDTH}px`);
    expect(declaredOnLiveRoot()).not.toBe(`${SEEDED_MAX_WIDTH + 20}px`);
  });

  it("the drag-cancel sync reads the live root's declaration on the lost-capture path too", () => {
    load(makePreferences());
    flushQueuedRafs();
    seedDivergentDeclaration();

    const handle = widthHandle();
    handle.dispatchEvent(pointerEvent("pointerdown", 100));
    handle.dispatchEvent(pointerEvent("pointermove", 110));
    flushQueuedRafs();
    handle.dispatchEvent(new Event("lostpointercapture", { bubbles: true }));
    flushQueuedRafs();

    load(makePreferences({ maxWidth: TRACKED_MAX_WIDTH }));
    flushQueuedRafs();

    expect(declaredOnLiveRoot()).toBe(`${TRACKED_MAX_WIDTH}px`);
    expect(declaredOnLiveRoot()).not.toBe(`${SEEDED_MAX_WIDTH + 20}px`);
  });

  it("the policy-heavy minimap width resolves the column from the live root's declaration", async () => {
    // Below DOCUMENT_HEIGHT, so the minimap takes the policy-heavy branch — the one
    // that DERIVES its width from the CSS model instead of measuring the source
    // element, and therefore the only one that reads the declaration at all.
    const { content } = await mountMinimap(1000);
    seedDivergentDeclaration();
    document.dispatchEvent(new Event("scroll"));
    flushQueuedRafs();

    // The three arms must be distinct or the assertion below cannot discriminate.
    const fromDeclaration = expectedPolicyHeavyContentWidth(SEEDED_MAX_WIDTH);
    const fromTracked = expectedPolicyHeavyContentWidth(TRACKED_MAX_WIDTH);
    const fromRootDefault = expectedPolicyHeavyContentWidth(ROOT_DEFAULT_MAX_WIDTH);
    expect(new Set([fromDeclaration, fromTracked, fromRootDefault]).size).toBe(3);

    expect(content.style.width).toBe(`${fromDeclaration}px`);
    expect(content.style.width).not.toBe(`${fromTracked}px`);
    expect(content.style.width).not.toBe(`${fromRootDefault}px`);
  });

  it("the policy-heavy width-handle position resolves the column from the live root's declaration", async () => {
    await mountMinimap(1000);
    seedDivergentDeclaration();

    // A resize is the cheapest event that re-runs
    // updateWidthHandlePositionForCurrentLayout, which routes to the CSS-model
    // reader because the document is policy-heavy.
    window.dispatchEvent(new Event("resize"));
    flushQueuedRafs();

    const fromDeclaration = expectedPolicyHeavyHandleLeft(SEEDED_MAX_WIDTH);
    const fromTracked = expectedPolicyHeavyHandleLeft(TRACKED_MAX_WIDTH);
    const fromRootDefault = expectedPolicyHeavyHandleLeft(ROOT_DEFAULT_MAX_WIDTH);
    expect(new Set([fromDeclaration, fromTracked, fromRootDefault]).size).toBe(3);

    const handle = widthHandle();
    expect(handle.hidden, "a hidden handle never runs the reader; the test would be vacuous").toBe(false);
    expect(handle.style.left).toBe(`${fromDeclaration}px`);
    expect(handle.style.left).not.toBe(`${fromTracked}px`);
    expect(handle.style.left).not.toBe(`${fromRootDefault}px`);
  });

  // ---- the clone -----------------------------------------------------------

  it("cloneDocumentForMinimap pins the clone's max-width to none, beside the padding pins", async () => {
    // Above DOCUMENT_HEIGHT: the detailed branch. Both branches mount a clone; this
    // is the one whose width is measured from the source rather than derived.
    const { clone } = await mountMinimap(10000);

    // renderer.css:723-727 already DECLARES `.mm-minimap-content .mm-document {
    // max-width: none }`, and it loses: `body.mm-has-minimap .mm-document` is
    // specificity (0,2,1) against its (0,2,0) and neither carries !important, so the
    // clone was silently reinstated at the reading width plus the minimap
    // reservation. The inline pin is what actually holds it, which is why this
    // asserts the inline value and not a computed one.
    expect(clone.style.maxWidth).toBe("none");

    // The padding half of the same contract, asserted alongside it: these two pins
    // are one statement about the clone, and a change that keeps one and drops the
    // other has broken the statement.
    expect(clone.style.paddingLeft).toBe("0px");
    expect(clone.style.paddingRight).toBe("0px");
  });

  // ---- the caveat ----------------------------------------------------------

  // THE ASSUMPTION THIS FILE EXISTS TO PIN.
  //
  // Relocating the declaration to the live root means the minimap clone no longer
  // follows --mm-document-max-width: measured on the live application, the live
  // half moved to 1656.6px while the clone stayed at 1645.6px. That is invisible
  // TODAY for exactly one reason — the clone's wrap is governed by
  // `minimapContent.style.width`, which updateMinimapViewportCore writes on every
  // viewport update, and the clone's own max-width is pinned to `none` so nothing
  // else can bind it.
  //
  // Both halves are load-bearing and neither is self-announcing. If a code path
  // ever appears in which that width is not written, the clone silently stops
  // following the reading width and the minimap misrepresents the document's wrap —
  // a wrong picture, not a crash, on a surface nobody reads closely. These two tests
  // are what turn that into a red run instead.
  it("CAVEAT: on the policy-heavy branch the governing width TRACKS the column width", async () => {
    const { content, clone } = await mountMinimap(1000);

    const beforeSeed = Number.parseFloat(content.style.width);
    expect(beforeSeed).toBe(expectedPolicyHeavyContentWidth(TRACKED_MAX_WIDTH));

    seedDivergentDeclaration();
    document.dispatchEvent(new Event("scroll"));
    flushQueuedRafs();
    const afterSeed = Number.parseFloat(content.style.width);

    // "Written at all" is too weak — a width frozen at build time is also written,
    // and it is exactly the failure this caveat is about. The governor has to MOVE
    // with the column, so the assertion is that the same fixture produced two
    // different widths for two different column widths.
    expect(afterSeed).toBe(expectedPolicyHeavyContentWidth(SEEDED_MAX_WIDTH));
    expect(afterSeed).not.toBe(beforeSeed);
    expect(clone.style.maxWidth).toBe("none");
  });

  it("CAVEAT: on the detailed branch the governing width TRACKS the source's own width", async () => {
    const { content, clone } = await mountMinimap(10000);

    // Asserted on the OTHER branch deliberately: the two derive the width by
    // completely different routes — this one measures the live element, the sibling
    // above derives it from the CSS model — so a change that drops the write from
    // one of them leaves the other test green.
    expect(Number.parseFloat(content.style.width)).toBe(SOURCE_CONTENT_WIDTH);

    Object.defineProperty(liveRoot(), "clientWidth", { configurable: true, value: 900 });
    document.dispatchEvent(new Event("scroll"));
    flushQueuedRafs();

    expect(Number.parseFloat(content.style.width)).toBe(900);
    expect(clone.style.maxWidth).toBe("none");
  });
});
