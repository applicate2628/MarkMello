import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// Sibling rendererSameTaskPreferencesWidthHandle.test.ts pins this defect class
// for the WIDTH HANDLE and deliberately sets minimapMode "off" to "keep the
// minimap out of this test entirely". The minimap surface was therefore
// uncovered — and it is the one the operator sees move: body.mm-has-minimap
// changes .mm-document max-width AND padding-right by 168px
// (renderer.css:375-378 against --mm-minimap-width 136px + --mm-minimap-gap 16px
// twice, both at :189-190), measured as an 84px sideways jump of the text column
// at his window width.
//
// Mechanism, before the fix: hasReceivedHostPreferences AND every preference
// VALUE were published only from inside flushPendingReadingPreferences, which
// applyReadingPreferences deferred to a requestAnimationFrame. The load's chrome
// pass reads them SYNCHRONOUSLY in the same task (loadDocument.ts:171 ->
// ensureChromeNodes -> refreshMinimapContent -> shouldBuildDetailedMinimapContent
// -> "host-prefs-missing"). Two messages posted back-to-back have no frame
// between them, so the load acted on built-in defaults, the document was revealed
// at the no-minimap geometry, and the frame then turned the minimap on and moved
// the column.
//
// The assertion is on the SKIP REASON, not on the class. A first draft asserted
// the class and went red for the wrong reason — the policy message was never
// sent, so it died on "policy-missing" three guards earlier. The reason is posted
// as a perf-mark, so it is observable here and decidable after a fix.
//
// The last two cases are the only-forward half: publishing the arrival flag a
// frame earlier must not WIDEN the predicate. The defaults it replaces are
// minimapMode "off" (renderer.ts:126) and viewerChromeEnabled false (:224), so a
// fix that raised the flag alone would merely trade "host-prefs-missing" for
// "mode-off"/"chrome-off" — those two cases pin that the real host values, not
// the defaults, are what the load now reads.

type HostBridge = (message: unknown) => void;

const DOCUMENT_HTML = "<h1 id='first'>First</h1>" + "<p>same-task document</p>".repeat(80);

// Values mirror ApplicateDocumentMinimapBuildPolicy.cs:5-7 exactly.
function makePolicy() {
  return {
    type: "minimap-policy",
    minimapPolicy: {
      minHostWidth: 1100.0,
      minScrollableViewportRatio: 1.5,
      maxDetailedDocumentHeight: 240_000.0,
    },
  };
}

function makePreferences(overrides: Record<string, unknown> = {}) {
  return {
    type: "reading-preferences",
    fontFamily: "serif",
    fontSize: 16,
    lineHeight: 1.6,
    maxWidth: 720,
    // "on" is the operator's own setting.
    minimapMode: "on",
    viewerChromeEnabled: true,
    documentScrollEnabled: true,
    wheelProxyEnabled: false,
    widthResizerVisibility: "on-hover",
    ...overrides,
  };
}

function makeLoad(renderId: number) {
  return {
    type: "load-document",
    html: DOCUMENT_HTML,
    documentName: "first.md",
    theme: "light",
    hasMermaid: false,
    renderId,
  };
}

async function loadRendererWithMessages() {
  vi.resetModules();
  document.documentElement.innerHTML =
    `<head><title>MarkMello</title></head>`
    + `<body><main class="mm-document"></main></body>`;

  // A scrollable document: happy-dom reports 0 for every geometry, and
  // shouldBuildDetailedMinimapContent correctly denies a non-scrolling document
  // with "not-scrollable" — which would be another wrong-reason red.
  Object.defineProperty(document.documentElement, "clientHeight", { configurable: true, value: 900 });
  Object.defineProperty(document.documentElement, "scrollHeight", { configurable: true, value: 24000 });

  const messages: unknown[] = [];
  (window as unknown as { chrome: { webview: { postMessage: (m: unknown) => void } } }).chrome = {
    webview: { postMessage: (m: unknown) => messages.push(m) }
  };
  await import("../src/renderer");
  const load = (window as unknown as { __mmRendererLoad: HostBridge }).__mmRendererLoad;
  return { load, messages };
}

function skipReasons(messages: unknown[]): string[] {
  return messages.flatMap(message => {
    if (typeof message !== "object" || message === null) {
      return [];
    }
    const typed = message as { type?: unknown; name?: unknown; detail?: unknown };
    if (typed.type !== "perf-mark" || typed.name !== "mm-minimap-refresh-skipped") {
      return [];
    }
    try {
      const parsed = JSON.parse(String(typed.detail)) as { reason?: unknown };
      return [String(parsed.reason ?? "unknown")];
    } catch {
      return ["unparseable"];
    }
  });
}

function hasMark(messages: unknown[], name: string): boolean {
  return messages.some(message =>
    typeof message === "object" && message !== null
    && (message as { type?: unknown }).type === "perf-mark"
    && (message as { name?: unknown }).name === name);
}

function expectRefreshRan(messages: unknown[]): void {
  expect(
    hasMark(messages, "mm-minimap-refresh-start"),
    "the load must have run a minimap refresh for this assertion to mean anything"
  ).toBe(true);
}

async function letPipelineSettle(): Promise<void> {
  await new Promise(resolve => setTimeout(resolve, 700));
}

beforeEach(() => {
  delete (window as unknown as { chrome?: unknown }).chrome;
});

afterEach(() => {
  vi.useRealTimers();
  vi.restoreAllMocks();
  vi.unstubAllGlobals();
});

describe("reading preferences delivered in the same task as the load", () => {
  it("must not deny the minimap for preferences that have already arrived", async () => {
    const { load, messages } = await loadRendererWithMessages();

    load(makePolicy());
    // No await between these two — exactly what the host does, and the whole
    // point: applyReadingPreferences used to have only QUEUED its frame when the
    // load arrived.
    load(makePreferences());
    load(makeLoad(1));

    const reasons = skipReasons(messages);

    // Anti-vacuity: a refresh must actually have run, or an absent skip means
    // nothing at all.
    expectRefreshRan(messages);

    // Anti-vacuity: if it denied for any of the EARLIER guards, this test is red
    // for the wrong reason and proves nothing about the arrival flag.
    for (const wrong of ["no-source", "policy-missing", "chrome-off", "mode-off", "not-scrollable"]) {
      expect(reasons, `denied on "${wrong}" — wrong guard, the probe is mis-set-up`).not.toContain(wrong);
    }

    expect(
      reasons,
      "the preferences were sent BEFORE the load; the load must not act as though they had not arrived"
    ).not.toContain("host-prefs-missing");
  });

  it("publishes the preference VALUES in the arrival task, not only the flag", async () => {
    const { load } = await loadRendererWithMessages();

    load(makePolicy());
    load(makePreferences({ maxWidth: 813, fontSize: 21 }));

    // Read with no frame in between: this is the same instant the load-document
    // handler would run at. A fix that raised hasReceivedHostPreferences alone
    // would leave both of these empty, and the minimap build would then be
    // decided against the DEFAULT minimapMode/viewerChromeEnabled rather than
    // the host's.
    const root = document.documentElement;
    // The column width is declared on the LIVE DOCUMENT ROOT, not on the root
    // element — it is an unregistered custom property whose only consumer is that
    // element, and declaring it on documentElement rebuilt the ComputedStyle of the
    // minimap's whole 1:1 clone as well. See readDocumentMaxWidthDeclaration.
    // The other two below stay on documentElement; only this one moved.
    expect(
      document.querySelector<HTMLElement>("body > main.mm-document")
        ?.style.getPropertyValue("--mm-document-max-width"),
      "the host's column width must be applied in the task the message arrived in"
    ).toBe("813px");
    expect(
      root.style.getPropertyValue("--mm-document-font-size"),
      "the host's font size must be applied in the task the message arrived in"
    ).toBe("21px");
    expect(
      root.dataset.mmChrome,
      "viewer chrome must be published in the arrival task"
    ).toBe("on");
  });

  // Only-forward: an earlier arrival must not widen the predicate. The host
  // saying "minimap off" still denies, on the same-task ordering too.
  it("still denies with mode-off when the host turned the minimap off", async () => {
    const { load, messages } = await loadRendererWithMessages();

    load(makePolicy());
    load(makePreferences({ minimapMode: "off" }));
    load(makeLoad(1));

    expectRefreshRan(messages);
    expect(
      skipReasons(messages),
      "minimapMode off must still refuse the build regardless of message timing"
    ).toContain("mode-off");
  });

  // Only-forward: edit-preview (viewer chrome off) still denies.
  it("still denies with chrome-off when viewer chrome is off", async () => {
    const { load, messages } = await loadRendererWithMessages();

    load(makePolicy());
    load(makePreferences({ viewerChromeEnabled: false }));
    load(makeLoad(1));

    expectRefreshRan(messages);
    expect(
      skipReasons(messages),
      "viewer chrome off must still refuse the build regardless of message timing"
    ).toContain("chrome-off");
  });

  // Only-forward, and the one this fix could most plausibly have broken: the
  // first-preferences bootstrap is gated on a BEFORE-image of the arrival flag.
  // Raising the flag a frame early would have made that before-image read `true`
  // and silently deleted the bootstrap, so nothing would drive the initial render
  // pipeline when preferences arrive with no load owning it.
  it("still runs the first-preferences bootstrap when no load owns the pipeline", async () => {
    const { load, messages } = await loadRendererWithMessages();

    document.querySelector("main.mm-document")!.innerHTML = DOCUMENT_HTML;
    load(makePolicy());
    load(makePreferences());
    await letPipelineSettle();

    expect(
      hasMark(messages, "mm-initial-visible-ready"),
      "preferences arriving with no load must still bootstrap the initial render pipeline"
    ).toBe(true);
  });
});
