import { shouldPostMinimapState, type PostedMinimapState } from "./minimapState";
import {
  calculateMinimapDocumentWidth,
  calculateMinimapViewportLayout,
  type MinimapViewportLayout
} from "./minimapLayout";
import {
  getWidthResizerVisibilityClasses,
  normalizeWidthResizerVisibility,
  type WidthResizerVisibility
} from "./widthResizerVisibility";
import {
  isMermaidNodeNearViewport,
  mirrorMermaidSlot,
  renderMermaidNode,
  type MermaidApiLike
} from "./mermaidRender";
import {
  classifyMermaidSurface,
  partitionMermaidNodesBySurface,
  resolveLiveDocumentRoot,
  resolveMermaidMirrors,
  type MermaidSurfacePartition
} from "./mermaidSurface";
import { normalizeHljsLanguage } from "./hljsLanguage";
import { runInitialRenderPipeline, type MathReadinessController, type RendererTheme } from "./initialRenderPipeline";
import type {
  RendererMessage,
  HostMessage,
  MinimapMode,
  MinimapPolicy,
  FontFamilyMode,
  HeadingPayload,
  HeadingSegmentPayload,
} from "./ipcContract";
import { applyLoadDocument, clearDocumentState } from "./loadDocument";
import { renderMath as renderMathInit } from "./mathRenderInit";
import { isTerminalMathState } from "./mathRenderQueue";
import { schedulePhaseBGeometryRefresh } from "./schematicMinimap";
import { emitMark, installLongTaskObserver, recordScrollIpc, getReport, getFpsSampler } from "./performanceMarks";
import { createScrollCoalescer } from "./scrollCoalescer";
import { calculateWidthHandleLeft, clampWidthHandleLeft } from "./widthHandleLayout";
import { createFindBar, type FindBarController } from "./findBar";
import {
  findScrollTopForSourceLine,
  findSourceLineAtDocumentY,
  readSourceLineAnchors,
  shouldQueuePreviewSourceLinePost,
  type SourceLineAnchor
} from "./sourceLineSync";
import {
  extractMinimapSnapshot,
  restoreMinimapSnapshot,
  type CachedMinimapSnapshot
} from "./minimapCache";
import {
  blockDocumentTop,
  collectLiveDocumentBlockElements,
  LIVE_DOCUMENT_ROOT_SELECTOR,
  liveBlockSelectorForIndex,
  createBlockElementIndex,
  elementTopWithinContainer,
  findTopVisibleBlockIndexFromBlocks,
  getDocumentViewportTopCloneYFromIndex,
  type BlockElementIndex
} from "./topVisibleBlockIndex";
import {
  applyPrintFit,
  clearPrintFit,
  computeGlobalPrintScale,
  DEFAULT_PRINT_PAGE_CONTENT_WIDTH_PX,
  PRINT_DOC_SCALE_VAR
} from "./printFit";

type KatexApi = {
  render: (
    tex: string,
    element: Element,
    options: {
      throwOnError: boolean;
      displayMode: boolean;
      strict: "warn";
      trust: false;
    }
  ) => void;
};

type MermaidApi = MermaidApiLike & {
  initialize: (config: { startOnLoad: boolean; theme: string; securityLevel: string; maxTextSize: number }) => void;
};

type HljsApi = {
  highlightElement: (element: Element) => void;
  getLanguage: (name: string) => unknown;
};

type RendererWindow = Window & {
  katex?: KatexApi;
  mermaid?: MermaidApi;
  hljs?: HljsApi;
  chrome?: {
    webview?: {
      postMessage: (message: unknown) => void;
      addEventListener?: (type: "message", listener: (event: MessageEvent<unknown>) => void) => void;
    };
  };
  invokeCSharpAction?: (message: string) => void;
  __mmMathObserverPerfEnabled?: boolean;
  // PDF/print scale-to-fit host seam (see wirePrintScaleToFit). The host awaits
  // these via ExecuteScriptAsync around CoreWebView2.PrintToPdfAsync.
  __mmApplyPrintFit?: (pageContentWidthCssPx?: number) => void;
  __mmClearPrintFit?: () => void;
};

const hostWindow = window as RendererWindow;
const MINIMAP_CLASS = "mm-minimap";
const MINIMAP_VIEWPORT_CLASS = "mm-minimap-viewport";
const MINIMAP_VISIBLE_CLASS = "mm-has-minimap";
const MINIMAP_REFRESH_DEBOUNCE_MS = 100;
const WIDTH_HANDLE_CLASS = "mm-width-handle";
const WIDTH_HANDLE_DRAGGING_CLASS = "mm-dragging";
const WIDTH_RESIZER_ALWAYS_CLASS = "mm-width-resizer-always";
const MODE_REVEAL_EASING = "cubic-bezier(0.215, 0.61, 0.355, 1)";
const MODE_SETTLE_VIEWPORT_TOLERANCE = 2;
const MODE_SETTLE_VIEWPORT_MAX_FRAMES = 18;

let minimapMode: MinimapMode = "off";
let hasReceivedHostPreferences = false;
// Polish #5 — width-handle stays hidden until first layout settles (initial
// visible math reaches terminal state). Without this gate the handle reveals
// on innerHTML swap inside `ensureChromeNodes` (called from `loadDocument.ts`)
// BEFORE KaTeX initial-visible math finishes laying out, so its computed
// position is based on a pre-settle `.mm-document` bounding rect; once layout
// settles, a follow-up `updateWidthHandlePosition` call (from mode-toggle,
// scroll, or layout-ready) moves the handle to the correct x — user-visible
// as "ресайзер сначала появляется по центру, потом в нужное положение
// переходит". Gate flipped once in `controller.initialVisibleReady.then(...)`.
let hasInitialLayoutSettled = false;
let minimapViewportFrameRequested = false;
// Handle for the frame `queueMinimapViewportUpdate` requests, so the document
// lifecycle owner can actually cancel it — the bookkeeping flag alone cannot.
let minimapViewportFrameHandle: number | undefined;
let pendingMinimapViewportLayoutState: CachedLayoutState | null = null;
let minimapRefreshTimer: number | undefined;
let minimapContentRefreshTimer: number | undefined;
let minimapDeferredContentRefreshHandle: { kind: "idle" | "timeout"; id: number } | null = null;
let progressiveMinimapRefreshGeneration = 0;
let cachedGeometryRefreshTimer: number | undefined;
let mermaidCacheResumeTimer: number | undefined;
// Resize coalescing (2026-05-20). The window.addEventListener("resize", ...)
// handler at module-init bottom and the ResizeObserver watching `.mm-document`
// + `document.body` both want to refresh chrome positions (width handle) and
// queue a viewport-update. Without coalescing, a fast window-edge drag fires
// both paths several times per frame; updateWidthHandlePosition() reads
// getBoundingClientRect() (forces synchronous layout) on every call and the
// chrome (width handle + minimap thumb) snaps visibly on each pass. One rAF
// token serializes all reactive resize-time work to at most one pass per frame.
// Note: this only coalesces JS-side reactive work; CSS reflow itself remains
// browser-native (best-of-class). KaTeX is NOT re-triggered here — its layout
// is already settled and the responsive sizing flows through CSS max-width.
let resizeReactFrameRequested = false;
// Mode-toggle reveal gate (2026-05-20). Set to a one-shot resolver when the
// host's `mode-settle-probe` message lands; cleared after the renderer posts
// `mode-toggle-settled` back. At least two rAFs separate the probe from the
// response so CSS reflow on any new slot bounds has propagated and one paint
// has happened after minimap visibility settles.
let modeToggleProbeFrameRequested = false;
let modeToggleSettleSequence = 0;
let modeToggleProbeTransactionGeneration: number | undefined;
let modeRevealPrepared = false;
let modeRevealShield: HTMLElement | null = null;
let documentRevealShield: HTMLElement | null = null;
let minimapRoot: HTMLElement | null = null;
let minimapContent: HTMLElement | null = null;
let minimapViewport: HTMLElement | null = null;
let minimapCloneBlockElementIndex: BlockElementIndex = createBlockElementIndex([]);
let minimapCloneDirectBlockElements: readonly HTMLElement[] = [];
let minimapCloneGeometryGeneration = 0;
let minimapCloneSpaceLayout: {
  blocks: HTMLElement[];
  tops: number[];
  bottoms: number[];
  builtAtWidth: string;
  builtAtGeneration: number;
  forElements: readonly HTMLElement[];
} | null = null;
let minimapContentHeight: number | null = null;
let currentMinimapLayout: MinimapViewportLayout | null = null;
let minimapDragging = false;
let minimapDragStartClientY: number | null = null;
let minimapDragStartScrollTop = 0;
let minimapDragMode: "tentative" | "panning" = "tentative";
let minimapDragSuppressedScrollFrames = 0;
let minimapDragFinalFlushPending = false;
// Minimap-local offset between the grab point and the viewport-indicator top at
// pointer-down, so the block-anchor drag keeps the grabbed point under the cursor.
let minimapDragGrabOffset = 0;
const MINIMAP_DRAG_THRESHOLD_PX = 4;
let minimapSourceReady = false;
type MermaidLifecycleState =
  | { owner: "normal"; identity: number }
  | { owner: "barrier"; identity: number }
  | { owner: "terminal"; identity: number; mermaidErrorCount: number };

let documentIdentity = 0;
let mermaidLifecycleState: MermaidLifecycleState = { owner: "normal", identity: documentIdentity };
const activeMermaidRenderCalls = new Set<Promise<void>>();
let mermaidRenderGeneration = 0;
let mermaidLazyObserver: IntersectionObserver | null = null;
let mermaidLazyRenderQueue: Promise<void> = Promise.resolve();
let themeMermaidRefreshGeneration = 0;
let themeMermaidRefreshTimer: number | undefined;
let themeAppliedAckGeneration = 0;
let initialRenderPipelineGeneration = 0;
let initialRenderPipelineCompleted = false;
let firstPrefsBootstrapSuppressedByLoadGeneration: number | null = null;
let postReadyEnhancementsCompleted = false;
let currentController: MathReadinessController | null = null;
const MERMAID_EAGER_VIEWPORT_MARGIN_PX = 700;
const MERMAID_LAZY_ROOT_MARGIN_PX = 1400;
const THEME_MERMAID_REFRESH_DELAY_MS = 160;
const THEME_APPLIED_ACK_FALLBACK_MS = 120;
const POST_LAYOUT_READY_EDIT_PREVIEW_DELAY_MS = 120;
let widthResizerVisibility: WidthResizerVisibility = "on-hover";
let viewerChromeEnabled = false;
let documentScrollEnabled = true;
let wheelProxyEnabled = false;
// Find-in-document (Ctrl+F) — lazily created on first user trigger
// (open keystroke). Module-scoped so `resetModuleGlobalsForLoadDocument`
// can call close() on doc-swap and `wireFindBar` can install the
// keystroke listener that toggles it.
let findBarController: FindBarController | null = null;
let widthHandleRoot: HTMLElement | null = null;
let widthHandleDragging = false;
let widthHandleStartClientX = 0;
let widthHandleStartMaxWidth = 0;
let pendingWidthDragDeltaX = 0;
let widthHandleDragStartLeft = 0;
let widthHandleDragHitArea = 24;
let widthHandleDragMinimapReservedWidth = 0;
let widthDragFrameRequested = false;
let widthDragApplyFrameRequested = false;
let widthDragPerfStartTime: number | undefined;
let widthDragPerfMoveEvents = 0;
let widthDragPerfMovePosts = 0;
let widthDragPerfApplyFrames = 0;
let widthDragPerfMaxApplyMs = 0;
let widthDragPerfStartMaxWidth = 0;
let widthDragPerfLastMaxWidth = 0;
let layoutReadyGeneration = 0;
// "Is the document this work was scheduled for still the document on screen?" — the ONLY
// question this counter answers, and the reason it is not layoutReadyGeneration.
//
// layoutReadyGeneration is bumped from two places with two different meanings: the document
// lifecycle owner (resetModuleGlobalsForLoadDocument) AND every scheduleLayoutReady. Read as
// a supersession token it therefore reports a false positive on the load's own layout-ready
// — the code already documents that failure twice, in renderMath's Phase B staleness guard
// ("dead on every initial render") and in postCachedHeadings (runtime: queued
// gen 9 → fired at gen 10 → aborted). Both fixes moved OFF the counter rather than
// re-deriving from it. Anchored on the owning function alone: the line numbers that used to
// stand here had drifted by 2026-08-21, because anchors in this file drift.
//
// Sole writer: resetModuleGlobalsForLoadDocument, which loadDocument.ts routes every
// load-document, load-cached-document and clear-document through — the same routing
// cancelDeferredMinimapViewportWork's own comment states. So every
// bump is a document swap and no swap is missed — the two properties a supersession guard
// needs and the two layoutReadyGeneration does not have. No existing counter already had
// them: initialRenderPipelineGeneration and progressiveMinimapRefreshGeneration are each
// bumped by their own pipeline as well as by the owner, which is the same conflation.
let documentLoadGeneration = 0;
let layoutReadyTimer: number | undefined;
let postLayoutReadyWorkQueue: Array<{ generation: number; work: () => void }> = [];
let lastPostedMinimapState: PostedMinimapState = { hasPosted: false, visible: false, reservedWidth: 0 };
// F-07 fix: the host (ApplicateWebMarkdownDocumentView.SendMinimapPolicy)
// always pushes the canonical ApplicateDocumentMinimapBuildPolicy values
// before any user document loads (SendMinimapPolicy is invoked alongside
// SendReadingPreferences in the document-ready / shell-ready paths).
// minimapPolicy stays null until that message lands; shouldShowMinimap
// gates on this so the renderer cannot make a minimap decision against
// stale literals that drifted from C#.
let minimapPolicy: MinimapPolicy | null = null;
let sourceLineAnchors: SourceLineAnchor[] = [];
// Last PROGRAMMATIC line target (host scroll-to-source-line). Re-asserted after
// every layout-invalidating pass (math/fonts/resize/final append) so the target
// line stays at the anchor as geometry inflates; cleared on real user scroll.
let pendingSourceLineTarget: number | null = null;
let previewSourceLineFrameRequested = false;
let suppressPreviewSourceLineEmit = false;
let suppressPreviewSourceLineSequence = 0;
let lastPostedPreviewSourceLine: number | null = null;
let liveDocumentBlockElements: HTMLElement[] = [];
let liveDocumentBlockElementIndex: BlockElementIndex = createBlockElementIndex([]);
let liveDocumentBlockElementsStale = true;
// Memory budget for the processed-document cache, in `weight` units
// (elementCount, doubled when the entry also carries a minimap snapshot).
//
// Sized from a measured 7-document session on real documents, which recorded 28
// stores, 16 misses and ZERO hits against the count cap of 4 this replaces:
// seven documents against a capacity of four means every revisit pays a full
// rebuild (~1354 ms on a matched MISS/HIT pair).
//
// SOURCE — named because an adversarial review attached these figures to the
// wrong session and reported them as false. Every number below comes from
// `.scratch/2026-08-01-cache-weight/app-20260801-141441.err.log`, captured while
// the OLD count cap of 4 was still live, so its `weight` fields are diagnostic
// only. Do NOT read them against `.scratch/tabswitch-diag/app-20260727-164417.err.log`,
// which backs a DIFFERENT claim (the 3-misses-of-7-revisits rate) and records
// 26/6/8 for its own, later session.
//   - the whole session weighs 489 548 — the SUM of the seven DISTINCT documents'
//     weights on the minimap host (242 538 + 185 160 + 32 010 + 17 322 + 10 908 +
//     1 268 + 342), not any single `totalWeight` line. No line carries it: under a
//     cap of 4 the seven never coexisted, so the peak observed `totalWeight` is
//     only 455 928. So 500 000 holds all of it at once and revisit misses go to
//     zero;
//   - it stays under the ceiling rule `<= 4 x heaviest document`
//     (4 x 242 538 = 970 152). The cap it replaces already admitted four entries
//     of UNBOUNDED size, so a budget at roughly half that ceiling cannot regress
//     memory against what ships today.
// PER-HOST. Measurement showed strict alternation across all 28 stores: only the
// minimap host doubles (weight = elementCount x 2), the second host x 1. The same
// number therefore buys half as many documents on the minimap host, and is sized
// for that host.
//
// RAISED 500_000 -> 970_000 on 2026-08-08, on the operator's decision, from a
// measurement rather than from the reasoning above. What forced the measurement
// was his question about that reasoning: "что за документированное правило
// максимума? чьё оно?" -- and the honest answer is that the `<= 4 x heaviest`
// ceiling cited above is a SELF-AUTHORED DERIVATION in this same comment, not a
// rule from anywhere. Neither 500_000 nor 970_000 is justified as a NUMBER. What
// is now established is what each COSTS.
//
// Measured on his own 14-document session, whole process tree, after resident
// memory reached its plateau (it falls ~1 GB during the first ~20 s of idle, so
// an earlier pass that sampled at 8 s produced a spread that was entirely an
// artefact of WHEN it looked):
//
//   budget      evictions/run   hits/run   resident
//   1 (off)          26             0       1 235 MB
//   500_000          12             3       1 430 MB
//   700_000           4            10       1 527 MB
//   970_000           0            14       1 592 MB
//
// So the raise costs ~150-250 MB (paired differences +162/+116/+213, sign agreed
// 3 of 3) and buys the whole session resident. The curve is NOT flat -- it is
// gentle and monotonic at roughly 0.5 KB per weight unit, i.e. ~1 KB per
// retained DOM element -- so this is a real price, knowingly paid.
//
// 700_000 was measured and REJECTED: it still evicted on every run. His session
// weighs 660 856-774 304 (median 692 590 over 20 runs) and that figure MOVES BY
// OVER 100 000 BETWEEN RUNS, because an entry's weight depends on how much had
// rendered at the moment the tab was switched away. Session weight is therefore
// not a stable property of the documents, and a budget sized to its median does
// not hold it.
//
// UNRESOLVED, deliberately: behaviour under memory pressure is unmeasured -- the
// machine had ~48 GB free throughout. Bytes-per-weight is a loose relation
// (R^2 0.64-0.70), not a constant, because weight counts elements while bytes
// depend on element type.
const PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET = 970_000;
// The budget alone cannot bound entry COUNT. The cache key embeds the theme
// (createProcessedDocumentCacheKey), so every theme switch orphans a whole
// generation of entries; cheap ones would accumulate under budget forever in an
// app-lifetime host. The two caps bound different failure modes and neither
// replaces the other.
//
// So this one counts ONLY the entries that failure mode produces: entries the
// generation now on screen can never reach. It is not a cache capacity.
//
// It used to count every entry, and that is the defect this constant now
// exists to avoid. MEASURED 2026-08-05 on a live Release build, both
// repetitions agreeing exactly: the operator's session holds 14 documents in a
// SINGLE theme, so there were no orphans at all — yet the ceiling produced 0
// hits, 28 misses and 29 evictions, while `overBudget` was false on all 82
// stores at a peak weight of 470 316 against the 500 000 above. It was evicting
// working documents to bound a failure mode that was not occurring, and it
// pre-empted the one cap that IS the memory guarantee. Raising the number
// instead would have re-opened the accumulation the cap was written to prevent,
// and would have left the same arbitrary ceiling waiting one session size
// further out.
//
// 12 is carried over unchanged from that whole-cache cap. Applied to orphans
// alone it can only be MORE permissive than what shipped, on both axes: the
// orphan set gets a full 12 that it previously shared with live documents, and
// live documents are bounded by weight rather than by count.
const PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES = 12;
type ProcessedDocumentCacheEntry = {
  fragment: DocumentFragment;
  // Top-level children of main.mm-document only. A live diagnostic contract:
  // the open tab-switch filing's measurements are counted against this exact
  // meaning, so it stays `nodes.length` and nothing else.
  nodeCount: number;
  // Whole-subtree element count of the preserved fragment. `nodeCount` scores a
  // one-table document as 1 against unbounded real size, so it cannot size a
  // memory budget; this can.
  elementCount: number;
  // elementCount x 2 when the entry also carries a minimap snapshot. This is the
  // unit both cache caps are denominated in, and what
  // evictProcessedDocumentCacheEntries sums and decrements.
  weight: number;
  layoutState: CachedLayoutState;
  headings: HeadingPayload[];
  minimapSnapshot: CachedMinimapSnapshot | null;
};

function cloneHeadingPayload(heading: HeadingPayload): HeadingPayload {
  return {
    ...heading,
    segments: heading.segments.map(segment => ({ ...segment })),
  };
}

type CachedLayoutState = {
  scrollTop: number;
  scrollHeight: number;
  clientHeight: number;
  topBlockIndex: number | null;
  topBlockOffsetPx: number | null;
};

const processedDocumentCache = new Map<string, ProcessedDocumentCacheEntry>();
let currentDocumentCacheKey: string | null = null;
let currentDocumentRenderId: number | null = null;
let restoredCachedLayoutState: CachedLayoutState | null = null;
let restoredCachedHeadings: HeadingPayload[] | null = null;
let restoredCachedMinimapSnapshot: CachedMinimapSnapshot | null = null;
let lastExtractedHeadings: HeadingPayload[] = [];
let lastKnownLayoutState: CachedLayoutState = {
  scrollTop: 0,
  scrollHeight: 0,
  clientHeight: 0,
  topBlockIndex: null,
  topBlockOffsetPx: null,
};

function hashDocumentHtml(html: string): string {
  let hash = 2166136261;
  for (let index = 0; index < html.length; index++) {
    hash ^= html.charCodeAt(index);
    hash = Math.imul(hash, 16777619);
  }
  return (hash >>> 0).toString(16).padStart(8, "0");
}

function createProcessedDocumentCacheKey(html: string, theme: RendererTheme): string {
  return `${theme}|${html.length}|${hashDocumentHtml(html)}`;
}

// Reads the generation back out of a key, and lives next to the constructor
// above because the two are one contract.
//
// PRODUCTION KEYS ARE NOT BUILT HERE. The host builds them —
// `ApplicateRendererDocumentCacheKeys.Create` (:11) shapes
// `{theme}|{identityHash}|{htmlLength}|{bodyHash}` and
// ApplicateWebMarkdownDocumentView sends it as `load-document.cacheKey`; the
// renderer's own three-segment key above is only the fallback for a load that
// arrived without one. Both put the theme first, `|`-delimited, and both draw it
// from the same three tokens (ApplicateWebMarkdownDocumentView.GetThemeName
// returns exactly "dark" | "classic-white" | "light"), so the first segment is
// the generation under either producer.
//
// A key in neither shape yields "" and therefore reads as unreachable. That
// direction is deliberate: if the layout ever drifts on either side of the
// boundary, the ceiling degrades to the whole-cache cap that shipped before
// rather than silently switching itself off. `staleEntries` on
// mm-document-cache-store is what makes the drift visible — staleEntries equal
// to entries with no theme switch in the session is the tell.
function readProcessedDocumentCacheKeyTheme(cacheKey: string): string {
  const separatorIndex = cacheKey.indexOf("|");
  return separatorIndex > 0 ? cacheKey.slice(0, separatorIndex) : "";
}

function getCachedProcessedDocumentFragment(cacheKey: string): DocumentFragment | undefined {
  const cached = processedDocumentCache.get(cacheKey);
  if (cached === undefined) {
    return undefined;
  }

  processedDocumentCache.delete(cacheKey);
  restoredCachedLayoutState = { ...cached.layoutState };
  restoredCachedHeadings = cached.headings.map(cloneHeadingPayload);
  restoredCachedMinimapSnapshot = cached.minimapSnapshot;
  return cached.fragment;
}

function setCurrentProcessedDocumentCacheKey(cacheKey: string | null): void {
  currentDocumentCacheKey = cacheKey;
}

// `pinnedIncomingKey` is the cache key of the document the caller is switching
// TO, and is never evicted by the pass below. See
// evictProcessedDocumentCacheEntries for why the owner is told rather than the
// caller reordered.
function preserveCurrentProcessedDocument(pinnedIncomingKey?: string | null): void {
  if (!currentDocumentCacheKey || !initialRenderPipelineCompleted || !postReadyEnhancementsCompleted) {
    return;
  }

  const cacheKey = currentDocumentCacheKey;
  const main = document.querySelector<HTMLElement>("main.mm-document");
  if (!main || main.childNodes.length === 0) {
    return;
  }

  const fragment = document.createDocumentFragment();
  const nodes = Array.from(main.childNodes);
  fragment.append(...nodes);
  // Cache-weight measurement. The eviction pass below is denominated in it, so
  // this walk is load-bearing rather than diagnostic.
  //
  // The walk runs here, on the now-DETACHED fragment, with a universal
  // selector: pure tree traversal that forces neither layout nor style
  // resolution. One walk only — `weight` is derived from its result further
  // down, once the minimap snapshot exists.
  //
  // Timed because the walk lands on the very switch-away path this work exists
  // to shorten, and the design left its CPU cost explicitly unmeasured. This is
  // a measurement, not a schedule: nothing defers a decision on it.
  const elementWalkStartMs = performance.now();
  const elementCount = fragment.querySelectorAll("*").length;
  const elementWalkMs = performance.now() - elementWalkStartMs;
  // Warm-up sets content-visibility:visible on blocks; do NOT persist that into
  // the processed-document cache. A cache-hit restore re-inserts the cached
  // nodes and a tab-switch back would then force a full-document synchronous
  // layout with every block realized. The restored document re-warms through
  // the normal post-ready path instead.
  for (const node of nodes) {
    if (node instanceof Element) {
      node.classList.remove("mm-warmed");
    }
  }
  // EMPTIES the live minimap mount — same contract as the `main.mm-document` move
  // above, and safe for the same reason: every path past this point rewrites the mount
  // wholesale before anything reads it (see extractMinimapSnapshot's own note).
  const minimapSnapshot = extractMinimapSnapshot({
    ownerDocument: document,
    minimapContent,
    minimapViewport,
    documentHeight: minimapDocumentHeight,
    lastPostedState: lastPostedMinimapState,
  });
  // An entry that also carries a minimap snapshot holds a second complete
  // structural duplicate of the same tree: `cloneDocumentForMinimap` deep-copies
  // `.mm-document`, `sanitizeMinimapCloneTree` only edits attributes and never
  // removes nodes, and `extractMinimapSnapshot` (minimapCache.ts) moves that
  // clone into the snapshot fragment. Extraction changed who OWNS that tree, not
  // how many trees this entry retains — it still holds the document fragment AND
  // the minimap clone. So the snapshot still doubles the entry's real cost.
  const weight = elementCount * (minimapSnapshot ? 2 : 1);
  processedDocumentCache.delete(cacheKey);
  processedDocumentCache.set(cacheKey, {
    fragment,
    nodeCount: nodes.length,
    elementCount,
    weight,
    layoutState: { ...lastKnownLayoutState },
    headings: lastExtractedHeadings.map(cloneHeadingPayload),
    minimapSnapshot,
  });
  // Synchronous at the store site. `totalWeight` comes back describing the cache
  // that is actually live, so nothing here re-sums it.
  //
  // The generation handed over is the theme ON SCREEN, read at this instant.
  // applyLoadDocument calls this BEFORE it applies the incoming theme
  // (loadDocument.ts:82, then :85-87), so on the one load that changes theme the
  // outgoing generation is still classified as reachable and only becomes
  // orphaned at the NEXT store. That one-store lag is deliberate: at this
  // instant the page really is still that theme, and the incoming key is pinned
  // below regardless of how it classifies.
  const { totalWeight, evicted, overBudget, staleEntries } = evictProcessedDocumentCacheEntries(
    processedDocumentCache,
    cacheKey,
    pinnedIncomingKey,
    getCurrentTheme());
  currentDocumentCacheKey = null;
  // Additive: `entries` and `nodeCount` keep their existing meaning because the
  // open filing's measurements are read against them. `evicted` and `overBudget`
  // are new — `overBudget` is how a knowingly-exceeded budget (a single document
  // heavier than the whole budget) is disclosed rather than hidden.
  // `staleEntries` is how many of `entries` the theme on screen cannot reach: it
  // is the only cap the ceiling now applies to, so without it an eviction driven
  // by that ceiling is indistinguishable from one driven by weight, and a broken
  // key classification is indistinguishable from a genuine theme switch.
  postPerfMark("mm-document-cache-store", {
    entries: processedDocumentCache.size,
    nodeCount: nodes.length,
    elementCount,
    weight,
    totalWeight,
    elementWalkMs,
    evicted,
    overBudget,
    staleEntries,
  });
}

// The eviction rule, and the single owner of both caps. Called synchronously at
// the store site: NO TIMERS, nothing here defers a decision.
//
// Two keys are non-evictable. `justStoredKey` is the entry the caller has just
// stored — evicting it would make the store a no-op. `pinnedIncomingKey` is the
// key the caller is about to fetch: applyLoadDocument preserves BEFORE it looks
// the incoming key up (loadDocument.ts), so without the pin a budget-driven pass
// can delete the very entry the next line asks for. The owner is TOLD what it
// may not evict rather than depending on call order in another module.
//
// The one sum of `weight` in this whole path happens here and is then maintained
// by decrement, so the returned total always describes the cache that is
// actually live once eviction has finished. `staleEntries` is counted and
// maintained the same way, against `currentTheme` — the generation the page is
// displaying, which is what decides whether an entry can ever be asked for
// again.
//
// The two caps evict from DIFFERENT sets, and that is the whole point:
//   - the weight budget is the memory guarantee and may reach any entry;
//   - the stale ceiling may reach only entries the current generation cannot,
//     because bounding orphans is the only thing it was ever written to do.
// An orphan is spent before a live document under either condition: until the
// theme changes back it is worth nothing, whereas every hit in this generation
// must come from a live entry.
function evictProcessedDocumentCacheEntries<TEntry extends { weight: number }>(
  cache: Map<string, TEntry>,
  justStoredKey: string,
  pinnedIncomingKey: string | null | undefined,
  currentTheme: string,
): { totalWeight: number; evicted: number; overBudget: boolean; staleEntries: number } {
  let totalWeight = 0;
  let staleEntries = 0;
  for (const [key, entry] of cache) {
    totalWeight += entry.weight;
    if (readProcessedDocumentCacheKeyTheme(key) !== currentTheme) {
      staleEntries++;
    }
  }

  let evicted = 0;
  for (;;) {
    const overBudgetNow = totalWeight > PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET;
    const overStaleCeilingNow = staleEntries > PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES;
    if (!overBudgetNow && !overStaleCeilingNow) {
      break;
    }

    let victimKey: string | undefined;
    let victimWeight = 0;
    let victimIsStale = false;
    // Map iterates in insertion order and every store re-inserts its key, so
    // the first admissible entry is the least recently stored.
    //
    // Pass 1 — the least recently stored ORPHAN. Preferred under either
    // condition, and the only thing that can satisfy the stale ceiling: evicting
    // a live entry would not lower `staleEntries`, so letting the ceiling reach
    // one would both miss its target and never terminate.
    for (const [key, entry] of cache) {
      if (key === justStoredKey || key === pinnedIncomingKey) {
        continue;
      }

      if (readProcessedDocumentCacheKeyTheme(key) === currentTheme) {
        continue;
      }

      victimKey = key;
      victimWeight = entry.weight;
      victimIsStale = true;
      break;
    }

    // Pass 2 — only the weight budget may reach a live entry, and only once
    // there is no orphan left to spend instead. This is the answer to "every
    // entry belongs to the current theme and the count is over the ceiling": the
    // ceiling does not apply, the budget alone decides, and if the budget is
    // satisfied nothing is evicted at all.
    if (victimKey === undefined && overBudgetNow) {
      for (const [key, entry] of cache) {
        if (key === justStoredKey || key === pinnedIncomingKey) {
          continue;
        }

        victimKey = key;
        victimWeight = entry.weight;
        break;
      }
    }

    // Termination guard: nothing left that may be evicted. A single document
    // heavier than the whole budget lands here and is KEPT, knowingly over
    // budget. Refusing to store it would make heavy documents permanently
    // uncacheable — strictly worse than the count cap this replaces, which
    // always admitted at least one entry regardless of its size. An orphan
    // ceiling that only the pinned and just-stored entries exceed lands here
    // too, for the same reason.
    if (victimKey === undefined) {
      break;
    }

    cache.delete(victimKey);
    totalWeight -= victimWeight;
    if (victimIsStale) {
      staleEntries--;
    }
    evicted++;
  }

  return {
    totalWeight,
    evicted,
    overBudget: totalWeight > PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET,
    staleEntries,
  };
}

function applyViewerChromeState(): void {
  document.documentElement.dataset.mmChrome = viewerChromeEnabled ? "on" : "off";
}

function applyDocumentScrollState(): void {
  document.documentElement.dataset.mmDocumentScroll = documentScrollEnabled ? "on" : "off";
  if (!documentScrollEnabled) {
    // When the host owns scroll (viewer mode forwarding wheel to the outer
    // Avalonia ScrollViewer), force the document to position 0 so the host
    // and renderer agree on the starting offset.
    window.scrollTo({ left: 0, top: 0, behavior: "instant" as ScrollBehavior });
  }
}

function clampModeRevealDuration(durationMs: unknown): number {
  return typeof durationMs === "number" && Number.isFinite(durationMs)
    ? Math.max(0, Math.min(600, Math.round(durationMs)))
    : 0;
}

function getModeRevealTarget(): HTMLElement | null {
  return document.querySelector<HTMLElement>("main.mm-document");
}

function getRevealShieldBackground(theme: RendererTheme = getCurrentTheme()): string {
  const bodyBackground = window.getComputedStyle(document.body).backgroundColor;
  if (bodyBackground && bodyBackground !== "rgba(0, 0, 0, 0)" && bodyBackground !== "transparent") {
    return bodyBackground;
  }

  return theme === "dark" ? "#11100d" : "#ffffff";
}

function getModeRevealShieldBackground(): string {
  return getRevealShieldBackground();
}

function getThemeRevealShieldBackground(theme: RendererTheme): string {
  if (theme === "dark") {
    return "#11100d";
  }
  if (theme === "classic-white") {
    return "#ffffff";
  }
  return "#fcfaf6";
}

function ensureModeRevealShield(): HTMLElement {
  if (modeRevealShield && modeRevealShield.isConnected) {
    return modeRevealShield;
  }

  modeRevealShield = document.createElement("div");
  modeRevealShield.className = "mm-mode-reveal-shield";
  modeRevealShield.setAttribute("aria-hidden", "true");
  modeRevealShield.style.position = "fixed";
  modeRevealShield.style.inset = "0";
  modeRevealShield.style.zIndex = "2147483647";
  modeRevealShield.style.pointerEvents = "none";
  document.body.append(modeRevealShield);
  postPerfMark("mm-mode-reveal-shield-created", {
    viewportWidth: window.innerWidth,
    viewportHeight: window.innerHeight,
  });
  return modeRevealShield;
}

function clearModeRevealShield(): void {
  if (modeRevealShield) {
    postPerfMark("mm-mode-reveal-shield-cleared", {
      connected: modeRevealShield.isConnected,
      opacity: modeRevealShield.style.opacity,
    });
  }

  modeRevealShield?.remove();
  modeRevealShield = null;
}

function ensureDocumentRevealShield(): HTMLElement {
  if (documentRevealShield && documentRevealShield.isConnected) {
    return documentRevealShield;
  }

  documentRevealShield = document.createElement("div");
  documentRevealShield.className = "mm-document-reveal-shield";
  documentRevealShield.setAttribute("aria-hidden", "true");
  documentRevealShield.style.position = "fixed";
  documentRevealShield.style.inset = "0";
  documentRevealShield.style.zIndex = "2147483646";
  documentRevealShield.style.pointerEvents = "none";
  document.body.append(documentRevealShield);
  postPerfMark("mm-document-reveal-shield-created", {
    viewportWidth: window.innerWidth,
    viewportHeight: window.innerHeight,
  });
  return documentRevealShield;
}

function clearDocumentRevealShield(): void {
  if (documentRevealShield) {
    postPerfMark("mm-document-reveal-shield-cleared", {
      connected: documentRevealShield.isConnected,
      opacity: documentRevealShield.style.opacity,
    });
  }

  documentRevealShield?.remove();
  documentRevealShield = null;
}

function prepareDocumentReveal(durationMs: unknown, theme?: RendererTheme): void {
  const shield = ensureDocumentRevealShield();
  shield.style.background = theme
    ? getThemeRevealShieldBackground(theme)
    : getRevealShieldBackground();
  shield.style.opacity = "1";
  shield.style.transition = "none";
  postPerfMark("mm-document-reveal-shield-prepared", {
    durationMs: clampModeRevealDuration(durationMs),
    viewportWidth: window.innerWidth,
    viewportHeight: window.innerHeight,
    connected: shield.isConnected,
  });
}

function startDocumentReveal(durationMs: unknown): void {
  postPerfMark("mm-document-reveal-start", {
    durationMs: clampModeRevealDuration(durationMs),
    hasShield: documentRevealShield !== null,
    shieldConnected: documentRevealShield?.isConnected ?? false,
  });
  clearDocumentRevealShield();
}

function prepareModeReveal(durationMs: unknown): void {
  modeRevealPrepared = true;
  const shield = ensureModeRevealShield();
  shield.style.background = getModeRevealShieldBackground();
  shield.style.opacity = "1";
  shield.style.transition = "none";
  postPerfMark("mm-mode-reveal-shield-prepared", {
    durationMs: clampModeRevealDuration(durationMs),
    viewportWidth: window.innerWidth,
    viewportHeight: window.innerHeight,
    connected: shield.isConnected,
  });

  const target = getModeRevealTarget();
  if (!target) {
    postPerfMark("mm-mode-reveal-prepare-missing-target");
    return;
  }

  const duration = clampModeRevealDuration(durationMs);
  target.style.transition = "none";
  target.style.opacity = "1";
  target.style.transform = duration > 0 ? "translateY(4px)" : "";
  target.style.willChange = duration > 0 ? "transform" : "";
}

function startModeReveal(durationMs: unknown): void {
  modeRevealPrepared = false;
  const target = getModeRevealTarget();
  postPerfMark("mm-mode-reveal-start", {
    durationMs: clampModeRevealDuration(durationMs),
    hasShield: modeRevealShield !== null,
    shieldConnected: modeRevealShield?.isConnected ?? false,
    hasTarget: target !== null,
  });
  if (!target) {
    clearModeRevealShield();
    return;
  }

  const duration = clampModeRevealDuration(durationMs);
  if (duration <= 0) {
    clearModeRevealShield();
    target.style.transition = "none";
    target.style.opacity = "1";
    target.style.transform = "";
    target.style.willChange = "";
    return;
  }

  void target.offsetWidth;
  target.style.transition = `transform ${duration}ms ${MODE_REVEAL_EASING}`;
  target.style.opacity = "1";
  target.style.transform = "translateY(0)";
  if (modeRevealShield) {
    void modeRevealShield.offsetWidth;
    modeRevealShield.style.transition = `opacity ${duration}ms ${MODE_REVEAL_EASING}`;
    modeRevealShield.style.opacity = "0";
  }
  window.setTimeout(() => {
    if (target.style.transition.includes("transform")) {
      target.style.transition = "";
      target.style.transform = "";
      target.style.willChange = "";
    }
    clearModeRevealShield();
  }, duration);
}

function postHostMessage(message: RendererMessage): void {
  const serialized = JSON.stringify(message);
  if (hostWindow.chrome?.webview) {
    hostWindow.chrome.webview.postMessage(message);
    return;
  }

  hostWindow.invokeCSharpAction?.(serialized);
}

function getShellInitFailureMessage(reason: unknown): string | undefined {
  if (typeof reason === "string") {
    return reason.substring(0, 200) || undefined;
  }

  if (reason instanceof Error) {
    return reason.message.substring(0, 200) || undefined;
  }

  if (reason !== null && typeof reason === "object" && "message" in reason) {
    const message = (reason as { message?: unknown }).message;
    if (typeof message === "string") {
      return message.substring(0, 200) || undefined;
    }
  }

  return undefined;
}

function postDebugLog(text: string): void {
  postHostMessage({ type: "debug-log", text });
}

// Round-2 perf-engineer plan item C, [renderer-perf] group. Bridges a
// renderer-side pipeline milestone to the host so the host can stamp
// elapsed-ms against its own process-anchored Stopwatch and forward to
// the shared `[renderer-perf] <name> ms=<elapsed>` log stream. No-op when
// the host IPC channel is missing (vitest harness, smoke fixtures).
function postPerfMark(name: string, detail?: Record<string, unknown>): void {
  const message: { type: "perf-mark"; name: string; detail?: string } = { type: "perf-mark", name };
  if (detail !== undefined) {
    try {
      message.detail = JSON.stringify(detail);
    } catch {
      // Detail serialization is best-effort; the mark must still post.
    }
  }
  postHostMessage(message);
}

// Renderer-side monotonic timestamp, carried as the `t` detail field of the
// cache-restore span marks below. The host stamps a perf-mark line with its own
// ARRIVAL time, so a stalled WebView2 message pump bunches marks the renderer
// emitted far apart — three wrong intervals in the 2026-07-27 tab-switch
// investigation came from reading arrival deltas as renderer deltas. `t` makes
// the renderer-side interval readable on its own, and (host ms − t) isolates the
// hop. Comparable only WITHIN one shellDocumentId: performance.now() is relative
// to each host's own shell navigation. Tenth-of-a-ms, matching the host's F1.
function perfMarkTime(): number {
  return Math.round(performance.now() * 10) / 10;
}

function emitMinimapDragSuppressPerfMark(name: string, detail: Record<string, unknown>): void {
  if (hostWindow.__mmMathObserverPerfEnabled !== true) {
    return;
  }

  emitMark(name, detail);
  postPerfMark(name, detail);
}

function countFailedInSet(nodes: Iterable<HTMLElement>): number {
  let count = 0;
  for (const node of nodes) {
    if (node.dataset["mmMathRendered"] === "failed") count++;
  }
  return count;
}

function hasUnrenderedDocumentMath(): boolean {
  return document.querySelector(".mm-document [data-tex]:not([data-mm-math-rendered])") !== null;
}

function renderMath(): MathReadinessController {
  // Thin wrapper preserves renderer-local side effects (perf marks,
  // __mmRendererState exposure, Phase B scheduling) while delegating the
  // rendering loop to the seam in mathRenderInit.ts.
  emitMark("mm-render-math-start", { mathCount: document.querySelectorAll("[data-tex]").length });
  const katex = hostWindow.katex ?? undefined;
  const controller = renderMathInit({
    katex,
    documentRoot: document,
    initialObservationTopBlockIndex: findTopVisibleBlockIndex(),
    initialObservationBottomBlockIndex: findBottomVisibleBlockIndex(),
    isMathObserverWindowTelemetryEnabled: () => hostWindow.__mmMathObserverPerfEnabled === true,
    emitMathObserverWindowMark: (detail) => emitMark("mm-math-observer-window", detail),
  });
  // Phase B fires after allMathRendered and RE-MEASURES the minimap clone instead
  // of re-cloning it. The clone renders its own math in place (the math pass is
  // document-wide and the clone is mounted inside the document before it captures
  // its node set), so its CONTENT needs no reconciliation — but its GEOMETRY does:
  // minimapContentHeight and minimapCloneSpaceLayout are generation-keyed caches
  // whose only other invalidators are resize, preferences, and the argument-less
  // viewport update, none of which fire on a load-then-idle document.
  //
  // The staleness guard must key off document IDENTITY (currentDocumentCacheKey —
  // same token used by scheduleCachedMermaidResume), NOT layoutReadyGeneration: the
  // latter is bumped by this same render's scheduleLayoutReady BETWEEN this capture
  // and Phase B firing, so the old generation-token guard always cancelled and the
  // work was dead on every initial render. isCancelled() still guards a real
  // new-document load.
  const phaseBDocumentCacheKey = currentDocumentCacheKey;
  const initialVisualSettleReady = schedulePhaseBGeometryRefresh({
    allMathRendered: controller.allMathRendered,
    refresh: (phase) => {
      if (phaseBDocumentCacheKey !== currentDocumentCacheKey || controller.isCancelled()) {
        return;
      }

      // The geometry residual of the deleted rebuild, in the shape
      // refreshInitialVisibleMinimapContent already ships: refresh the cached
      // document height (it feeds isPolicyHeavyMinimapDocument), invalidate the
      // clone's measured geometry as an EXPLICIT cause rather than riding on the
      // argument-less commit contract, then issue exactly one commit against it.
      //
      // Deliberately absent: minimapContent.replaceChildren(clone). The clone is
      // already correct, and replacing it created clone nodes AFTER the mermaid
      // sweep had handed installLazyMermaidObserver its node set, stranding them in
      // no observer and no queue for the rest of the session.
      //
      // This is the allMathRendered ENTRY MOMENT of the geometry-invalidation
      // class, not a claim that the class is closed: a lazy mermaid render is a
      // second producer that still has no invalidation of its own.
      const root = document.scrollingElement ?? document.documentElement;
      minimapDocumentHeight = root.scrollHeight;
      invalidateMinimapCloneMeasuredGeometry();
      updateMinimapVisibility(true);
      updateMinimapViewport({ skipVisibilityUpdate: true });
      emitMark("mm-minimap-refresh-skipped", {
        phase,
        reason: "geometry-only",
        documentHeight: minimapDocumentHeight
      });
      postPerfMark("mm-minimap-refresh-skipped", {
        phase,
        reason: "geometry-only",
        documentHeight: minimapDocumentHeight
      });
    },
  });
  const readinessController: MathReadinessController = {
    ...controller,
    initialVisualSettleReady,
  };
  currentController = readinessController;
  // Lifecycle marks read failed-counts from the controller's frozen set (single
  // source of truth — no duplicate classification). For all-math, walk all
  // [data-tex] nodes since IO may have rendered nodes outside the frozen set.
  controller.initialVisibleReady.then(() => {
    emitMark("mm-initial-visible-ready", {
      visibleCount: controller.initialVisibleNodes.size,
      failedCount: countFailedInSet(controller.initialVisibleNodes),
    });
    postPerfMark("mm-initial-visible-ready", {
      visibleCount: controller.initialVisibleNodes.size,
      failedCount: countFailedInSet(controller.initialVisibleNodes),
    });
    // Phase A minimap settle now happens here — once initial-visible math has
    // reached terminal state. Full-DOM documents already seeded minimap content
    // immediately after load, so this path only refreshes geometry unless the
    // source was not ready.
    refreshInitialVisibleMinimapContent();
    // Polish #5 — first-layout-settled gate for width-handle reveal. Now that
    // .mm-document has settled at its final width, updateWidthHandlePosition
    // computes the correct x. Flipping this once is enough: subsequent calls
    // (resize, scroll, mode toggle) keep position fresh; document swaps in
    // loadDocument.ts reset hasInitialLayoutSettled back to false so the
    // next initialVisibleReady gates again.
    hasInitialLayoutSettled = true;
    updateWidthHandlePositionForCurrentLayout();
    // Initial-visible math has inflated heights above/below anchors.
    invalidateSourceLineAnchors();
  });
  controller.allMathRendered.then(() => {
    // Full math pass settled — anchor tops may all have shifted.
    invalidateSourceLineAnchors();
    const allMathNodes = Array.from(document.querySelectorAll<HTMLElement>("[data-tex]"));
    emitMark("mm-all-math-rendered", {
      totalCount: controller.totalMathCount,
      failedCount: countFailedInSet(allMathNodes),
      cancelled: controller.isCancelled(),
    });
  });
  return readinessController;
}

function getCurrentTheme(): RendererTheme {
  const theme = document.documentElement.dataset.theme;
  return theme === "dark" || theme === "classic-white" ? theme : "light";
}

function applyTheme(theme: RendererTheme): void {
  document.documentElement.dataset.theme = theme;
}

function isNormalMermaidOwner(identity = documentIdentity): boolean {
  return mermaidLifecycleState.owner === "normal"
    && mermaidLifecycleState.identity === identity
    && documentIdentity === identity;
}

// The mirror port's implementation, injected into renderMermaidNode. Only a LIVE node
// propagates: a follower never decides and therefore never renders, and an unscoped node
// has no legitimate twin in the minimap's clone of the live document. The twin is looked
// up FRESH by key at render time rather than read from
// minimapCloneBlockElementIndex — that map is emptied by clearMinimapCloneReadCache at
// three points, so a render landing in one of those windows would silently find no twin,
// and the saving is one querySelectorAll against a ~160 ms mermaid.render.
function resolveMermaidMirrorsForNode(node: HTMLElement): HTMLElement[] {
  const followerRoot = minimapContent;
  if (followerRoot === null) return [];
  const liveRoot = resolveLiveDocumentRoot(document);
  if (classifyMermaidSurface(node, { liveRoot, followerRoot }) !== "live") return [];
  const mirrors = resolveMermaidMirrors(node, followerRoot);
  // Posted even at zero, so "the resolver never ran" and "the pairing found no twin" are
  // different observations rather than the same silence.
  postPerfMark("mm-mermaid-mirrored", {
    blockIndex: node.dataset["mmBlockIndex"] ?? null,
    mirrors: mirrors.length
  });
  return mirrors;
}

function trackMermaidRenderCall(
  node: HTMLElement,
  generation: number,
  mermaid: MermaidApiLike
): Promise<void> {
  const renderCall = Promise.resolve().then(() => renderMermaidNode(
    node,
    generation,
    () => mermaidRenderGeneration,
    mermaid,
    invalidateTopVisibleBlockIndexCache,
    resolveMermaidMirrorsForNode
  ));
  activeMermaidRenderCalls.add(renderCall);
  void renderCall.finally(() => {
    activeMermaidRenderCalls.delete(renderCall);
  }).catch(() => undefined);
  return renderCall;
}

async function drainActiveMermaidRenderCalls(): Promise<void> {
  while (activeMermaidRenderCalls.size > 0) {
    await Promise.allSettled(Array.from(activeMermaidRenderCalls));
  }
}

// Stop tracking every in-flight Mermaid render, and reset the lazy chain that
// serializes them. Sole caller: the cancel path. Both are POISON ANCHORS for a
// render that never settles -- trackMermaidRenderCall removes from the Set in a
// .finally that never runs, and enqueueLazyMermaidRender awaits the same call
// inside mermaidLazyRenderQueue, which .catch() cannot rescue because the promise
// never settles at all. drainActiveMermaidRenderCalls and the lazy-queue await are
// the FIRST two things settleMermaidBarrierWork does, so leaving either poisoned
// re-parks every future barrier, including one built for a different document.
//
// This is not a cancellation of the render -- Mermaid offers no such handle, and
// the abandoned call keeps running inside Mermaid's own queue. It is a statement
// that WE no longer wait on it. A call that does eventually settle finds itself
// already evicted; Set.delete on a missing member is a no-op, so late settling
// stays harmless. Clearing is also the only timer-free choice: which promise is
// stuck is undecidable without a clock.
function releaseAbandonedMermaidRenderCalls(): void {
  activeMermaidRenderCalls.clear();
  mermaidLazyRenderQueue = Promise.resolve();
}

function establishNormalMermaidOwnerAfterBodyMutation(): void {
  const identity = ++documentIdentity;
  mermaidLifecycleState = { owner: "normal", identity };
}

function initMermaidWithTheme(theme: RendererTheme): void {
  if (!isNormalMermaidOwner()) return;
  hostWindow.mermaid?.initialize({
    startOnLoad: false,
    theme: theme === "dark" ? "dark" : "default",
    securityLevel: "strict",
    maxTextSize: 100_000
  });
}

async function renderMermaidNodes(
  allNodes: HTMLElement[],
  mermaid: MermaidApiLike,
  perfMarkName = "mm-mermaid-visible-first"
): Promise<void> {
  const identity = documentIdentity;
  if (!isNormalMermaidOwner(identity)) return;
  if (allNodes.length === 0) return;

  const generation = ++mermaidRenderGeneration;
  mermaidLazyRenderQueue = Promise.resolve();
  const viewportHeight = getViewportHeightForMermaid();
  // ONE decision per diagram. The sweep that produced allNodes stays document-wide (the
  // minimap clone is a live render target and every unscoped sweep is load-bearing for
  // its truthfulness), so the same diagram arrives twice: once as its live element and
  // once as the clone's copy of it. The clone's copy is a FOLLOWER — it is never
  // measured, never observed, and never decided; it receives the live twin's rendered
  // result instead. Only live and unscoped nodes reach the predicate below, so no
  // getBoundingClientRect is ever taken on a clone node.
  const surfaces = partitionMermaidNodesBySurface(allNodes, {
    liveRoot: resolveLiveDocumentRoot(document),
    followerRoot: minimapContent
  });
  const decidingNodes = surfaces.deciding;
  const eagerNodes = decidingNodes.filter(node =>
    isMermaidNodeNearViewport(node, viewportHeight, MERMAID_EAGER_VIEWPORT_MARGIN_PX));
  const eagerSet = new Set(eagerNodes);
  const lazyNodes = decidingNodes.filter(node => !eagerSet.has(node));

  // total/eager/lazy now count DECISIONS, not swept nodes. `swept` keeps the old
  // quantity under its own name so a gate comparing node counts across baseline and
  // delivered arms reads the field that still means the same thing.
  postPerfMark(perfMarkName, {
    total: decidingNodes.length,
    eager: eagerNodes.length,
    lazy: lazyNodes.length,
    swept: allNodes.length,
    follower: surfaces.follower,
    unscoped: surfaces.unscoped
  });
  installLazyMermaidObserver(lazyNodes, generation, mermaid);
  if (eagerNodes.length === 0) return;

  // The eager batch is bounded by its own work, never by a clock. It used to carry a
  // 15s budget that stopped the loop from STARTING further renders; that budget was
  // removed because it could only ever cost, never protect:
  //
  //  - It bought nothing against the case it was written for. The flag was read only
  //    AFTER the await below returned, so a render that never settles parks the loop
  //    on the await and the flag is never reached at all.
  //  - What it did do was strand the tail. installLazyMermaidObserver above receives
  //    ONLY lazyNodes, the complement of the eager set, so an eager node the loop
  //    never starts sits in no observer, carries no queue marker, and stays a raw
  //    <pre> showing its own source text for the rest of the viewing session — until
  //    some unrelated full re-render (theme change, document swap, the export
  //    barrier's own :not(.is-rendered) sweep) happens to pick it up.
  //  - Measured mermaid.render cost is 4-10s for an ordinary 250-340 node diagram, so
  //    two of them crossed that budget on everyday content, not on a corner case.
  //
  // Abandoning an in-flight render would reclaim nothing either: mermaid exposes no
  // cancellation handle (see mermaidRender.ts), so a deadline could only discard an
  // SVG that was still on its way. Each render therefore runs to its own settle.
  // Staleness stays decided by `generation`, which a document swap bumps — a state
  // signal, not elapsed time.
  //
  // The one caller that awaits this is runPostReadyEnhancements, whose completion
  // signals the host reveal gate. That gate is not left unbounded: it has its own
  // host-side cover fallback (ApplicateAirspaceCompositor StartupRevealSession), and
  // the watchdog never bounded it against a hung render anyway, for the reason above.
  for (const node of eagerNodes) {
    await trackMermaidRenderCall(node, generation, mermaid);
    if (generation !== mermaidRenderGeneration) return;
  }
}

async function renderMermaid(): Promise<void> {
  if (!isNormalMermaidOwner()) return;
  disconnectMermaidLazyObserver();
  const mermaid = hostWindow.mermaid;
  if (!mermaid) return;

  const allNodes = Array.from(document.querySelectorAll<HTMLElement>("pre.mm-mermaid"));
  await renderMermaidNodes(allNodes, mermaid);
}

function scheduleCachedMermaidResume(hasMermaid?: boolean): void {
  const identity = documentIdentity;
  if (!isNormalMermaidOwner(identity)) return;
  if (hasMermaid === false) {
    return;
  }

  const cacheKey = currentDocumentCacheKey;
  window.clearTimeout(mermaidCacheResumeTimer);
  mermaidCacheResumeTimer = window.setTimeout(() => {
    if (!isNormalMermaidOwner(identity)) return;
    mermaidCacheResumeTimer = undefined;
    if (cacheKey !== currentDocumentCacheKey) {
      return;
    }

    disconnectMermaidLazyObserver();
    const mermaid = hostWindow.mermaid;
    if (!mermaid) {
      postPerfMark("mm-mermaid-cache-resume-skipped", { reason: "no-mermaid-api" });
      return;
    }

    const missingNodes = Array.from(document.querySelectorAll<HTMLElement>("pre.mm-mermaid:not(.is-rendered)"));
    if (missingNodes.length === 0) {
      postPerfMark("mm-mermaid-cache-resume-skipped", { reason: "all-rendered" });
      return;
    }

    void renderMermaidNodes(missingNodes, mermaid, "mm-mermaid-cache-resume");
  }, 0);
}

function scheduleProgressiveDeferredEnhancements(message: Extract<HostMessage, { type: "append-document" }>): void {
  const renderId = message.renderId;
  const run = () => {
    if (
      renderId !== undefined
      && currentDocumentRenderId !== null
      && renderId !== currentDocumentRenderId
    ) {
      postPerfMark("mm-progressive-enhancements-stale", {
        renderId,
        currentRenderId: currentDocumentRenderId
      });
      return;
    }

    postPerfMark("mm-progressive-enhancements-start", {
      renderId: renderId ?? null
    });
    renderMath();
    scheduleCachedMermaidResume(message.hasMermaid);
    postPerfMark("mm-progressive-enhancements-end", {
      renderId: renderId ?? null
    });
  };

  const requestIdle = (window as Window & {
    requestIdleCallback?: (callback: () => void, options?: { timeout?: number }) => number;
  }).requestIdleCallback;
  if (requestIdle) {
    requestIdle(run, { timeout: 4000 });
    return;
  }

  window.setTimeout(run, 800);
}

function getViewportHeightForMermaid(): number {
  const root = document.scrollingElement ?? document.documentElement;
  return root.clientHeight || window.innerHeight || 0;
}

function disconnectMermaidLazyObserver(): void {
  mermaidLazyObserver?.disconnect();
  mermaidLazyObserver = null;
}

function installLazyMermaidObserver(
  nodes: HTMLElement[],
  generation: number,
  mermaid: MermaidApiLike,
  identity = documentIdentity
): void {
  if (!isNormalMermaidOwner(identity)) return;
  if (nodes.length === 0) return;

  postPerfMark("mm-mermaid-lazy-observe", {
    total: nodes.length,
    rootMarginPx: MERMAID_LAZY_ROOT_MARGIN_PX
  });
  if (typeof window.IntersectionObserver !== "function") {
    for (const node of nodes) {
      enqueueLazyMermaidRender(node, generation, mermaid, identity);
    }
    return;
  }

  mermaidLazyObserver = new IntersectionObserver((entries) => {
    if (!isNormalMermaidOwner(identity)) return;
    for (const entry of entries) {
      if (!entry.isIntersecting) continue;
      const node = entry.target as HTMLElement;
      mermaidLazyObserver?.unobserve(node);
      enqueueLazyMermaidRender(node, generation, mermaid, identity);
    }
  }, {
    root: null,
    rootMargin: `${MERMAID_LAZY_ROOT_MARGIN_PX}px 0px ${MERMAID_LAZY_ROOT_MARGIN_PX}px 0px`,
    threshold: 0
  });

  for (const node of nodes) {
    mermaidLazyObserver.observe(node);
  }
}

function enqueueLazyMermaidRender(
  node: HTMLElement,
  generation: number,
  mermaid: MermaidApiLike,
  identity = documentIdentity
): void {
  if (!isNormalMermaidOwner(identity)) return;
  if (generation !== mermaidRenderGeneration) return;
  const marker = String(generation);
  if (node.dataset.mmMermaidRenderQueued === marker) return;
  node.dataset.mmMermaidRenderQueued = marker;

  mermaidLazyRenderQueue = mermaidLazyRenderQueue
    .catch(() => undefined)
    .then(async () => {
      if (!isNormalMermaidOwner(identity)) return;
      if (generation !== mermaidRenderGeneration) return;
      postPerfMark("mm-mermaid-lazy-render-start");
      await trackMermaidRenderCall(node, generation, mermaid);
      if (generation === mermaidRenderGeneration) {
        postPerfMark("mm-mermaid-lazy-render-end");
      }
    });
}

function renderCodeBlocks(root: ParentNode = document): void {
  const hljs = hostWindow.hljs;
  if (!hljs) return;

  const nodes = Array.from(root.querySelectorAll<HTMLElement>("code[data-mm-code], code[data-mm-mermaid]"));
  for (const node of nodes) {
    if (node.dataset["mmHighlighted"] === "true") {
      continue;
    }

    const langClass = Array.from(node.classList).find(c => c.startsWith("language-"));
    const rawLang = langClass?.slice("language-".length);
    const normalized = normalizeHljsLanguage(rawLang);
    if (!hljs.getLanguage(normalized)) {
      node.dataset["mmHighlighted"] = "true";
      continue;
    }

    if (langClass && langClass !== `language-${normalized}`) {
      node.classList.remove(langClass);
      node.classList.add(`language-${normalized}`);
    }
    try { hljs.highlightElement(node); } catch { /* leave plain */ }
    node.dataset["mmHighlighted"] = "true";
  }
}

function deferPostReadyEnhancements(work: () => void): void {
  postLayoutReadyWorkQueue.push({ generation: layoutReadyGeneration, work });
}

// --- Document warm-up ---------------------------------------------------
// content-visibility:auto (renderer.css) RE-skips + RE-paints a top-level block
// every scroll-off/scroll-on, so a fast minimap/scrollbar drag over dense math
// paints white until release. Progressively mark every top-level block
// `mm-warmed` (content-visibility:visible, permanently painted) in bounded rAF
// slices so drags show no white. RESUMABLE across progressive append: each slice
// RE-QUERIES the unwarmed blocks (the document loads in chunks, so a one-shot
// block-list capture would only warm the first chunk). Gated to run after the
// initial render (warmupAllowed) so it never competes with first paint, and
// re-kicked on each append. DRIFT SAFE: warming grows a block from its
// intrinsic-size estimate to real height; the current top-visible block's
// viewport position is anchored across each slice so the view never shifts (the
// class that killed the shelved virtualization experiment). No timer.
let warmupAllowed = false;
let warmupRunning = false;
let warmupWaiters: Array<{ resolve: () => void; reject: (reason: unknown) => void }> = [];
let progressiveAppendFinalPromise: Promise<void> = Promise.resolve();
let resolveProgressiveAppendFinal: (() => void) | null = null;
// requestIds: every export currently awaiting THIS barrier. It is a set because
// handlePrepareForExport re-attaches a second request to a live barrier rather
// than building a new one. It is also the cancel message's identity gate --
// membership is checked EXACTLY, so a stale or unknown requestId cancels nothing.
// cancel: rejects the barrier from OUTSIDE. driveFullRenderBarrier is an async
// function, so its own returned promise cannot be settled by anyone else; the
// barrier promise is therefore a race between the drive and a deferred that only
// a host cancel rejects. Not a deadline -- nothing else can ever settle it.
let activeFullRenderBarrier: {
  identity: number;
  promise: Promise<number>;
  requestIds: Set<string>;
  cancel: (reason: Error) => void;
} | null = null;
const WARMUP_BLOCKS_PER_SLICE = 60;

function setProgressiveAppendPending(pending: boolean): void {
  resolveProgressiveAppendFinal?.();
  resolveProgressiveAppendFinal = null;
  if (!pending) {
    progressiveAppendFinalPromise = Promise.resolve();
    return;
  }

  progressiveAppendFinalPromise = new Promise(resolve => {
    resolveProgressiveAppendFinal = resolve;
  });
}

function completeProgressiveAppend(): void {
  resolveProgressiveAppendFinal?.();
  resolveProgressiveAppendFinal = null;
  progressiveAppendFinalPromise = Promise.resolve();
}

function waitForProgressiveAppendFinal(): Promise<void> {
  return progressiveAppendFinalPromise;
}

function settleDocumentWarmupWaiters(reason?: unknown): void {
  const waiters = warmupWaiters;
  warmupWaiters = [];
  for (const waiter of waiters) {
    if (reason === undefined) waiter.resolve();
    else waiter.reject(reason);
  }
}

function waitForDocumentWarmup(): Promise<void> {
  warmupAllowed = true;
  if (document.querySelector("body > main.mm-document > *:not(.mm-warmed)") === null) {
    return Promise.resolve();
  }

  const completion = new Promise<void>((resolve, reject) => {
    warmupWaiters.push({ resolve, reject });
  });
  ensureDocumentWarmup();
  return completion;
}

function ensureDocumentWarmup(): void {
  if (!warmupAllowed || warmupRunning) return;
  warmupRunning = true;
  window.requestAnimationFrame(warmupSlice);
}

// "Post-ready enhancements are complete" and "it is safe to warm the whole
// document" are two DIFFERENT facts, and conflating them is what made a cache
// HIT cost more than a MISS on a heavy document.
//
// `postReadyEnhancementsCompleted` means "there is nothing left to enhance".
// `warmupAllowed` means "this document reached a first settled paint, so
// warming the rest no longer steals anyone's frame" — a REACHED state, not an
// asserted one. The fresh path reaches the two many frames apart, so raising
// them together there is harmless. The cache-restore path asserts all of its
// postconditions in one synchronous burst on the same task as the DOM attach,
// so raising them together armed the warm-up BEFORE first paint — and the two
// frames the host's reveal cover is waiting on (the double rAF in
// loadDocument.ts, the only owner of "first settled paint of this load") then
// each carried a full-document forced layout, because every warmupSlice calls
// findTopVisibleBlockIndex plus two getBoundingClientRect (a read class this
// repository measures as a full layout flush, ~856 ms on the heaviest doc).
//
// So the restore path defers only the ARMING, to that same double rAF. It does
// NOT defer postReadyEnhancementsCompleted: preserveCurrentProcessedDocument
// returns early while that flag is false, so deferring it would stop documents
// being cached at all when switched away quickly.
function allowDocumentWarmup(): void {
  warmupAllowed = true;
  ensureDocumentWarmup();
}

// Keyed by BOTH the load generation and the renderId. resetModuleGlobalsFor-
// LoadDocument clears this and bumps the generation on every load, but that
// alone is not enough: load A's outer rAF can already have fired when load B
// arrives, leaving A's INNER rAF to run one frame later against B's freshly
// stored arm. Matching the renderId too keeps a superseded switch from arming
// the warm-up of the document that replaced it.
let pendingWarmupArm: { generation: number; renderId: number | undefined } | null = null;

function armDocumentWarmupAfterFirstPaint(renderId: number | undefined): void {
  pendingWarmupArm = { generation: initialRenderPipelineGeneration, renderId };
}

function consumePendingWarmupArm(renderId: number | undefined): void {
  const pending = pendingWarmupArm;
  if (pending === null
    || pending.generation !== initialRenderPipelineGeneration
    || pending.renderId !== renderId) {
    return;
  }

  pendingWarmupArm = null;
  allowDocumentWarmup();
}

function warmupSlice(): void {
  let scheduleNext = false;
  try {
    if (!warmupAllowed) return;
    const unwarmed = document.querySelectorAll<HTMLElement>(
      "body > main.mm-document > *:not(.mm-warmed)"
    );
    if (unwarmed.length === 0) return;
    // Anchor the current top-visible block across the height changes this slice
    // introduces; restore the scroll after warming so the view never shifts. On
    // an anchor miss we still warm (nothing to anchor yet) but skip the restore.
    const topIndex = findTopVisibleBlockIndex();
    const anchorEl = topIndex === null
      ? null
      : (getLiveDocumentBlockElementIndex().elementsByBlockIndex.get(topIndex) ?? null);
    const beforeTop = anchorEl !== null ? anchorEl.getBoundingClientRect().top : 0;
    const count = Math.min(WARMUP_BLOCKS_PER_SLICE, unwarmed.length);
    for (let i = 0; i < count; i++) {
      unwarmed[i]!.classList.add("mm-warmed");
    }
    if (anchorEl !== null) {
      const delta = anchorEl.getBoundingClientRect().top - beforeTop;
      if (delta !== 0) {
        const root = document.scrollingElement ?? document.documentElement;
        root.scrollTop += delta;
      }
    }
    scheduleNext = true;
  } catch (reason) {
    settleDocumentWarmupWaiters(reason);
    throw reason;
  } finally {
    // Never strand warmupRunning=true with no pending rAF (an exception or an
    // early return would otherwise disable warm-up for the rest of the session).
    if (scheduleNext) {
      window.requestAnimationFrame(warmupSlice);
    } else {
      warmupRunning = false;
      settleDocumentWarmupWaiters();
      // The warm-up's terminal edge — reached on the frame AFTER the last block was
      // realized (the slice that warms the last blocks sets scheduleNext, and the
      // following slice exits on unwarmed.length === 0), which is exactly the frame
      // on which the grown layout is readable. A producer completing, not a clock.
      //
      // This edge is ALSO reached on disarm (the !warmupAllowed return above), and
      // warmupSlice does not run at all until warmupAllowed is raised
      // (ensureDocumentWarmup) — so it is a best-effort SECOND edge, never a
      // replacement for the layout owner. Both are harmless: the sink re-derives
      // from live state and self-gates, so a spurious call does nothing.
      //
      // What it buys is the case the layout owner structurally cannot serve: a height
      // change swallowed by the widthHandleDragging gate that opens the .mm-document
      // ResizeObserver, after which nothing re-asks until the next unrelated resize.
      reconcileMinimapWithDocumentHeight();
    }
  }
}

function assertFullRenderIdentity(identity: number): void {
  if (
    documentIdentity !== identity
    || mermaidLifecycleState.owner !== "barrier"
    || mermaidLifecycleState.identity !== identity
  ) {
    throw new Error("full render document changed before completion");
  }
}

function acquireMermaidBarrierOwner(identity: number): void {
  mermaidLifecycleState = { owner: "barrier", identity };
  disconnectMermaidLazyObserver();
  ++mermaidRenderGeneration;
  if (mermaidCacheResumeTimer !== undefined) {
    window.clearTimeout(mermaidCacheResumeTimer);
    mermaidCacheResumeTimer = undefined;
  }
  if (themeMermaidRefreshTimer !== undefined) {
    window.clearTimeout(themeMermaidRefreshTimer);
    themeMermaidRefreshTimer = undefined;
  }
  ++themeMermaidRefreshGeneration;
}

async function settleMermaidBarrierWork(identity: number): Promise<void> {
  await mermaidLazyRenderQueue.catch(() => undefined);
  await drainActiveMermaidRenderCalls();
  assertFullRenderIdentity(identity);
}

// TWO EXPORT PATHS BYPASS THE ONE-DECISION-PER-DIAGRAM PARTITION, AND BOTH SAY SO.
//
// `renderMermaidNodes` routes every ordinary sweep through
// partitionMermaidNodesBySurface, so a minimap clone's follower never decides for
// itself — it receives its live twin's settled slot. The two functions below do not:
// each hands its whole unpartitioned document-wide sweep onward, so a diagram still
// unrendered when an export begins is acted on twice, once as its live element and once
// as the clone's follower, which the sweep collected BEFORE the live twin's mirror push
// marked it is-rendered and which renderMermaidNode has no idempotency guard to skip.
//
//   driveFullRenderBarrier        -> a second real mermaid.render for the follower
//   recoverMermaidBarrierFailure  -> the follower becomes an IntersectionObserver target
//                                    and renders on its own account when it intersects
//
// This is an ACCEPTED exception, not a regression: baseline has the identical shape at
// both sites, and a follower resolves no mirrors, so the duplicate replaces a correct
// mirror with an equivalent one rather than corrupting it. Neither is corrected here.
// Filtering either sweep would change what the export path RENDERS, and would make a
// follower's rendered state depend on the push/pull mirror invariant holding at export
// time rather than on a render it performs itself — a strictly weaker guarantee bought
// for tidiness on the highest-stakes path.
//
// What WAS missing is that the doubling was invisible. A lane counting mermaid.render
// across an export saw 2N with no way to separate this accepted duplicate from a new
// defect, and the same doubling reaches the error tally unannounced: because a live
// failure propagates is-rendered OFF the follower and the follower then fails on its own
// account, ONE broken diagram is counted TWICE. So the accepted cost is published as the
// exact numbers to subtract — `swept - follower` is the decision count, and
// `errors - followerErrors` is the tally the live document alone would produce. Anything
// left over after those subtractions is a real defect.
//
// Classification only. This reads the surfaces; it never filters what is rendered.
function classifyMermaidSweepSurfaces(nodes: readonly HTMLElement[]): MermaidSurfacePartition {
  return partitionMermaidNodesBySurface(nodes, {
    liveRoot: resolveLiveDocumentRoot(document),
    followerRoot: minimapContent
  });
}

async function recoverMermaidBarrierFailure(identity: number): Promise<void> {
  await mermaidLazyRenderQueue.catch(() => undefined);
  await drainActiveMermaidRenderCalls();
  if (
    documentIdentity !== identity
    || mermaidLifecycleState.owner !== "barrier"
    || mermaidLifecycleState.identity !== identity
  ) {
    return;
  }

  mermaidLifecycleState = { owner: "normal", identity };
  const mermaid = hostWindow.mermaid;
  if (!mermaid) return;
  const pendingNodes = Array.from(
    document.querySelectorAll<HTMLElement>("pre.mm-mermaid:not(.is-rendered)")
  );
  // No error fields: this path installs an observer and renders nothing yet, so the only
  // honest number is how many of the observed targets are accepted duplicates.
  const surfaces = classifyMermaidSweepSurfaces(pendingNodes);
  postPerfMark("mm-mermaid-recovery-sweep", {
    swept: pendingNodes.length,
    deciding: surfaces.deciding.length,
    follower: surfaces.follower,
    unscoped: surfaces.unscoped
  });
  installLazyMermaidObserver(pendingNodes, mermaidRenderGeneration, mermaid, identity);
}

// The barrier's half of the disclosure above. `errors` is the tally actually returned to
// the host; `followerErrors` is how much of it the minimap clone contributed, so
// `errors - followerErrors` is the live document's own.
function postMermaidBarrierSweepMark(
  surfaces: MermaidSurfacePartition,
  swept: number,
  errors: number,
  followerErrors: number
): void {
  postPerfMark("mm-mermaid-barrier-sweep", {
    swept,
    deciding: surfaces.deciding.length,
    follower: surfaces.follower,
    unscoped: surfaces.unscoped,
    errors,
    followerErrors
  });
}

async function driveFullRenderBarrier(identity: number): Promise<number> {
  if (!document.querySelector("main.mm-document")) {
    throw new Error("full render document root is unavailable");
  }

  const injectedFailure = fullRenderBarrierFailureForTesting;
  fullRenderBarrierFailureForTesting = null;
  if (injectedFailure !== null) {
    throw injectedFailure;
  }

  await settleMermaidBarrierWork(identity);
  await waitForProgressiveAppendFinal();
  assertFullRenderIdentity(identity);
  await waitForDocumentWarmup();
  assertFullRenderIdentity(identity);

  const pendingMathController = currentController;
  if (pendingMathController) {
    await pendingMathController.allMathRendered;
    assertFullRenderIdentity(identity);
  }
  if (hasUnrenderedDocumentMath()) {
    const exportMathController = renderMath();
    await exportMathController.allMathRendered;
    assertFullRenderIdentity(identity);
  }

  const mermaidGeneration = mermaidRenderGeneration;
  const pendingMermaidNodes = Array.from(
    document.querySelectorAll<HTMLElement>("pre.mm-mermaid:not(.is-rendered)")
  );
  // Classify the sweep WITHOUT filtering it. With no minimap mounted every node is
  // deciding, so the mark reports nothing to subtract rather than inventing a
  // subtraction.
  const barrierSurfaces = classifyMermaidSweepSurfaces(pendingMermaidNodes);
  const decidingPendingNodes = new Set(barrierSurfaces.deciding);
  const mermaid = hostWindow.mermaid;
  if (!mermaid) {
    const mermaidErrorCount = pendingMermaidNodes.length;
    // Every pending node counts as an error on this path, followers included, so the
    // follower share of the tally is exactly the follower count.
    postMermaidBarrierSweepMark(
      barrierSurfaces,
      pendingMermaidNodes.length,
      mermaidErrorCount,
      barrierSurfaces.follower
    );
    mermaidLifecycleState = { owner: "terminal", identity, mermaidErrorCount };
    return mermaidErrorCount;
  }

  let mermaidErrorCount = 0;
  let followerErrorCount = 0;
  for (const node of pendingMermaidNodes) {
    await trackMermaidRenderCall(node, mermaidGeneration, mermaid);
    assertFullRenderIdentity(identity);
    if (!node.classList.contains("is-rendered")) {
      mermaidErrorCount++;
      if (!decidingPendingNodes.has(node)) {
        followerErrorCount++;
      }
    }
  }
  postMermaidBarrierSweepMark(
    barrierSurfaces,
    pendingMermaidNodes.length,
    mermaidErrorCount,
    followerErrorCount
  );

  await drainActiveMermaidRenderCalls();
  await waitForDocumentWarmup();
  assertFullRenderIdentity(identity);
  mermaidLifecycleState = { owner: "terminal", identity, mermaidErrorCount };
  return mermaidErrorCount;
}

async function handlePrepareForExport(
  message: Extract<HostMessage, { type: "prepare-for-export" }>
): Promise<void> {
  if (typeof message.requestId !== "string" || message.requestId.length === 0) {
    return;
  }

  const identity = documentIdentity;
  if (
    mermaidLifecycleState.owner === "terminal"
    && mermaidLifecycleState.identity === identity
  ) {
    postHostMessage({
      type: "full-render-complete",
      requestId: message.requestId,
      mermaidErrorCount: mermaidLifecycleState.mermaidErrorCount,
    });
    return;
  }

  if (
    !activeFullRenderBarrier
    || activeFullRenderBarrier.identity !== identity
    || mermaidLifecycleState.owner !== "barrier"
  ) {
    acquireMermaidBarrierOwner(identity);
    activeFullRenderBarrier = createFullRenderBarrier(identity);
  }
  const barrier = activeFullRenderBarrier;
  barrier.requestIds.add(message.requestId);
  try {
    const mermaidErrorCount = await barrier.promise;
    postHostMessage({
      type: "full-render-complete",
      requestId: message.requestId,
      mermaidErrorCount,
    });
  } catch (reason) {
    await recoverMermaidBarrierFailure(barrier.identity);
    postHostMessage({
      type: "full-render-failed",
      requestId: message.requestId,
      reason: reason instanceof Error ? reason.message : String(reason),
    });
  } finally {
    barrier.requestIds.delete(message.requestId);
    if (activeFullRenderBarrier === barrier) {
      activeFullRenderBarrier = null;
    }
  }
}

const FULL_RENDER_CANCELLED_REASON = "export cancelled";

// The barrier promise every attached export awaits. driveFullRenderBarrier is an
// async function: its returned promise is settleable only by its own body, so an
// interruption has to come from a SECOND promise raced against it. The deferred
// below has exactly one settler -- cancelFullRenderBarrier -- and no timer, no
// deadline, and no other caller can reach it.
//
// Only-forward: when nobody cancels, Promise.race adopts the drive's own outcome
// unchanged, so a normal export still resolves with its mermaidErrorCount and a
// genuinely failed diagram is still counted. The unresolved deferred is inert and
// is dropped with the barrier record.
function createFullRenderBarrier(identity: number): NonNullable<typeof activeFullRenderBarrier> {
  let cancel!: (reason: Error) => void;
  const cancelled = new Promise<never>((_resolve, reject) => {
    cancel = reject;
  });

  return {
    identity,
    promise: Promise.race([driveFullRenderBarrier(identity), cancelled]),
    requestIds: new Set<string>(),
    cancel,
  };
}

// The user stopped waiting. The host has already settled its own side as
// Cancelled (14fefe1); this unwinds the RENDERER, which that commit could not
// reach from the host alone.
//
// The gate is exact membership in the live barrier's requestIds -- an unknown,
// stale, or already-settled requestId cancels nothing. There is no wildcard and
// no absent-stamp branch, so this cannot fail open the way a null renderId gate
// would.
//
// ORDER IS LOAD-BEARING and is the opposite of the intuitive one: the poison must
// be released BEFORE the rejection is raised. The rejection lands in
// handlePrepareForExport's catch, which awaits recoverMermaidBarrierFailure --
// and recoverMermaidBarrierFailure itself awaits the lazy queue and then drains
// activeMermaidRenderCalls. Reject first and the recovery path parks on the very
// promise the cancel exists to escape: no ownership restored, no full-render-failed
// posted, no finally reached. Releasing first makes both awaits return immediately.
function cancelFullRenderBarrier(
  message: Extract<HostMessage, { type: "cancel-full-render" }>
): void {
  if (typeof message.requestId !== "string" || message.requestId.length === 0) {
    return;
  }

  const barrier = activeFullRenderBarrier;
  if (!barrier || !barrier.requestIds.has(message.requestId)) {
    return;
  }

  releaseAbandonedMermaidRenderCalls();
  barrier.cancel(new Error(FULL_RENDER_CANCELLED_REASON));
}

const HTML_SNAPSHOT_DOCTYPE = "<!DOCTYPE html>\n";
const HTML_SNAPSHOT_CHROME_SELECTORS = [
  ".mm-minimap",
  ".mm-width-handle",
  "#mm-drop-overlay",
  ".mm-drop-overlay",
  ".mm-find-bar",
  ".mm-mode-reveal-shield",
  ".mm-document-reveal-shield",
] as const;
const HTML_SNAPSHOT_CHROME_CLASSES = [
  "mm-has-minimap",
  "mm-minimap-visible",
  "mm-width-resizer-always",
  "mm-saving",
  "mm-find-bar-open",
] as const;
const HTML_SNAPSHOT_ACTIVE_SELECTOR = "script, iframe, object, embed, meta[http-equiv='refresh' i]";
const HTML_SNAPSHOT_CSS_URL = /url\(\s*(?:(["'])(.*?)\1|([^"')]*))\s*\)/giu;
const HTML_SNAPSHOT_FONT_FACE = /@font-face\s*\{([\s\S]*?)\}/giu;

class HtmlSnapshotError extends Error {
  constructor(readonly discriminator: string, detail: string) {
    super(`${discriminator}: ${detail}`);
    this.name = "HtmlSnapshotError";
  }
}

function htmlSnapshotError(discriminator: string, detail: string): HtmlSnapshotError {
  return new HtmlSnapshotError(discriminator, detail);
}

function describeHtmlSnapshotFailure(reason: unknown): string {
  if (reason instanceof HtmlSnapshotError) {
    return reason.message;
  }
  if (reason instanceof Error && reason.message.trim().length > 0) {
    return `HTMLX-CLEANUP-CONTRACT: ${reason.message}`;
  }
  const detail = String(reason).trim();
  return `HTMLX-CLEANUP-CONTRACT: ${detail || "rendered HTML capture failed"}`;
}

function copySnapshotFontPreference(liveRoot: Element, cloneRoot: HTMLElement): void {
  const fontFamily = liveRoot.getAttribute("data-mm-font-family");
  if (fontFamily === "serif" || fontFamily === "sans" || fontFamily === "mono") {
    cloneRoot.style.setProperty(
      "--mm-document-font-family",
      `var(--mm-document-font-family-${fontFamily})`,
    );
  }
}

function removeSnapshotChrome(cloneRoot: HTMLElement): void {
  for (const selector of HTML_SNAPSHOT_CHROME_SELECTORS) {
    cloneRoot.querySelectorAll(selector).forEach(node => node.remove());
  }
  cloneRoot.querySelectorAll(HTML_SNAPSHOT_ACTIVE_SELECTOR).forEach(node => node.remove());
  for (const element of [cloneRoot, ...Array.from(cloneRoot.querySelectorAll<HTMLElement>("*"))]) {
    for (const attribute of Array.from(element.attributes)) {
      const name = attribute.name.toLowerCase();
      if (
        name.startsWith("on")
        || name.startsWith("data-mm-")
        || name === "contenteditable"
        || name === "data-task-line"
        || name === "data-task-key"
        || name === "data-tex"
      ) {
        element.removeAttribute(attribute.name);
        continue;
      }
      if (attribute.value.trimStart().toLowerCase().startsWith("javascript:")) {
        element.removeAttribute(attribute.name);
      }
    }
    element.classList.remove("mm-editable-cell");
  }
  for (const className of HTML_SNAPSHOT_CHROME_CLASSES) {
    cloneRoot.classList.remove(className);
    cloneRoot.querySelectorAll(`.${className}`).forEach(element => element.classList.remove(className));
  }
  cloneRoot.querySelectorAll<HTMLInputElement>("input.mm-task-checkbox").forEach(checkbox => {
    checkbox.disabled = true;
  });
}

function isValidSnapshotDataUri(value: string): boolean {
  const trimmed = value.trim();
  if (!trimmed.toLowerCase().startsWith("data:") || /[\r\n]/u.test(trimmed)) {
    return false;
  }
  const comma = trimmed.indexOf(",", 5);
  return comma >= 5 && comma < trimmed.length - 1;
}

function requireSnapshotResourceUrl(value: string | null, label: string): void {
  const trimmed = value?.trim() ?? "";
  if (trimmed.startsWith("#")) {
    return;
  }
  if (!isValidSnapshotDataUri(trimmed)) {
    throw htmlSnapshotError(
      "HTMLX-RESOURCE-NOT-DATA-URI",
      `${label} must be a non-empty data URI or fragment`,
    );
  }
}

function collectSnapshotSrcsetUrls(value: string): string[] {
  const urls: string[] = [];
  let index = 0;
  while (index < value.length) {
    while (index < value.length && /[\s,]/u.test(value[index] ?? "")) index++;
    if (index >= value.length) break;

    const start = index;
    if (value.slice(index, index + 5).toLowerCase() === "data:") {
      const dataComma = value.indexOf(",", index + 5);
      if (dataComma < 0) {
        urls.push(value.slice(start).trim());
        break;
      }
      index = dataComma + 1;
      while (index < value.length && !/\s/u.test(value[index] ?? "")) index++;
    } else {
      while (index < value.length && !/[\s,]/u.test(value[index] ?? "")) index++;
    }
    urls.push(value.slice(start, index));

    while (index < value.length && value[index] !== ",") index++;
    if (value[index] === ",") index++;
  }
  return urls;
}

function validateSnapshotCssResources(css: string, label: string): void {
  if (/@import\b/iu.test(css)) {
    throw htmlSnapshotError(
      "HTMLX-RESOURCE-NOT-DATA-URI",
      `${label} contains an external CSS import`,
    );
  }

  HTML_SNAPSHOT_CSS_URL.lastIndex = 0;
  for (const match of css.matchAll(HTML_SNAPSHOT_CSS_URL)) {
    requireSnapshotResourceUrl(match[2] ?? match[3] ?? "", `${label} CSS url()`);
  }

  HTML_SNAPSHOT_FONT_FACE.lastIndex = 0;
  for (const match of css.matchAll(HTML_SNAPSHOT_FONT_FACE)) {
    const fontFace = match[1] ?? "";
    const source = /(?:^|;)\s*src\s*:\s*([^;}]+)/iu.exec(fontFace)?.[1] ?? "";
    if (source.length === 0 || /\blocal\s*\(/iu.test(source) || !/\burl\s*\(/iu.test(source)) {
      throw htmlSnapshotError(
        "HTMLX-RESOURCE-NOT-DATA-URI",
        `${label} @font-face src must contain only data URI URLs`,
      );
    }
  }
}

function validateSnapshotResources(cloneRoot: HTMLElement): void {
  cloneRoot.querySelectorAll<HTMLImageElement>("img").forEach((image, index) => {
    requireSnapshotResourceUrl(image.getAttribute("src"), `img[${index}].src`);
    const srcset = image.getAttribute("srcset");
    if (srcset !== null) {
      const candidates = collectSnapshotSrcsetUrls(srcset);
      if (candidates.length === 0) {
        requireSnapshotResourceUrl("", `img[${index}].srcset`);
      }
      candidates.forEach((url, candidate) => {
        requireSnapshotResourceUrl(url, `img[${index}].srcset[${candidate}]`);
      });
    }
  });
  cloneRoot.querySelectorAll<HTMLSourceElement>("source[srcset]").forEach((source, index) => {
    const candidates = collectSnapshotSrcsetUrls(source.getAttribute("srcset") ?? "");
    if (candidates.length === 0) {
      requireSnapshotResourceUrl("", `source[${index}].srcset`);
    }
    candidates.forEach((url, candidate) => {
      requireSnapshotResourceUrl(url, `source[${index}].srcset[${candidate}]`);
    });
  });
  cloneRoot.querySelectorAll<HTMLElement>("input[type='image']").forEach((input, index) => {
    requireSnapshotResourceUrl(input.getAttribute("src"), `input[type=image][${index}].src`);
  });
  cloneRoot.querySelectorAll<SVGElement>("svg image").forEach((image, index) => {
    requireSnapshotResourceUrl(
      image.getAttribute("href") ?? image.getAttribute("xlink:href"),
      `svg image[${index}].href`,
    );
  });
  cloneRoot.querySelectorAll<HTMLStyleElement>("style").forEach((style, index) => {
    validateSnapshotCssResources(style.textContent ?? "", `style[${index}]`);
  });
  cloneRoot.querySelectorAll<HTMLElement>("[style]").forEach((element, index) => {
    validateSnapshotCssResources(element.getAttribute("style") ?? "", `inline style[${index}]`);
  });
}

function assertSnapshotCleanup(cloneRoot: HTMLElement): void {
  const forbidden = [
    HTML_SNAPSHOT_ACTIVE_SELECTOR,
    ...HTML_SNAPSHOT_CHROME_SELECTORS,
    "[contenteditable]",
    ".mm-editable-cell",
    "[data-task-line]",
    "[data-task-key]",
    "[onabort], [onblur], [onchange], [onclick], [onerror], [onfocus], [oninput], [onload], [onmouseover], [onsubmit]",
  ].join(", ");
  if (cloneRoot.matches(forbidden) || cloneRoot.querySelector(forbidden) !== null) {
    throw htmlSnapshotError("HTMLX-CLEANUP-CONTRACT", "active, chrome, or edit hooks remain");
  }
  const attributes = [cloneRoot, ...Array.from(cloneRoot.querySelectorAll("*"))]
    .flatMap(element => Array.from(element.attributes));
  if (attributes.some(attribute => attribute.name.toLowerCase().startsWith("data-mm-"))) {
    throw htmlSnapshotError("HTMLX-CLEANUP-CONTRACT", "data-mm hook remains");
  }
  if (attributes.some(attribute => attribute.value.trimStart().toLowerCase().startsWith("javascript:"))) {
    throw htmlSnapshotError("HTMLX-CLEANUP-CONTRACT", "javascript URL remains");
  }
}

// In the app the Avalonia host draws its own scrollbar overlay and the CSS hides
// the native one (html { scrollbar-width: none } + ::-webkit-scrollbar { display:
// none }) and drives scroll host-side. A saved file opened in a plain browser has
// no host overlay, so restore native scrolling + a visible native scrollbar. The
// document-scroll `off` attribute is already stripped by removeSnapshotChrome (it
// is a data-mm-* hook), so no overflow:hidden rule applies; this only re-shows the
// scrollbar. Injected AFTER assertSnapshotCleanup so the cleanup contract (which
// forbids data-mm-* hooks) is validated on the untouched clone first.
function enableStandaloneScrollbar(cloneRoot: HTMLElement): void {
  const head = cloneRoot.querySelector("head");
  if (!head) {
    return;
  }
  const style = cloneRoot.ownerDocument.createElement("style");
  style.textContent =
    "html{overflow-y:auto!important;scrollbar-width:auto!important}"
    + "html::-webkit-scrollbar{display:block!important;width:14px;height:14px}"
    + "html::-webkit-scrollbar-thumb{background:rgba(128,128,128,.45);border-radius:7px}"
    + "html::-webkit-scrollbar-track{background:transparent}";
  head.appendChild(style);
}

function captureRenderedHtmlSnapshot(source: Document): string {
  const liveRoot = source.documentElement;
  if (!liveRoot) {
    throw htmlSnapshotError("HTMLX-CLEANUP-CONTRACT", "document element is unavailable");
  }

  let cloneRoot: HTMLElement;
  try {
    cloneRoot = liveRoot.cloneNode(true) as HTMLElement;
  } catch (reason) {
    const detail = reason instanceof Error ? reason.message : String(reason);
    throw htmlSnapshotError("HTMLX-CLEANUP-CONTRACT", detail || "document clone failed");
  }
  if (source.documentElement !== liveRoot) {
    throw htmlSnapshotError("HTMLX-DOCUMENT-CHANGED", "document changed while cloning");
  }

  try {
    copySnapshotFontPreference(liveRoot, cloneRoot);
    removeSnapshotChrome(cloneRoot);
    validateSnapshotResources(cloneRoot);
    assertSnapshotCleanup(cloneRoot);
    enableStandaloneScrollbar(cloneRoot);
  } catch (reason) {
    if (reason instanceof HtmlSnapshotError) throw reason;
    throw htmlSnapshotError("HTMLX-CLEANUP-CONTRACT", describeHtmlSnapshotFailure(reason));
  }
  if (source.documentElement !== liveRoot) {
    throw htmlSnapshotError("HTMLX-DOCUMENT-CHANGED", "document changed before serialization");
  }

  let serialized: string;
  try {
    serialized = cloneRoot.outerHTML;
  } catch (reason) {
    const detail = reason instanceof Error ? reason.message : String(reason);
    throw htmlSnapshotError("HTMLX-SERIALIZATION", detail || "DOM serialization failed");
  }
  if (serialized.length === 0) {
    throw htmlSnapshotError("HTMLX-SERIALIZATION", "DOM serialization returned an empty document");
  }
  return HTML_SNAPSHOT_DOCTYPE + serialized;
}

function handleCaptureRenderedHtml(
  message: Extract<HostMessage, { type: "capture-rendered-html" }>,
): void {
  if (typeof message.requestId !== "string" || message.requestId.trim().length === 0) {
    return;
  }
  if (!viewerChromeEnabled) {
    postHostMessage({
      type: "rendered-html-failed",
      requestId: message.requestId,
      reason: "HTMLX-NOT-READ-MODE: rendered HTML capture requires ViewerHost read mode",
    });
    return;
  }

  const identity = documentIdentity;
  try {
    const html = captureRenderedHtmlSnapshot(document);
    if (documentIdentity !== identity) {
      throw htmlSnapshotError("HTMLX-DOCUMENT-CHANGED", "document changed before capture settled");
    }
    postHostMessage({ type: "rendered-html-captured", requestId: message.requestId, html });
  } catch (reason) {
    postHostMessage({
      type: "rendered-html-failed",
      requestId: message.requestId,
      reason: describeHtmlSnapshotFailure(reason),
    });
  }
}

// `armWarmup` defaults to true so both fresh-path callers keep the exact
// behaviour they had. Only the cache-restore path passes false, because on that
// path this function runs in the same task as the DOM attach — see
// allowDocumentWarmup for why arming there lands before first paint.
function postPostReadyEnhancementsComplete(
  renderId: number | undefined,
  hasMermaid: boolean | undefined,
  hasHljs: boolean | undefined,
  armWarmup = true
): void {
  postReadyEnhancementsCompleted = true;
  if (armWarmup) {
    allowDocumentWarmup();
  }
  const message: RendererMessage = {
    type: "post-ready-enhancements-complete",
    hasMermaid: hasMermaid === true,
    hasHljs: hasHljs === true
  };
  if (renderId !== undefined) {
    message.renderId = renderId;
  }
  postHostMessage(message);
}

function hasMermaidNodes(): boolean {
  return document.querySelector("pre.mm-mermaid") !== null;
}

function scheduleThemeMermaidRefresh(theme: RendererTheme): void {
  const identity = documentIdentity;
  if (!isNormalMermaidOwner(identity)) return;
  const generation = ++themeMermaidRefreshGeneration;
  ++mermaidRenderGeneration;
  if (themeMermaidRefreshTimer !== undefined) {
    window.clearTimeout(themeMermaidRefreshTimer);
    themeMermaidRefreshTimer = undefined;
  }

  if (!hostWindow.mermaid || !hasMermaidNodes()) {
    postPerfMark("mm-theme-mermaid-refresh-skipped", {
      theme,
      reason: hostWindow.mermaid ? "no-mermaid-nodes" : "no-mermaid-api"
    });
    return;
  }

  postPerfMark("mm-theme-mermaid-refresh-scheduled", {
    theme,
    delayMs: THEME_MERMAID_REFRESH_DELAY_MS
  });
  themeMermaidRefreshTimer = window.setTimeout(() => {
    if (!isNormalMermaidOwner(identity)) return;
    themeMermaidRefreshTimer = undefined;
    if (generation !== themeMermaidRefreshGeneration) {
      return;
    }

    postPerfMark("mm-theme-mermaid-refresh-start", { theme });
    void renderMermaid().finally(() => {
      if (generation === themeMermaidRefreshGeneration) {
        postPerfMark("mm-theme-mermaid-refresh-end", { theme });
      }
    });
  }, THEME_MERMAID_REFRESH_DELAY_MS);
}

function appendProgressiveDocumentHtml(message: Extract<HostMessage, { type: "append-document" }>): void {
  if (
    message.renderId !== undefined
    && currentDocumentRenderId !== null
    && message.renderId !== currentDocumentRenderId
  ) {
    postPerfMark("mm-progressive-append-stale", {
      renderId: message.renderId,
      currentRenderId: currentDocumentRenderId
    });
    return;
  }

  const isFinal = message.isFinal !== false;
  const main = document.querySelector<HTMLElement>("main.mm-document");
  if (!main) {
    if (isFinal) completeProgressiveAppend();
    return;
  }

  if (message.html.length > 0) {
    postPerfMark("mm-progressive-append-start", {
      htmlLength: message.html.length,
      renderId: message.renderId ?? null,
      isFinal
    });
    const template = document.createElement("template");
    template.innerHTML = message.html;
    if (message.hasHljs !== false) {
      renderCodeBlocks(template.content);
    }

    main.append(template.content);
    invalidateTopVisibleBlockIndexCache();
    ensureDocumentWarmup();
  }

  if (!isFinal) {
    postPerfMark("mm-progressive-append-end", {
      htmlLength: message.html.length,
      renderId: message.renderId ?? null,
      isFinal: false
    });
    return;
  }

  if (typeof message.cacheKey === "string" && message.cacheKey.length > 0) {
    setCurrentProcessedDocumentCacheKey(message.cacheKey);
  }

  ensureChromeNodes(false, { refreshMinimap: false });
  // Appended blocks are absent from the anchor cache — invalidate (which also
  // re-asserts a live programmatic line target against the FINAL geometry).
  invalidateSourceLineAnchors();
  postPerfMark("mm-progressive-append-end", {
    htmlLength: message.html.length,
    renderId: message.renderId ?? null,
    isFinal: true
  });
  queueProgressiveMinimapAppendRefresh(message);
  scheduleProgressiveDeferredEnhancements(message);
  completeProgressiveAppend();
}

function postThemeAppliedAfterPaint(theme: RendererTheme, requestId?: number): void {
  if (requestId === undefined || !Number.isFinite(requestId) || requestId <= 0) {
    return;
  }

  const generation = ++themeAppliedAckGeneration;
  let posted = false;
  const postAck = () => {
    if (posted || generation !== themeAppliedAckGeneration) {
      return;
    }

    posted = true;
    postHostMessage({ type: "theme-applied", theme, requestId });
  };

  window.requestAnimationFrame(() => window.requestAnimationFrame(postAck));
  window.setTimeout(postAck, THEME_APPLIED_ACK_FALLBACK_MS);
}

function handleThemeChange(theme: RendererTheme, requestId?: number): void {
  postPerfMark("mm-theme-change-start", { theme });
  applyTheme(theme);
  initMermaidWithTheme(theme);
  postPerfMark("mm-theme-change-applied", { theme });
  postThemeAppliedAfterPaint(theme, requestId);
  scheduleThemeMermaidRefresh(theme);
}

function getScrollState(): { scrollTop: number; scrollHeight: number; clientHeight: number } {
  const root = document.scrollingElement ?? document.documentElement;
  return {
    scrollTop: root.scrollTop,
    scrollHeight: root.scrollHeight,
    clientHeight: root.clientHeight
  };
}

function invalidateTopVisibleBlockIndexCache(): void {
  liveDocumentBlockElements = [];
  liveDocumentBlockElementIndex = createBlockElementIndex([]);
  liveDocumentBlockElementsStale = true;
  // A changed block set (progressive append, lazy Mermaid svg host insertion)
  // may add a new unwarmed top-level block; re-kick the warm-up so it is not
  // left permanently unwarmed (white on drag). No-op unless warmupAllowed.
  ensureDocumentWarmup();
}

function refreshTopVisibleBlockIndexCache(): void {
  liveDocumentBlockElements = collectLiveDocumentBlockElements(document);
  liveDocumentBlockElementIndex = createBlockElementIndex(liveDocumentBlockElements);
  liveDocumentBlockElementsStale = false;
}

function getLiveDocumentBlockElements(): readonly HTMLElement[] {
  if (liveDocumentBlockElementsStale) {
    refreshTopVisibleBlockIndexCache();
  }
  return liveDocumentBlockElements;
}

function getLiveDocumentBlockElementIndex(): BlockElementIndex {
  if (liveDocumentBlockElementsStale) {
    refreshTopVisibleBlockIndexCache();
  }
  return liveDocumentBlockElementIndex;
}

// The top visible block: the first element with data-mm-block-index whose
// bottom edge is below the viewport's top. Returns null if no annotated
// block exists yet (before first render, or document without blocks).
function findTopVisibleBlockIndex(): number | null {
  const root = document.scrollingElement ?? document.documentElement;
  return findTopVisibleBlockIndexFromBlocks(getLiveDocumentBlockElements(), root.scrollTop);
}

function findBottomVisibleBlockIndex(): number | null {
  const root = document.scrollingElement ?? document.documentElement;
  return findTopVisibleBlockIndexFromBlocks(
    getLiveDocumentBlockElements(),
    root.scrollTop + root.clientHeight
  );
}

function postScrollMessage(
  renderId: number | null | undefined,
  scrollTop: number,
  scrollHeight: number,
  clientHeight: number,
  topBlockIndex: number | null,
): void {
  const stampedRenderId = renderId ?? 0;
  if (!Number.isFinite(stampedRenderId)) {
    return;
  }

  postHostMessage({ type: "scroll", scrollTop, scrollHeight, clientHeight, topBlockIndex, renderId: stampedRenderId });
}

function postScroll(renderId: number | null = currentDocumentRenderId, suppressed = false): CachedLayoutState | null {
  if (suppressed) {
    minimapDragSuppressedScrollFrames++;
    // Still publish the scroll POSITION so the host scrollbar overlay tracks the
    // minimap-drag live (it positions its thumb from scrollTop/scrollHeight/
    // clientHeight). Only the heavy per-frame work (block-index searches + math
    // window update) stays suppressed; those recompute on the final unsuppressed
    // postScroll at drag end.
    const draggedScrollState = getScrollState();
    postScrollMessage(renderId, draggedScrollState.scrollTop, draggedScrollState.scrollHeight, draggedScrollState.clientHeight, lastKnownLayoutState?.topBlockIndex ?? null);
    return null;
  }

  const scrollState = getScrollState();
  const topBlockIndex = findTopVisibleBlockIndex();
  const bottomBlockIndex = findBottomVisibleBlockIndex();
  currentController?.updateMathObservationWindow?.(topBlockIndex, "scroll", bottomBlockIndex);
  const topBlockOffsetPx = topBlockOffsetForIndex(topBlockIndex, scrollState.scrollTop);
  const layoutState = { ...scrollState, topBlockIndex, topBlockOffsetPx };
  lastKnownLayoutState = layoutState;
  recordScrollIpc();
  // Explicit field list (no spread of layoutState): layoutState is a
  // CachedLayoutState carrying `topBlockOffsetPx`, which is renderer-internal
  // cached-restore state and NOT a declared key of the `scroll` wire message.
  // Spreading it leaked topBlockOffsetPx onto the wire (DRIFT-2). List the four
  // declared fields explicitly — the same shape the other scroll post sites use.
  postScrollMessage(renderId, layoutState.scrollTop, layoutState.scrollHeight, layoutState.clientHeight, layoutState.topBlockIndex);
  if (minimapDragFinalFlushPending) {
    minimapDragFinalFlushPending = false;
    emitMinimapDragSuppressPerfMark("mm-minimap-drag-suppress-end", {
      suppressedScrollFrames: minimapDragSuppressedScrollFrames,
      intermediateHeavyUpdates: 0,
      finalHeavyUpdates: 1,
      finalScrollTop: layoutState.scrollTop,
    });
  }
  return layoutState;
}

function refreshSourceLineAnchors(): void {
  sourceLineAnchors = readSourceLineAnchors(document);
}

function scrollToSourceLine(sourceLine: number): void {
  if (!Number.isFinite(sourceLine) || sourceLine < 0) {
    return;
  }

  if (sourceLineAnchors.length === 0) {
    refreshSourceLineAnchors();
  }

  const scrollTop = findScrollTopForSourceLine(sourceLineAnchors, sourceLine);
  if (scrollTop === null) {
    return;
  }

  pendingSourceLineTarget = sourceLine;
  suppressPreviewSourceLinePost();
  // ONE sync contract: place the target line at the same 38%-viewport anchor
  // the read side samples (window.scrollY + getViewportAnchorY()). Writing the
  // line to the viewport TOP while reading it at 38% made the two panes settle
  // on different chunks by exactly the anchor offset.
  window.scrollTo({
    left: 0,
    top: Math.max(0, scrollTop - getViewportAnchorY()),
    behavior: "instant" as ScrollBehavior
  });
}

// Anchor positions are measured lazily and cached; every layout-affecting pass
// (math/mermaid inflation, resize, fonts) must invalidate so the next lookup
// re-reads REAL geometry — positions never come from stale or estimated
// heights (the reload-viewport contract philosophy).
function invalidateSourceLineAnchors(): void {
  sourceLineAnchors = [];
  // Geometry changed under a live programmatic target: re-assert it so the
  // target line returns to the anchor with FRESH measurements (idempotent —
  // re-suppresses its own echo; a real user scroll cleared the target).
  if (pendingSourceLineTarget !== null) {
    const target = pendingSourceLineTarget;
    window.requestAnimationFrame(() => {
      if (pendingSourceLineTarget === target) {
        scrollToSourceLine(target);
      }
    });
  }
}

function suppressPreviewSourceLinePost(): void {
  const sequence = ++suppressPreviewSourceLineSequence;
  suppressPreviewSourceLineEmit = true;
  window.requestAnimationFrame(() => {
    window.requestAnimationFrame(() => {
      if (sequence === suppressPreviewSourceLineSequence) {
        suppressPreviewSourceLineEmit = false;
      }
    });
  });
}

function queuePreviewSourceLinePost(): void {
  if (isMinimapPanningDrag()
    || suppressPreviewSourceLineEmit
    || !documentScrollEnabled
    || previewSourceLineFrameRequested) {
    return;
  }

  previewSourceLineFrameRequested = true;
  window.requestAnimationFrame(() => {
    previewSourceLineFrameRequested = false;
    if (isMinimapPanningDrag() || suppressPreviewSourceLineEmit || !documentScrollEnabled) {
      return;
    }

    // A scroll surviving the suppress window is REAL user scroll: the user
    // takes over, the programmatic line target dies.
    pendingSourceLineTarget = null;

    if (sourceLineAnchors.length === 0) {
      refreshSourceLineAnchors();
    }

    const sourceLine = findSourceLineAtDocumentY(
      sourceLineAnchors,
      window.scrollY + getViewportAnchorY());
    if (sourceLine === null || sourceLine === lastPostedPreviewSourceLine) {
      return;
    }

    lastPostedPreviewSourceLine = sourceLine;
    postHostMessage({ type: "preview-source-line", sourceLine });
  });
}

function getViewportAnchorY(): number {
  const viewportHeight = Math.max(0, window.innerHeight);
  if (viewportHeight <= 0) {
    return 24;
  }

  if (viewportHeight <= 48) {
    return viewportHeight * 0.5;
  }

  return Math.max(24, Math.min(viewportHeight * 0.38, viewportHeight - 24));
}

function topBlockOffsetForIndex(index: number | null, scrollTop: number): number | null {
  if (index === null) {
    return null;
  }
  const el = getLiveDocumentBlockElementIndex().elementsByBlockIndex.get(index);
  // Viewport-top of the block via the same offsetTop mechanism findTopVisibleBlockIndex
  // already runs this frame (no NEW forced layout, no getBoundingClientRect on the hot path).
  return el ? Math.round(blockDocumentTop(el) - scrollTop) : null;
}

function postLayoutReady(renderId: number | null): void {
  try {
    const scrollState = getScrollState();
    const topBlockIndex = findTopVisibleBlockIndex();
    lastKnownLayoutState = { ...scrollState, topBlockIndex, topBlockOffsetPx: topBlockOffsetForIndex(topBlockIndex, scrollState.scrollTop) };
    recordScrollIpc();
    postScrollMessage(renderId, scrollState.scrollTop, scrollState.scrollHeight, scrollState.clientHeight, topBlockIndex);
    postHostMessage({
      type: "layout-ready",
      scrollTop: scrollState.scrollTop,
      scrollHeight: scrollState.scrollHeight,
      clientHeight: scrollState.clientHeight,
      renderId
    });
    // Layout the observer needs now exists — settle any cached-headings rebuild debt here, at the
    // deterministic readiness point (NOT via flushPostLayoutReadyWork: that queue is timer-backed).
    rebuildPendingCachedActiveHeadingObserver();
    postPerfMark("mm-layout-ready");
    flushPostLayoutReadyWork();
  } catch (error) {
    postPerfMark("mm-layout-ready-post-error", {
      message: error instanceof Error ? error.message : String(error),
    });
    throw error;
  }
}

function postCachedLayoutReady(renderId: number | null | undefined): void {
  const capturedRenderId = renderId ?? 0;
  const cachedLayoutState = restoredCachedLayoutState;
  restoredCachedLayoutState = null;
  let layoutState: CachedLayoutState;
  if (cachedLayoutState !== null) {
    layoutState = { ...cachedLayoutState };
  } else {
    const freshScrollState = getScrollState();
    const freshTopBlockIndex = findTopVisibleBlockIndex();
    layoutState = { ...freshScrollState, topBlockIndex: freshTopBlockIndex, topBlockOffsetPx: topBlockOffsetForIndex(freshTopBlockIndex, freshScrollState.scrollTop) };
  }
  lastKnownLayoutState = { ...layoutState };
  recordScrollIpc();
  postScrollMessage(capturedRenderId, layoutState.scrollTop, layoutState.scrollHeight, layoutState.clientHeight, layoutState.topBlockIndex);
  // DIAGNOSTIC boundary, block A — the LAST renderer statement before the
  // layout-ready the host stamps as `ipc-layout-ready`. Whatever remains
  // between this mark and that host line is the renderer→host hop itself, not
  // renderer work. `cachedState` says whether the layout state came from the
  // cache or was recomputed here, i.e. whether the getScrollState +
  // findTopVisibleBlockIndex pair above ran at all.
  postPerfMark("mm-restore-layout-ready-pre-post", {
    renderId: capturedRenderId,
    cachedState: cachedLayoutState !== null,
    t: perfMarkTime(),
  });
  postHostMessage({
    type: "layout-ready",
    scrollTop: layoutState.scrollTop,
    scrollHeight: layoutState.scrollHeight,
    clientHeight: layoutState.clientHeight,
    cached: true,
    renderId: capturedRenderId
  });
  // The SECOND readiness exit: a fully-rendered cache hit never reaches scheduleLayoutReady, so
  // hooking only that one would leave this path's observer permanently disconnected.
  rebuildPendingCachedActiveHeadingObserver();
  postPerfMark("mm-layout-ready", { cached: true });
  flushPostLayoutReadyWork();
  if (cachedLayoutState !== null) {
    queueCachedGeometryRefresh(cachedLayoutState.topBlockIndex, renderId);
  }
}

function queueCachedGeometryRefresh(_previousTopBlockIndex: number | null, renderId: number | null | undefined): void {
  const cacheKey = currentDocumentCacheKey;
  window.clearTimeout(cachedGeometryRefreshTimer);
  cachedGeometryRefreshTimer = window.setTimeout(() => {
    cachedGeometryRefreshTimer = undefined;
    if (cacheKey !== currentDocumentCacheKey) {
      return;
    }

    const scrollState = getScrollState();
    const freshTopBlockIndex = findTopVisibleBlockIndex();
    const layoutState = { ...scrollState, topBlockIndex: freshTopBlockIndex, topBlockOffsetPx: topBlockOffsetForIndex(freshTopBlockIndex, scrollState.scrollTop) };
    lastKnownLayoutState = { ...layoutState };
    recordScrollIpc();
    postScrollMessage(renderId, layoutState.scrollTop, layoutState.scrollHeight, layoutState.clientHeight, layoutState.topBlockIndex);
  }, 180);
}

function flushPostLayoutReadyWork(): void {
  if (postLayoutReadyWorkQueue.length === 0) {
    return;
  }

  const flushGeneration = layoutReadyGeneration;
  const workItems = postLayoutReadyWorkQueue.filter(item => item.generation === flushGeneration);
  postLayoutReadyWorkQueue = postLayoutReadyWorkQueue.filter(item => item.generation !== flushGeneration);
  const delayMs = viewerChromeEnabled ? 0 : POST_LAYOUT_READY_EDIT_PREVIEW_DELAY_MS;
  if (delayMs > 0) {
    postPerfMark("post-ready-enhancements-deferred", { delayMs, viewerChromeEnabled });
  }
  window.setTimeout(() => {
    if (flushGeneration !== layoutReadyGeneration) {
      return;
    }

    for (const item of workItems) {
      item.work();
    }
  }, delayMs);
}

function restoreCachedScrollPosition(): void {
  const layoutState = restoredCachedLayoutState ?? lastKnownLayoutState;
  // A3: restore by BLOCK anchor + intra-block offset (drift-immune same-frame pair), not raw
  // scrollTop. Raw scrollTop is re-captured post-settle by queueCachedGeometryRefresh after
  // Chromium scroll-anchoring drift, which then compounds forward across tab returns.
  if (layoutState.topBlockIndex !== null) {
    const target = getLiveDocumentBlockElementIndex().elementsByBlockIndex.get(layoutState.topBlockIndex)
      ?? document.querySelector<HTMLElement>(liveBlockSelectorForIndex(layoutState.topBlockIndex));
    if (target && target.isConnected) {
      // Realize the block, then set scrollTop to its LIVE document top minus the captured intra-block
      // offset in a SINGLE clamp. Using the block's own doc-top (not scrollIntoView's already-clamped
      // result) makes a bottom-edge anchor (docTop > maxScroll) restore the exact saved position
      // instead of the doubly-clamped M - offset.
      target.scrollIntoView({ block: "start", behavior: "instant" as ScrollBehavior });
      const offset = layoutState.topBlockOffsetPx ?? 0;
      window.scrollTo({ left: 0, top: blockDocumentTop(target) - offset, behavior: "instant" as ScrollBehavior });
      return;
    }
  }
  window.scrollTo({
    left: 0,
    top: layoutState.scrollTop,
    behavior: "instant" as ScrollBehavior,
  });
}

// `renderId` is REQUIRED: every caller must hand over the render this layout-ready belongs to.
// Reading the global here instead let a SUPERSEDED in-flight pipeline stamp the NEWER
// currentDocumentRenderId — a restore-only cache-miss advances the global and returns without
// bumping the pipeline generation, so the stale pipeline's isCurrent guard stays true and, once its
// math wait resolves, it posts. Stamped with the new id, the host gate accepted it and revealed the
// new document with the OLD render's scroll/layout. Stamping the render's own id makes that gate
// reject it, which is what the gate was for. Keeping an optional global fallback here would leave
// exactly that footgun reachable, so the compiler enforces the hand-off.
function scheduleLayoutReady(skipFrameWait: boolean, renderId: number | null): void {
  const generation = ++layoutReadyGeneration;
  const scheduledRenderId = renderId;
  let completed = false;
  let posted = false;
  let frameFallbackTimer: number | undefined;
  if (layoutReadyTimer !== undefined) {
    window.clearTimeout(layoutReadyTimer);
  }

  const post = (path: "skip-frame-wait" | "raf" | "frame-fallback") => {
    if (posted || generation !== layoutReadyGeneration) {
      return;
    }

    posted = true;
    if (frameFallbackTimer !== undefined) {
      window.clearTimeout(frameFallbackTimer);
      frameFallbackTimer = undefined;
    }

    if (path === "frame-fallback") {
      postPerfMark("mm-layout-ready-frame-fallback", { generation });
    }
    postLayoutReady(scheduledRenderId);
  };

  const complete = () => {
    if (completed || generation !== layoutReadyGeneration) {
      return;
    }

    completed = true;
    if (layoutReadyTimer !== undefined) {
      window.clearTimeout(layoutReadyTimer);
      layoutReadyTimer = undefined;
    }

    if (skipFrameWait) {
      postPerfMark("mm-layout-ready-frame-wait-skipped");
      post("skip-frame-wait");
      return;
    }

    // WebView2 may throttle requestAnimationFrame while the native child is
    // hidden behind the startup/document reveal gate. The host is waiting for
    // layout-ready before revealing that child, so a pure rAF wait can deadlock
    // until the host's 15s fallback. Keep the two-rAF paint path when frames
    // flow, but guarantee readiness from a short timer when they do not.
    frameFallbackTimer = window.setTimeout(() => {
      post("frame-fallback");
    }, 120);
    window.requestAnimationFrame(() => {
      window.requestAnimationFrame(() => {
        if (generation === layoutReadyGeneration) {
          post("raf");
        } else {
          postPerfMark("mm-layout-ready-frame-stale", { generation, current: layoutReadyGeneration });
        }
      });
    });
  };

  layoutReadyTimer = window.setTimeout(complete, 250);
  document.fonts?.ready.then(complete).catch(complete);
}

function readRootPixelVariable(name: string, fallback: number): number {
  const raw = getComputedStyle(document.documentElement).getPropertyValue(name);
  const parsed = Number.parseFloat(raw);
  return Number.isFinite(parsed) && parsed > 0 ? parsed : fallback;
}

function readPixelValue(value: string | null | undefined): number {
  const parsed = Number.parseFloat(value ?? "");
  return Number.isFinite(parsed) && parsed > 0 ? parsed : 0;
}

// THE DECLARATION SITE of --mm-document-max-width, and its single owner. Every
// runtime read and write of the property goes through this pair; no caller names
// the element itself.
//
// The property is declared on the LIVE document root (`body > main.mm-document`)
// rather than on document.documentElement, because that element is its ONLY
// consumer. Three rules read it and all three select the live root: renderer.css:370
// (`.mm-document`), renderer.css:375-378 (`body.mm-has-minimap .mm-document`), and
// the print rule at renderer.css:94-101 (`body > main.mm-document`). A var() is
// substituted from the computed value on the element the rule matched, so all three
// resolve from this inline declaration.
//
// WHY IT MOVED. --mm-document-max-width is an UNREGISTERED custom property, so
// mutating it on an element rewrites the inherited-variable map that every
// descendant's ComputedStyle carries. The multiplier is INHERITANCE, not var()
// usage: an element that never reads the variable is walked anyway. Chromium
// third_party/blink/renderer/core/style/computed_style.cc,
// ComputeDifferenceIgnoringInheritedFirstLineStyle, returns kInherited or
// kIndependentInherited when inherited variables differ, and computed_style.h
// documents the latter as "Inherited properties are different which means we need
// to recalc style for children" — both branches descend into children. The natural
// assumption is the opposite, and that assumption is what kept this cost invisible.
//
// On a heavy document the DOM is two same-sized halves, the live document and the
// minimap's 1:1 clone of it, so a write on the root dirtied both. Measured on the
// live application via CDP: one write cost 247,599 element recalcs in 3 passes from
// the root against 123,793 in 1 pass from here — 123,806 fewer elements, exactly
// 50.0% — with the clone's computed max-width unchanged.
//
// The clone consequently STOPS following this property, which is deliberate and is
// not left to silence. Its wrap is governed by minimapContent.style.width, which
// updateMinimapViewportCore writes on every viewport update through both of its
// branches, and cloneDocumentForMinimap pins the clone's own max-width to `none` so
// nothing else can bind it. Both halves are pinned by
// vitest/documentMaxWidthDeclaration.test.ts: if a future change stops writing that
// width, the clone's wrap loses its governor and the suite goes red rather than
// shipping a silently mis-wrapped minimap.
function readDocumentMaxWidthDeclaration(): string {
  return resolveLiveDocumentRoot(document)?.style.getPropertyValue("--mm-document-max-width") ?? "";
}

function writeDocumentMaxWidthDeclaration(maxWidthPx: number): void {
  resolveLiveDocumentRoot(document)?.style.setProperty("--mm-document-max-width", `${maxWidthPx}px`);
}

function ensureWidthHandle(): void {
  if (widthHandleRoot) {
    return;
  }

  widthHandleRoot = document.createElement("div");
  widthHandleRoot.className = WIDTH_HANDLE_CLASS;
  widthHandleRoot.hidden = true;
  widthHandleRoot.setAttribute("aria-hidden", "true");

  const track = document.createElement("div");
  track.className = "mm-width-handle-track";

  widthHandleRoot.append(track);
  document.body.append(widthHandleRoot);
  widthHandleRoot.addEventListener("pointerdown", handleWidthHandlePointerDown);
  widthHandleRoot.addEventListener("pointermove", handleWidthHandlePointerMove);
  widthHandleRoot.addEventListener("pointerup", handleWidthHandlePointerUp);
  widthHandleRoot.addEventListener("pointercancel", handleWidthHandlePointerUp);
  widthHandleRoot.addEventListener("lostpointercapture", handleWidthHandlePointerCaptureLost);
  window.addEventListener("pointerup", handleWidthHandlePointerUp, true);
  window.addEventListener("pointercancel", handleWidthHandlePointerUp, true);
  window.addEventListener("blur", cancelWidthHandleDrag);
}

function updateWidthHandlePosition(): void {
  ensureWidthHandle();
  if (!widthHandleRoot) {
    return;
  }

  widthHandleRoot.hidden = !hasReceivedHostPreferences || !viewerChromeEnabled || !hasInitialLayoutSettled;
  if (widthHandleRoot.hidden) {
    return;
  }

  const documentElement = document.querySelector<HTMLElement>(".mm-document");
  if (!documentElement) {
    widthHandleRoot.hidden = true;
    return;
  }

  const hitArea = readRootPixelVariable("--mm-width-handle-hit-area", 24);
  const minimapReservedWidth = getCurrentMinimapReservedWidth();
  const documentRect = documentElement.getBoundingClientRect();
  // Position handle at the right edge of the VISIBLE TEXT COLUMN, not at the
  // .mm-document box.right. With minimap visible, body.mm-has-minimap adds
  // ~168px to padding-right (reserves space for the fixed minimap aside) so
  // box.right is far past where the user sees the readable column end. The
  // handle should sit just past the text — otherwise it floats in dead space
  // mid-document, making the column resize feel disconnected.
  const documentStyle = getComputedStyle(documentElement);
  const documentPaddingRight = Number.parseFloat(documentStyle.paddingRight) || 0;
  const clampedLeft = calculateWidthHandleLeft({
    documentRight: documentRect.right,
    documentPaddingRight,
    hitArea,
    minimapReservedWidth,
    viewportWidth: window.innerWidth,
  });
  widthHandleRoot.style.left = `${Math.round(clampedLeft)}px`;
}

function updateWidthHandlePositionFromCssModel(minimapVisible: boolean): void {
  ensureWidthHandle();
  if (!widthHandleRoot) {
    return;
  }

  widthHandleRoot.hidden = !hasReceivedHostPreferences || !viewerChromeEnabled || !hasInitialLayoutSettled;
  if (widthHandleRoot.hidden) {
    return;
  }

  const documentElement = document.querySelector<HTMLElement>(".mm-document");
  if (!documentElement) {
    widthHandleRoot.hidden = true;
    return;
  }

  const hitArea = readRootPixelVariable("--mm-width-handle-hit-area", 24);
  const basePadding = readRootPixelVariable("--mm-document-base-padding-x", 72);
  const minimapReservedWidth = minimapVisible ? readConfiguredMinimapReservedWidth() : 0;
  const inlineMaxWidth = Number.parseFloat(readDocumentMaxWidthDeclaration());
  const documentMaxWidth = Number.isFinite(inlineMaxWidth) && inlineMaxWidth > 0
    ? inlineMaxWidth
    : (lastAppliedReadingPreferences?.maxWidth ?? readRootPixelVariable("--mm-document-max-width", 820));
  const borderBoxWidth = Math.min(
    Math.max(0, window.innerWidth),
    Math.max(0, documentMaxWidth + minimapReservedWidth)
  );
  const documentRight = (Math.max(0, window.innerWidth) + borderBoxWidth) / 2;
  const clampedLeft = calculateWidthHandleLeft({
    documentRight,
    documentPaddingRight: basePadding + minimapReservedWidth,
    hitArea,
    minimapReservedWidth,
    viewportWidth: window.innerWidth,
  });
  widthHandleRoot.style.left = `${Math.round(clampedLeft)}px`;
}

function readDocumentMaxWidthFromCssModel(): number {
  const inlineMaxWidth = Number.parseFloat(readDocumentMaxWidthDeclaration());
  return Number.isFinite(inlineMaxWidth) && inlineMaxWidth > 0
    ? inlineMaxWidth
    : (lastAppliedReadingPreferences?.maxWidth ?? readRootPixelVariable("--mm-document-max-width", 820));
}

function calculateDocumentContentWidthFromCssModel(minimapVisible: boolean): number {
  const basePadding = readRootPixelVariable("--mm-document-base-padding-x", 72);
  const minimapReservedWidth = minimapVisible ? readConfiguredMinimapReservedWidth() : 0;
  const borderBoxWidth = Math.min(
    Math.max(0, window.innerWidth),
    Math.max(0, readDocumentMaxWidthFromCssModel() + minimapReservedWidth)
  );
  return Math.max(1, borderBoxWidth - basePadding * 2 - minimapReservedWidth);
}

function isPolicyHeavyMinimapDocument(): boolean {
  return isPolicyHeavyMinimapHeight(minimapDocumentHeight);
}

function updateWidthHandlePositionForCurrentLayout(): void {
  if (isPolicyHeavyMinimapDocument()) {
    updateWidthHandlePositionFromCssModel(minimapRoot ? !minimapRoot.hidden : false);
    return;
  }

  updateWidthHandlePosition();
}

function captureWidthHandleDragGeometry(): void {
  if (!widthHandleRoot) {
    widthHandleDragStartLeft = 0;
    widthHandleDragHitArea = 24;
    widthHandleDragMinimapReservedWidth = 0;
    return;
  }

  const inlineLeft = Number.parseFloat(widthHandleRoot.style.left);
  widthHandleDragStartLeft = Number.isFinite(inlineLeft)
    ? inlineLeft
    : widthHandleRoot.getBoundingClientRect().left;
  widthHandleDragHitArea = readRootPixelVariable("--mm-width-handle-hit-area", 24);
  widthHandleDragMinimapReservedWidth = getCurrentMinimapReservedWidth();
}

function updateWidthHandleDragPreviewPosition(previewMaxWidth: number): void {
  if (!widthHandleRoot) {
    return;
  }

  const widthDelta = previewMaxWidth - widthHandleStartMaxWidth;
  const targetLeft = clampWidthHandleLeft({
    candidateLeft: widthHandleDragStartLeft + widthDelta / 2,
    hitArea: widthHandleDragHitArea,
    minimapReservedWidth: widthHandleDragMinimapReservedWidth,
    viewportWidth: window.innerWidth,
  });
  widthHandleRoot.style.transform = `translateX(${Math.round(targetLeft - widthHandleDragStartLeft)}px)`;
}

function postWidthDragMove(): void {
  if (widthDragFrameRequested) {
    return;
  }

  widthDragFrameRequested = true;
  window.requestAnimationFrame(() => {
    widthDragFrameRequested = false;
    widthDragPerfMovePosts++;
    postHostMessage({ type: "width-drag", phase: "move", deltaX: pendingWidthDragDeltaX });
  });
}

function resetWidthDragPerf(startMaxWidth: number): void {
  widthDragPerfStartTime = typeof performance !== "undefined" ? performance.now() : undefined;
  widthDragPerfMoveEvents = 0;
  widthDragPerfMovePosts = 0;
  widthDragPerfApplyFrames = 0;
  widthDragPerfMaxApplyMs = 0;
  widthDragPerfStartMaxWidth = startMaxWidth;
  widthDragPerfLastMaxWidth = startMaxWidth;
}

function completeWidthDragPerf(reason: "end" | "cancel", deltaX: number): void {
  const now = typeof performance !== "undefined" ? performance.now() : undefined;
  const durationMs = widthDragPerfStartTime !== undefined && now !== undefined
    ? Math.max(0, now - widthDragPerfStartTime)
    : 0;
  postPerfMark(`mm-width-drag-${reason}`, {
    durationMs: Number(durationMs.toFixed(1)),
    moveEvents: widthDragPerfMoveEvents,
    movePosts: widthDragPerfMovePosts,
    applyFrames: widthDragPerfApplyFrames,
    maxApplyMs: Number(widthDragPerfMaxApplyMs.toFixed(1)),
    deltaX: Number(deltaX.toFixed(1)),
    startMaxWidth: Number(widthDragPerfStartMaxWidth.toFixed(1)),
    finalMaxWidth: Number(widthDragPerfLastMaxWidth.toFixed(1)),
    minimapVisible: minimapRoot ? !minimapRoot.hidden : false,
    minimapMode,
  });
  widthDragPerfStartTime = undefined;
}

function handleWidthHandlePointerDown(event: PointerEvent): void {
  if (event.button !== 0 || !widthHandleRoot) {
    return;
  }

  widthHandleDragging = true;
  widthHandleStartClientX = event.clientX;
  pendingWidthDragDeltaX = 0;
  // Snapshot current maxWidth for local live-preview during drag. Read from
  // the inline style if set, else fall back to last applied prefs.
  const inlineMaxWidth = parseFloat(readDocumentMaxWidthDeclaration());
  widthHandleStartMaxWidth = Number.isFinite(inlineMaxWidth) && inlineMaxWidth > 0
    ? inlineMaxWidth
    : (lastAppliedReadingPreferences?.maxWidth ?? 720);
  captureWidthHandleDragGeometry();
  resetWidthDragPerf(widthHandleStartMaxWidth);
  postPerfMark("mm-width-drag-start", {
    startMaxWidth: Number(widthHandleStartMaxWidth.toFixed(1)),
    minimapVisible: minimapRoot ? !minimapRoot.hidden : false,
    minimapMode,
  });
  widthHandleRoot.classList.add(WIDTH_HANDLE_DRAGGING_CLASS);
  widthHandleRoot.setPointerCapture(event.pointerId);
  postHostMessage({ type: "width-drag", phase: "start", deltaX: 0 });
  event.preventDefault();
}

function handleWidthHandlePointerMove(event: PointerEvent): void {
  if (!widthHandleDragging) {
    return;
  }

  // Hot path: pointermove fires at native rate (often 120-1000Hz). Calling
  // style.setProperty + getBoundingClientRect synchronously here causes
  // forced sync layout per event, which on heavy formula-dense documents
  // becomes layout-thrashing. Coalesce into a single rAF flush — at most
  // one reflow per animation frame, regardless of pointermove rate.
  widthDragPerfMoveEvents++;
  pendingWidthDragDeltaX = event.clientX - widthHandleStartClientX;
  scheduleWidthDragApply();
  postWidthDragMove();
  event.preventDefault();
}

function scheduleWidthDragApply(): void {
  if (widthDragApplyFrameRequested) {
    return;
  }
  widthDragApplyFrameRequested = true;
  window.requestAnimationFrame(() => {
    widthDragApplyFrameRequested = false;
    if (!widthHandleDragging) {
      return;
    }
    // Live local preview: compute new maxWidth from deltaX and apply directly.
    // Column is center-aligned, so a cursor delta of N px moves each edge by
    // N px (column total grows by 2N). Bypass host round-trip — renderer owns
    // the visual during drag, host gets final value on release.
    // Min mirrors host's clamp (sent via reading-preferences as minMaxWidth);
    // fallback constant matches host's MinManualContentWidth in case the
    // message hasn't arrived yet (drag started before first prefs message).
    const applyStart = typeof performance !== "undefined" ? performance.now() : undefined;
    const previewMaxWidth = Math.max(hostMinMaxWidth, widthHandleStartMaxWidth + 2 * pendingWidthDragDeltaX);
    widthDragPerfLastMaxWidth = previewMaxWidth;
    writeDocumentMaxWidthDeclaration(previewMaxWidth);
    // Keep drag JS under the 100ms budget: do not read .mm-document geometry
    // after changing --mm-document-max-width. That forced Chromium to lay out
    // the heavy document inside this frame. The handle follows the preferred
    // width from the pointerdown snapshot, then pointerup/cancel performs one
    // canonical geometry read to reconcile exact clamped/content-constrained x.
    updateWidthHandleDragPreviewPosition(previewMaxWidth);
    // Do not update the detailed minimap clone on every drag frame. The clone
    // path reads its full scrollHeight, so heavy documents turn a width drag
    // into full-document reflow work. Keep the visible minimap stable during
    // drag and reconcile it once on pointerup/cancel below.
    if (applyStart !== undefined && typeof performance !== "undefined") {
      const duration = Math.max(0, performance.now() - applyStart);
      widthDragPerfMaxApplyMs = Math.max(widthDragPerfMaxApplyMs, duration);
    }
    widthDragPerfApplyFrames++;
  });
}

function handleWidthHandlePointerUp(event: PointerEvent): void {
  if (!widthHandleDragging) {
    return;
  }

  const deltaX = event.clientX - widthHandleStartClientX;
  widthHandleDragging = false;
  widthHandleRoot?.classList.remove(WIDTH_HANDLE_DRAGGING_CLASS);
  if (widthHandleRoot) {
    widthHandleRoot.style.transform = "";
  }
  try {
    widthHandleRoot?.releasePointerCapture(event.pointerId);
  } catch {
    // Pointer capture may already be gone after WebView focus changes.
  }

  // Local preview applied --mm-document-max-width directly during drag,
  // bypassing the reading-preferences path. lastAppliedReadingPreferences
  // still holds the pre-drag value (or last host echo). Sync it to what's
  // actually in the DOM so the next host echo (which compares against the
  // tracked value) sees the true delta and re-applies the host-clamped
  // width. Without this sync: renderer at 200, tracked at 320, host echoes
  // 320, flushPendingReadingPreferences thinks "no change", CSS var stays
  // at 200 while host thinks it's at 320 — handle/document desync.
  if (lastAppliedReadingPreferences !== null) {
    const inlineMaxWidth = parseFloat(readDocumentMaxWidthDeclaration());
    if (Number.isFinite(inlineMaxWidth) && inlineMaxWidth > 0) {
      lastAppliedReadingPreferences = {
        ...lastAppliedReadingPreferences,
        maxWidth: inlineMaxWidth,
      };
    }
  }
  updateWidthHandlePosition();
  // Cheap viewport-only update — no full re-clone. Width drag changes only
  // the document's wrap width, not its CONTENT. The minimap clone has
  // max-width:none and padding:0 — pinned INLINE by cloneDocumentForMinimap, not
  // by renderer.css:723-727, which is outranked for both (see the pin for the
  // specificity); its wrap follows minimapContent.style.width
  // which updateMinimapViewport sets to the now-current source.clientWidth.
  // So the clone re-wraps to match the new source layout automatically — no
  // cloneNode needed. Saves ~50-100ms per drag-end on heavy formula docs.
  queueMinimapViewportUpdate();
  completeWidthDragPerf("end", deltaX);

  postHostMessage({ type: "width-drag", phase: "end", deltaX });
  event.preventDefault();
}

function handleWidthHandlePointerCaptureLost(): void {
  cancelWidthHandleDrag();
}

function cancelWidthHandleDrag(): void {
  if (!widthHandleDragging) {
    return;
  }

  widthHandleDragging = false;
  widthHandleRoot?.classList.remove(WIDTH_HANDLE_DRAGGING_CLASS);
  if (widthHandleRoot) {
    widthHandleRoot.style.transform = "";
  }
  // Same state-sync rationale as handleWidthHandlePointerUp.
  if (lastAppliedReadingPreferences !== null) {
    const inlineMaxWidth = parseFloat(readDocumentMaxWidthDeclaration());
    if (Number.isFinite(inlineMaxWidth) && inlineMaxWidth > 0) {
      lastAppliedReadingPreferences = {
        ...lastAppliedReadingPreferences,
        maxWidth: inlineMaxWidth,
      };
    }
  }
  updateWidthHandlePosition();
  queueMinimapViewportUpdate();
  completeWidthDragPerf("cancel", pendingWidthDragDeltaX);
  postHostMessage({ type: "width-drag", phase: "end", deltaX: pendingWidthDragDeltaX });
}

function ensureMinimap(): void {
  if (minimapRoot) {
    return;
  }

  minimapRoot = document.createElement("aside");
  minimapRoot.className = MINIMAP_CLASS;
  minimapRoot.setAttribute("aria-hidden", "true");

  minimapContent = document.createElement("div");
  minimapContent.className = "mm-minimap-content";

  minimapViewport = document.createElement("div");
  minimapViewport.className = MINIMAP_VIEWPORT_CLASS;

  minimapRoot.append(minimapContent, minimapViewport);
  document.body.append(minimapRoot);
  minimapRoot.addEventListener("pointerdown", handleMinimapPointerDown);
  minimapRoot.addEventListener("pointermove", handleMinimapPointerMove);
  minimapRoot.addEventListener("pointerup", handleMinimapPointerUp);
  minimapRoot.addEventListener("pointercancel", handleMinimapPointerUp);
  // R1 hardening (fable): window-level fallback so a panning drag always
  // terminates + flushes even if pointer capture is lost and pointerup/
  // pointercancel land outside the minimap (mirrors the width-handle). The
  // handler guards on minimapDragging, so this is a no-op otherwise.
  window.addEventListener("pointerup", handleMinimapPointerUp, true);
  window.addEventListener("pointercancel", handleMinimapPointerUp, true);
}

// Cached document height behind isPolicyHeavyMinimapDocument(). Written by every
// minimap content refresh and by the post-allMathRendered geometry re-measure, so
// math growth can still cross maxDetailedDocumentHeight.
let minimapDocumentHeight = 0;

function clearMinimapCloneReadCache(): void {
  minimapCloneBlockElementIndex = createBlockElementIndex([]);
  minimapCloneDirectBlockElements = [];
  invalidateMinimapCloneMeasuredGeometry();
}

function rebuildMinimapCloneBlockElementIndex(root: ParentNode): void {
  const blocks = Array.from(root.querySelectorAll<HTMLElement>("[data-mm-block-index]"));
  minimapCloneBlockElementIndex = createBlockElementIndex(blocks);
  const cloneRoot = resolveMinimapCloneRoot(root);
  minimapCloneDirectBlockElements = cloneRoot === null
    ? []
    : blocks.filter((block) => block.parentElement === cloneRoot);
  invalidateMinimapCloneMeasuredGeometry();
}

function resolveMinimapCloneRoot(root: ParentNode): HTMLElement | null {
  if (!(root instanceof HTMLElement)) {
    return null;
  }
  if (root.classList.contains("mm-minimap-content")) {
    for (const child of Array.from(root.children)) {
      if (child instanceof HTMLElement && child.classList.contains("mm-document")) {
        return child;
      }
    }
  }
  return root;
}

function invalidateMinimapCloneGeometry(): void {
  minimapCloneGeometryGeneration++;
  minimapCloneSpaceLayout = null;
}

function invalidateMinimapCloneMeasuredGeometry(): void {
  minimapContentHeight = null;
  invalidateMinimapCloneGeometry();
}

function getDocumentScrollMetrics(): { documentHeight: number; viewportHeight: number } {
  const root = document.scrollingElement ?? document.documentElement;
  return {
    documentHeight: root.scrollHeight,
    viewportHeight: root.clientHeight,
  };
}

// The warm-up's own pending predicate, spelled exactly as its two producers spell
// it — waitForDocumentWarmup and warmupSlice. One spelling per producer, so the
// producer cannot change its marker and leave this derivation silently reading a
// class nobody sets. Pinned by vitest/minimapReadinessInventory.test.ts.
const UNREALIZED_BLOCK_SELECTOR = "body > main.mm-document > *:not(.mm-warmed)";

// REALIZED vs SETTLED. "Settled" — no producer will move the height again — is not
// expressible: the lazy Mermaid IntersectionObserver renders diagrams on scroll for
// the life of the document, so any wait on it would never end. "Realized" — every
// top-level block has been laid out at least once — is a plain state read, and it is
// the one the measured failure needs: before the warm-up runs, every top-level block
// still stands in at its contain-intrinsic-size placeholder (renderer.css:388-391),
// so root.scrollHeight is an ESTIMATE of this document, not a measurement of it.
//
// THE EMPTY-ROOT CASE IS NOT "REALIZED". `querySelector(UNREALIZED_BLOCK_SELECTOR)`
// returns null for two structurally different states: every block is warmed, and
// there are no blocks at all. Only the first is realization; the second is "there is
// nothing to measure YET", which is the strongest possible form of unrealized.
//
// This is not hypothetical and it is not symmetry for its own sake. Cold-start
// campaign, 2026-08-11, run new-01 on the document shell:
//
//   ms 3017.7  mm-minimap-refresh-skipped  not-scrollable  documentHeight 1235
//   ms 3017.8  mm-load-document            htmlLength 30561
//   ms 3018.7  mm-minimap-refresh-skipped  not-scrollable  documentHeight 1235
//
// The decisive refusal lands 0.1 ms BEFORE the document arrives, against an empty
// main.mm-document — and a bare null-check read that emptiness as "measured" and
// let the refusal latch. The refusal one frame later, with blocks present, was
// correctly deferred. Three of three racing runs showed exactly this.
function isDocumentExtentUnrealized(): boolean {
  const documentRoot = document.querySelector(LIVE_DOCUMENT_ROOT_SELECTOR);
  if (documentRoot === null || documentRoot.firstElementChild === null) {
    return true;
  }
  return document.querySelector(UNREALIZED_BLOCK_SELECTOR) !== null;
}

// Is a refusal about to be recorded as if it were final, against an estimate?
//
// Read ONLY on the refusal side of the two height comparisons, never above them and
// never on the allow path. That placement is the whole design: on a document whose
// placeholder total ALREADY exceeds the viewport (twenty top-level blocks estimate
// 2400px against a ~1235px viewport) today's build is correct and immediate, and it
// stays correct and immediate — this predicate is not even evaluated. Gating above
// the comparisons instead would delay that build behind the whole warm-up, which is
// a regression on "the minimap appears no later than today".
//
// `!minimapSourceReady` first, and not only because it is the cheaper test: it is
// the condition under which a wrong "no" is TERMINAL (it latches the flag that
// shouldShowMinimap reads as a permanent no). With a clone already built the
// refusal is recoverable by the live predicate on the next visibility update, so
// there is nothing to defer and behaviour stays byte-identical to today.
function isMinimapRefusalProvisional(): boolean {
  return !minimapSourceReady && isDocumentExtentUnrealized();
}

// `deferred` is REQUIRED, not optional: every return below has to state whether its
// refusal was taken against a measurement, so a new branch cannot inherit "final" by
// omission. The compiler holds that inventory (tsconfig: strict,
// exactOptionalPropertyTypes, noUncheckedIndexedAccess).
type MinimapBuildDecision = {
  allowed: boolean;
  reason?: string;
  documentHeight: number;
  deferred: boolean;
};

function shouldBuildDetailedMinimapContent(): MinimapBuildDecision {
  const source = document.querySelector<HTMLElement>(".mm-document");
  const { documentHeight, viewportHeight } = getDocumentScrollMetrics();
  if (!source) {
    return { allowed: false, reason: "no-source", documentHeight, deferred: false };
  }

  if (!hasReceivedHostPreferences) {
    return { allowed: false, reason: "host-prefs-missing", documentHeight, deferred: false };
  }

  if (!viewerChromeEnabled) {
    return { allowed: false, reason: "chrome-off", documentHeight, deferred: false };
  }

  if (minimapMode === "off") {
    return { allowed: false, reason: "mode-off", documentHeight, deferred: false };
  }

  if (!minimapPolicy) {
    return { allowed: false, reason: "policy-missing", documentHeight, deferred: false };
  }

  if (viewportHeight <= 0 || documentHeight <= viewportHeight) {
    return {
      allowed: false,
      reason: "not-scrollable",
      documentHeight,
      deferred: isMinimapRefusalProvisional()
    };
  }

  if (minimapMode === "auto" && documentHeight > minimapPolicy.maxDetailedDocumentHeight) {
    return {
      allowed: false,
      reason: "auto-heavy",
      documentHeight,
      deferred: isMinimapRefusalProvisional()
    };
  }

  return { allowed: true, documentHeight, deferred: false };
}

function isPolicyHeavyMinimapHeight(documentHeight: number): boolean {
  return minimapPolicy !== null && documentHeight > minimapPolicy.maxDetailedDocumentHeight;
}

function sanitizeMinimapCloneTree(root: ParentNode): void {
  root.querySelectorAll<Element>("*").forEach((node) => {
    const isHtml = node.namespaceURI === "http://www.w3.org/1999/xhtml" || node.namespaceURI === null;
    if (isHtml && node.hasAttribute("id")) node.removeAttribute("id");
    const tag = node.tagName;
    if (tag === "TH" || tag === "TD") {
      node.removeAttribute("contenteditable");
      for (const attribute of Array.from(node.attributes)) {
        if (attribute.name.startsWith("data-mm-cell-")) {
          node.removeAttribute(attribute.name);
        }
      }
      node.classList.remove("mm-editable-cell");
      if (node.classList.length === 0) {
        node.removeAttribute("class");
      }
    }
    if (tag === "A" || tag === "BUTTON" || tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT") {
      node.setAttribute("tabindex", "-1");
      node.removeAttribute("href");
    }
  });
}

function cloneDocumentForMinimap(): HTMLElement | null {
  const source = document.querySelector<HTMLElement>(".mm-document");
  if (!source) {
    minimapSourceReady = false;
    return null;
  }
  const sourceStyle = getComputedStyle(source);
  const clone = source.cloneNode(true) as HTMLElement;
  minimapSourceReady = true;
  clone.removeAttribute("id");
  clone.setAttribute("aria-hidden", "true");
  clone.inert = true;
  clone.style.paddingTop = sourceStyle.paddingTop;
  clone.style.paddingRight = "0";
  clone.style.paddingBottom = sourceStyle.paddingBottom;
  clone.style.paddingLeft = "0";
  // The clone is not bound by the reading width — its wrap is governed by
  // minimapContent.style.width. renderer.css:723-727 declares that
  // (`.mm-minimap-content .mm-document { max-width: none }`) but does not achieve
  // it: `body.mm-has-minimap .mm-document` (renderer.css:375-378) is specificity
  // (0,2,1) against (0,2,0), neither carries !important, and mm-has-minimap is live
  // on document.body whenever there is a minimap — so the clone was silently
  // reinstated at calc(--mm-document-max-width + --mm-minimap-width +
  // --mm-minimap-gap * 2). Measured on the live application: the clone's computed
  // max-width read 1645.6px, exactly 1477.6 + 136 + 2*16, not `none`.
  //
  // The padding half of the same contract survived only because it is pinned
  // inline, two lines above; max-width never was. Pin it the same way — inline beats
  // both rules — so the declaration the clone path already depends on is true.
  //
  // WHY THIS CHANGES NOTHING TODAY, stated precisely: not "the inline width wins"
  // (it does not — width and max-width are different properties and max-width still
  // binds), but MEASURED SLACK. The clone is laid out at minimapContent.style.width,
  // 1333.6px, against a computed max-width of 1645.6px: 312px of headroom, so the
  // max-width never engages. A pixel diff of the rendered minimap across this pin
  // returned 0 differing pixels of 132,600 on a policy-heavy document and on a light
  // one. The pin removes a latent binding rather than changing a live one — and if
  // the slack ever closes, `none` is the behaviour the code already claims.
  clone.style.maxWidth = "none";
  // Single tree walk: id-strip + interactive-disable per node. Aria/role/name/for
  // scrubbing dropped — the clone is already inert + aria-hidden, so per-node
  // aria attributes have no a11y effect. On a 138-formula doc KaTeX produces
  // many aria-hidden spans; skipping per-node attribute iteration is a
  // measurable refresh-clone cost reduction.
  //
  // IDs are stripped only on HTML elements. SVG ids are load-bearing —
  // mermaid emits `<style>#mm-mermaid-XYZ .node rect{fill:...}</style>`
  // inside the SVG and `<path marker-end="url(#arrowhead-XYZ)"/>` arrow
  // refs, both scoped by the SVG's root id. Stripping those leaves the
  // SVG's selectors orphaned (boxes fall back to default black fill,
  // arrowheads disappear) — visible as dark filled rectangles in the
  // minimap clone while the source view paints correctly. Duplicate
  // ids across source/clone are accepted: the clone is inert and
  // aria-hidden, and SVG `url(#...)` lookups in Chromium resolve to the
  // first DOM match deterministically.
  sanitizeMinimapCloneTree(clone);
  return clone;
}

// PULL — the second of propagation's two moments. The push (renderMermaidNode's mirror
// install) covers every diagram that renders while a clone is mounted; this covers every
// clone mounted after a diagram already rendered. Neither is a timer: one edge is a
// render settling, the other is a mount.
//
// The pull is what closes the cache-restore hole. restoreMinimapSnapshot mounts a
// fragment captured at some earlier instant, so a diagram that rendered after that
// instant leaves a raw <pre> in the restored clone whose live twin is already
// `is-rendered` — and nothing repairs it, because the resuming sweep selects
// `pre.mm-mermaid:not(.is-rendered)`, which matches on the LIVE twin's state and
// therefore structurally cannot reach the follower. Permanent live-ahead divergence with
// no trigger. At the fresh-clone mount site the call is near-idempotent by construction
// (a cloneNode(true) already carries the rendered slots), and it is made anyway so the
// invariant holds by construction rather than by an argument about cloneNode — with the
// side benefit that the fresh clone's slots become self-contained instead of sharing the
// live document's SVG ids.
function mirrorRenderedMermaidIntoMinimapClone(): void {
  const followerRoot = minimapContent;
  if (followerRoot === null) return;
  const liveRoot = resolveLiveDocumentRoot(document);
  if (liveRoot === null) return;
  const renderedLiveNodes = liveRoot.querySelectorAll<HTMLElement>("pre.mm-mermaid.is-rendered");
  if (renderedLiveNodes.length === 0) return;
  let mirrored = 0;
  for (const node of renderedLiveNodes) {
    const mirrors = resolveMermaidMirrors(node, followerRoot);
    if (mirrors.length === 0) continue;
    mirrorMermaidSlot(node, mirrors);
    mirrored++;
  }
  postPerfMark("mm-mermaid-mirror-pull", {
    renderedLive: renderedLiveNodes.length,
    mirrored
  });
}

function refreshMinimapContent(phase: "A" | "B" = "A"): void {
  cancelDeferredMinimapContentRefresh();
  emitMark("mm-minimap-refresh-start", { phase });
  postPerfMark("mm-minimap-refresh-start", { phase });
  ensureMinimap();
  if (!minimapContent || !minimapRoot) {
    emitMark("mm-minimap-refresh-end", { phase, skipped: "no-mount" });
    postPerfMark("mm-minimap-refresh-end", { phase, skipped: "no-mount" });
    return;
  }
  const buildDecision = shouldBuildDetailedMinimapContent();
  if (!buildDecision.allowed) {
    // A DEFERRED refusal still refuses — the height genuinely says "no" right now,
    // and answering anything else would be answering from the estimate. What it must
    // not do is RECORD that answer as a measurement:
    //
    //   minimapSourceReady  is the latch shouldShowMinimap treats as a
    //                       permanent no, which is how a one-frame race became
    //                       forever. Not written here; on this path it is already
    //                       false (isMinimapRefusalProvisional requires it), so the
    //                       skip is the contract, and the assignment was the fiction.
    //   minimapDocumentHeight is what reaches the document-cache snapshot (the
    //                       extractMinimapSnapshot call in
    //                       preserveCurrentProcessedDocument) and feeds
    //                       isPolicyHeavyMinimapDocument. Keeping the placeholder
    //                       total out of it is all this contract does to that
    //                       value, and it does NOT subsume the cached-height
    //                       record: that record's defect is the BUILD-TIME write
    //                       below in refreshMinimapContent, which this skip never
    //                       reaches. What closed the record's named gap is a
    //                       SECOND mechanism — reconcileMinimapWithDocumentHeight's
    //                       value half — and the record stays open on its
    //                       width-drag residual, where no edge fires at all.
    //
    // The content clear is NOT skipped. resetModuleGlobalsForLoadDocument
    // sets minimapSourceReady=false without touching minimapContent, so
    // after a document swap the mount still holds the PREVIOUS document's clone —
    // "defer leaves the content empty anyway" is false, and skipping the clear would
    // strand a foreign tree behind the hidden root.
    if (!buildDecision.deferred) {
      minimapSourceReady = false;
      minimapDocumentHeight = buildDecision.documentHeight;
    }
    minimapContent.replaceChildren();
    clearMinimapCloneReadCache();
    updateMinimapVisibility(true);
    emitMark("mm-minimap-refresh-skipped", {
      phase,
      reason: buildDecision.reason ?? "not-allowed",
      documentHeight: buildDecision.documentHeight,
      deferred: buildDecision.deferred
    });
    postPerfMark("mm-minimap-refresh-skipped", {
      phase,
      reason: buildDecision.reason ?? "not-allowed",
      documentHeight: buildDecision.documentHeight,
      deferred: buildDecision.deferred
    });
    return;
  }
  const clone = cloneDocumentForMinimap();
  if (!clone) {
    clearMinimapCloneReadCache();
    emitMark("mm-minimap-refresh-end", { phase, skipped: "no-source" });
    postPerfMark("mm-minimap-refresh-end", { phase, skipped: "no-source" });
    return;
  }
  const root = document.scrollingElement ?? document.documentElement;
  minimapDocumentHeight = root.scrollHeight;
  if (isPolicyHeavyMinimapDocument()) {
    minimapContent.style.width = `${calculateDocumentContentWidthFromCssModel(true)}px`;
  }
  minimapContent.replaceChildren(clone);
  // Before the index rebuild, whose invalidateMinimapCloneMeasuredGeometry must cover
  // the clone's settled content — including anything this mount just mirrored in.
  mirrorRenderedMermaidIntoMinimapClone();
  rebuildMinimapCloneBlockElementIndex(clone);
  updateMinimapVisibility(true);
  updateMinimapViewport({ skipVisibilityUpdate: true });
  emitMark("mm-minimap-refresh-end", { phase, documentHeight: minimapDocumentHeight });
  postPerfMark("mm-minimap-refresh-end", { phase, documentHeight: minimapDocumentHeight });
}

function ensureDetailedMinimapContentForVisiblePath(phase: "A" | "B" = "A"): void {
  if (minimapSourceReady || !shouldBuildDetailedMinimapContent().allowed) {
    return;
  }

  if (minimapContentRefreshTimer !== undefined) {
    window.clearTimeout(minimapContentRefreshTimer);
    minimapContentRefreshTimer = undefined;
  }
  refreshMinimapContent(phase);
}

// THE SINK for "the document height may have moved". One owner, reached from the two
// deterministic edges that can make it necessary — no timer, no poll, no third path:
//
//   * the layout owner — the ResizeObserver on main.mm-document, which is
//     total over producers by construction: main.mm-document is the ONLY in-flow
//     child of <body> (every other body child is out of flow, six append sites
//     inventoried in vitest/minimapReadinessInventory.test.ts), so no producer can
//     move root.scrollHeight without resizing it. Called BELOW that observer's
//     widthHandleDragging gate, so the drag path it deliberately keeps free of
//     synchronous .mm-document geometry reads gains exactly nothing;
//   * the warm-up's own terminal frame — the reconcile call in warmupSlice's
//     finally, on the frame after the last block was realized. That edge is a
//     producer completing, not a clock.
//
// DECISION HALF (nothing built yet): re-ask through the existing self-gating owner.
// Byte-identical to the bare ensureDetailedMinimapContentForVisiblePath call this
// replaced in that ResizeObserver.
//
// VALUE HALF (a clone exists): minimapDocumentHeight is a measurement taken at build
// time and had no invalidation edge at all before this sink — the code names that
// gap itself in renderMath's phase B refresh callback ("a lazy mermaid render is a
// second producer that still has no invalidation of its own"). Refresh it only when
// the live range actually moved, in the same idiom phase B already uses immediately
// below that note. No clone rebuild, no replaceChildren, no DOM walk.
function reconcileMinimapWithDocumentHeight(): void {
  if (!minimapSourceReady) {
    ensureDetailedMinimapContentForVisiblePath();
    return;
  }

  const root = document.scrollingElement ?? document.documentElement;
  const liveDocumentHeight = root.scrollHeight;
  if (liveDocumentHeight === minimapDocumentHeight) {
    return;
  }

  minimapDocumentHeight = liveDocumentHeight;
  invalidateMinimapCloneMeasuredGeometry();
}

function refreshInitialVisibleMinimapContent(): void {
  if (!minimapSourceReady) {
    refreshMinimapContent("A");
    return;
  }

  const root = document.scrollingElement ?? document.documentElement;
  minimapDocumentHeight = root.scrollHeight;
  updateMinimapVisibility(true);
  updateMinimapViewport({ skipVisibilityUpdate: true });
  emitMark("mm-minimap-refresh-skipped", {
    phase: "A",
    reason: "initial-source-ready",
    documentHeight: minimapDocumentHeight
  });
  postPerfMark("mm-minimap-refresh-skipped", {
    phase: "A",
    reason: "initial-source-ready",
    documentHeight: minimapDocumentHeight
  });
}

function postCachedMinimapState(state: PostedMinimapState): void {
  ensureMinimap();
  if (!minimapRoot) {
    return;
  }

  const visible = state.hasPosted && state.visible;
  const reservedWidth = visible ? Math.max(0, state.reservedWidth) : 0;
  minimapRoot.hidden = !visible;
  document.body.classList.toggle(MINIMAP_VISIBLE_CLASS, visible);
  lastPostedMinimapState = { hasPosted: true, visible, reservedWidth };
  postHostMessage({ type: "minimap-state", visible, reservedWidth });
}

// THE ONE MOUNT THAT NEVER ASKED THE OWNER. Every other site that puts a clone into
// minimapContent routes through shouldBuildDetailedMinimapContent — refreshMinimapContent,
// ensureDetailedMinimapContentForVisiblePath, the reading-preferences phase B and the
// minimap-policy message all ask it. This one adopted a snapshot unconditionally, so a
// snapshot captured while the policy said yes was reinstated under a policy that now says
// no. Measured on this tree before the guard existed: with a clone cached from document A
// and minimapMode flipped to "off" while document B was on screen, restoring A mounted the
// full clone AND posted `minimap-state {visible:true, reservedWidth:168}` — the host
// reserving minimap width for a minimap the user had switched off.
//
// THE FRAME BELOW IS NOT THIS FIX, AND CANNOT BE. It re-asks the VISIBILITY policy
// (updateMinimapVisibility -> shouldShowMinimap). It never re-asks the CONTENT decision,
// so however reliably it is delivered — and its supersession token is a separate concern,
// owned where that token is declared — the clone stays mounted and minimapSourceReady stays
// true under a policy that forbids both. Content and visibility are two decisions; only one
// of them had a second chance, and this is the other one. Nothing here may be justified by
// that frame, and nothing there may be justified by this guard.
//
// WHY `!deferred` AND NOT BARE `!allowed`. The refusal has to be FINAL, not taken against
// the contain-intrinsic-size estimate. On this path the estimate is guaranteed:
// preserveCurrentProcessedDocument strips `mm-warmed` off every cached node before storing
// it, and UNREALIZED_BLOCK_SELECTOR matches any top-level child without that
// class, so isDocumentExtentUnrealized is true for every restore, and minimapSourceReady is
// false (resetModuleGlobalsForLoadDocument runs first, from loadDocument.ts:84).
// isMinimapRefusalProvisional therefore holds, and BOTH height refusals — not-scrollable
// and auto-heavy — come back deferred. The cached fast path is consequently never dropped
// for a height that has not been laid out yet; only the categorical reasons stop it. Of
// those, host-prefs-missing and policy-missing cannot occur here (hasReceivedHostPreferences
// and minimapPolicy are monotone once set, one writer each in applyReadingPreferences and
// the minimap-policy message, and a snapshot can only exist if the build was once allowed),
// which leaves exactly the two user settings this record is about: mode-off and chrome-off.
//
// Refusing by RETURNING FALSE rather than by clearing here is what keeps the owner single:
// ensureChromeNodes's `!useCachedDocumentState || !restoreCachedMinimapContent()` branch —
// this function's only call site — then calls refreshMinimapContent("A"), which applies the policy
// synchronously — content clear, minimapSourceReady, minimapDocumentHeight and
// updateMinimapVisibility(true) — so the restore lands in the same state a cold load under
// the same policy would, in the same synchronous burst, waiting on no frame at all.
function restoreCachedMinimapContent(): boolean {
  const snapshot = restoredCachedMinimapSnapshot;
  restoredCachedMinimapSnapshot = null;
  if (!snapshot) {
    return false;
  }

  const buildDecision = shouldBuildDetailedMinimapContent();
  if (!buildDecision.allowed && !buildDecision.deferred) {
    return false;
  }

  ensureMinimap();
  const restored = restoreMinimapSnapshot(snapshot, { minimapContent, minimapViewport });
  if (!restored) {
    return false;
  }

  minimapDocumentHeight = restored.documentHeight;
  minimapSourceReady = true;
  mirrorRenderedMermaidIntoMinimapClone();
  rebuildMinimapCloneBlockElementIndex(minimapContent!);
  postCachedMinimapState(restored.lastPostedState);
  emitMark("mm-minimap-cache-hit", {
    documentHeight: restored.documentHeight,
    nodeCount: restored.contentNodeCount,
  });
  postPerfMark("mm-minimap-cache-hit", {
    documentHeight: restored.documentHeight,
    nodeCount: restored.contentNodeCount,
  });

  // Keyed on the DOCUMENT, not on layout-ready. What this frame must not do is write chrome
  // state for a document that has since been replaced; a layout-ready scheduled for THIS
  // document is not that, and gating on layoutReadyGeneration made it that. The strand is
  // reachable on this exact path: a cached fragment still holding unrendered math sends
  // completeCachedDocumentLoad into runLoadDocumentInitialRenderPipeline, whose
  // initialVisibleReady resolves in a microtask and schedules layout-ready before this frame
  // is ever delivered — so the correction below aborted against its own restore. The new
  // token aborts on a strict SUBSET of what the old one aborted on, and the removed subset is
  // exactly the self-supersession case, so nothing that used to be cancelled now survives
  // except this load's own correction.
  const restoreDocumentGeneration = documentLoadGeneration;
  window.requestAnimationFrame(() => {
    if (restoreDocumentGeneration !== documentLoadGeneration) {
      return;
    }

    updateMinimapVisibility(true);
    updateMinimapViewport({ skipVisibilityUpdate: true });
    updateWidthHandlePositionForCurrentLayout();
    // DIAGNOSTIC boundary, block B. This frame callback is registered DURING
    // applyLoadDocument's synchronous burst and therefore AFTER the double rAF
    // in applyLoadDocument's notifyDocumentFirstPaint branch (loadDocument.ts —
    // the mm-load-frame-1 / mm-load-frame-2 pair), so it is the last callback of frame 1 for a
    // cache restore. Paired with mm-load-frame-1 it bounds frame 1's callback
    // batch; the gap to mm-load-frame-2 is then unambiguously BETWEEN frames.
    // Emitted only on the taken path — a stale-generation frame stays silent,
    // which is itself the signal that this restore's frame 1 never ran.
    postPerfMark("mm-restore-minimap-frame-end", {
      renderId: currentDocumentRenderId,
      t: perfMarkTime(),
    });
  });
  return true;
}

// Avalonia-side Table of Contents (v0.3.2) — the renderer scans the active
// document's heading nodes after each chrome rebuild and posts the list
// upstream so the host can render a TreeView/ItemsControl panel outside
// the WebView. Stable slug ids generated by MarkdownHeadingAnchorSlugger
// during HTML production drive both directions of the IPC: list payload
// out, scroll-to-heading lookup in. Renderer-side TOC was deleted in
// commit 4aee666; this is the host-side replacement that meets the
// requirement to span the full content-area height with its own scroll.
let activeHeadingObserver: IntersectionObserver | null = null;
// A cached-headings restore disconnects the active-heading observer and must rebuild it once the
// layout it observes actually exists. This flag carries that debt to the deterministic readiness
// point instead of a delay: the old 750ms timer both violated the no-timers law AND lost the race
// (see postCachedHeadings). Cleared on document swap, which is the sole invalidation owner.
let pendingCachedActiveHeadingObserverRebuild = false;
let lastPostedActiveHeadingId: string | null = null;

function addHeadingSegment(
  segments: HeadingSegmentPayload[],
  kind: HeadingSegmentPayload["kind"],
  text: string | null | undefined
): void {
  if (!text) {
    return;
  }

  const previous = segments.length > 0 ? segments[segments.length - 1] : undefined;
  if (previous?.kind === kind) {
    previous.text += text;
    return;
  }

  segments.push({ kind, text });
}

function extractHeadingSegments(root: HTMLElement): HeadingSegmentPayload[] {
  const segments: HeadingSegmentPayload[] = [];

  const visit = (node: Node): void => {
    if (node.nodeType === Node.TEXT_NODE) {
      addHeadingSegment(segments, "text", node.textContent);
      return;
    }

    if (!(node instanceof Element)) {
      return;
    }

    if (node instanceof HTMLElement && node.classList.contains("math-inline")) {
      addHeadingSegment(segments, "math", node.dataset.tex ?? node.getAttribute("data-tex") ?? node.textContent);
      return;
    }

    node.childNodes.forEach(visit);
  };

  root.childNodes.forEach(visit);
  return segments;
}

function extractAndPostHeadings(): void {
  const main = document.querySelector<HTMLElement>("main.mm-document");
  if (!main) {
    postHostMessage({ type: "headings-updated", headings: [] });
    lastExtractedHeadings = [];
    lastPostedActiveHeadingId = null;
    return;
  }

  const nodes = Array.from(
    main.querySelectorAll<HTMLHeadingElement>("h1, h2, h3, h4, h5, h6")
  );
  const headings = nodes
    .map((node) => {
      const id = node.id;
      if (!id) {
        return null;
      }
      const tag = node.tagName.toUpperCase();
      const level = Number.parseInt(tag.slice(1), 10);
      if (!Number.isFinite(level) || level < 1 || level > 6) {
        return null;
      }
      const segments = extractHeadingSegments(node);
      const text = segments.length > 0
        ? segments.map(segment => segment.text).join("").trim()
        : (node.textContent ?? "").trim();
      return { id, level, text, segments };
    })
    .filter((h): h is HeadingPayload => h !== null);

  lastExtractedHeadings = headings.map(cloneHeadingPayload);
  postHostMessage({ type: "headings-updated", headings });
  rebuildActiveHeadingObserver(nodes.filter((n) => !!n.id));
}

function postCachedHeadings(): void {
  const cachedHeadings = restoredCachedHeadings;
  restoredCachedHeadings = null;

  if (cachedHeadings === null || cachedHeadings.length === 0) {
    pendingCachedActiveHeadingObserverRebuild = false;
    extractAndPostHeadings();
    return;
  }

  const headings = cachedHeadings.map(cloneHeadingPayload);
  lastExtractedHeadings = headings.map(cloneHeadingPayload);
  postHostMessage({ type: "headings-updated", headings });
  if (activeHeadingObserver) {
    activeHeadingObserver.disconnect();
    activeHeadingObserver = null;
  }
  lastPostedActiveHeadingId = null;
  // Rebuild at the deterministic layout-ready point, NOT after a delay. The old code waited 750ms
  // and then only rebuilt if layoutReadyGeneration had not moved — but that counter also increments
  // on every scheduleLayoutReady, and a cached fragment holding unrendered math takes the fallback
  // pipeline whose completion bumps it well inside the window. Runtime (heavy math doc, 3/3 returns):
  // queued gen 9 -> fired at gen 10 -> aborted, so the observer stayed null and the TOC
  // active-heading highlight was dead for that cache-restore. A light doc never raced (gen stable).
  pendingCachedActiveHeadingObserverRebuild = true;
}

// Consumed by BOTH layout-ready emitters: the pipeline path (postLayoutReady) and the fully-rendered
// cache-hit path (postCachedLayoutReady), which bypasses scheduleLayoutReady entirely.
function rebuildPendingCachedActiveHeadingObserver(): void {
  if (!pendingCachedActiveHeadingObserverRebuild) {
    return;
  }

  pendingCachedActiveHeadingObserverRebuild = false;
  const main = document.querySelector<HTMLElement>("main.mm-document");
  if (!main) {
    return;
  }

  const nodes = Array.from(
    main.querySelectorAll<HTMLHeadingElement>("h1, h2, h3, h4, h5, h6")
  );
  rebuildActiveHeadingObserver(nodes.filter((node) => !!node.id));
}

function rebuildActiveHeadingObserver(headingNodes: HTMLHeadingElement[]): void {
  if (activeHeadingObserver) {
    activeHeadingObserver.disconnect();
    activeHeadingObserver = null;
  }
  lastPostedActiveHeadingId = null;

  if (headingNodes.length === 0) {
    return;
  }

  // Track which headings intersect the top-of-viewport zone. Per heading we
  // store whether it is currently inside the zone; on each callback we pick
  // the first heading whose top is at-or-above the threshold but whose
  // bottom is at-or-below, i.e. the heading "above" the current scroll
  // position. Top-margin = 0; bottom margin = -<viewport-100px> so only
  // headings near the top edge fire intersections. This matches the
  // behaviour the deleted renderer-side tocPanel.ts had — using the same
  // sliver-at-top IntersectionObserver pattern.
  // Every async continuation below closes over THIS document's headingNodes. A later document swap
  // disconnects and nulls activeHeadingObserver but cannot un-queue an already-scheduled frame or a
  // callback already in flight, and `active-heading-changed` carries no renderId — the host and the
  // ViewModel apply any non-empty id unconditionally, so a stale post would highlight the OLD
  // document's heading in the NEW document's TOC. The observer instance itself is the liveness
  // token: if it is no longer the current one, this work belongs to a superseded document.
  let observer: IntersectionObserver | null = null;
  const isCurrent = (): boolean => observer !== null && activeHeadingObserver === observer;

  const inViewport = new Set<HTMLHeadingElement>();
  const callback: IntersectionObserverCallback = (entries) => {
    if (!isCurrent()) {
      return;
    }

    for (const entry of entries) {
      const target = entry.target as HTMLHeadingElement;
      if (entry.isIntersecting) {
        inViewport.add(target);
      } else {
        inViewport.delete(target);
      }
    }

    // Active heading: the LAST heading whose top has crossed above the
    // viewport top. If none have, fall back to the first heading.
    let active: HTMLHeadingElement | null = null;
    for (const node of headingNodes) {
      const rect = node.getBoundingClientRect();
      if (rect.top <= 10) {
        active = node;
      } else {
        break;
      }
    }
    if (active === null) {
      active = headingNodes[0] ?? null;
    }
    if (active === null) {
      return;
    }

    const id = active.id;
    if (id && id !== lastPostedActiveHeadingId) {
      lastPostedActiveHeadingId = id;
      postHostMessage({ type: "active-heading-changed", id });
    }
  };

  // rootMargin: top=0 (count any heading whose top crossed the viewport
  // top); bottom = -(viewport-50) so observers only fire near the top.
  observer = new IntersectionObserver(callback, {
    rootMargin: "0px 0px -85% 0px",
    threshold: [0, 1],
  });
  activeHeadingObserver = observer;
  for (const node of headingNodes) {
    observer.observe(node);
  }

  // Emit an initial active-heading guess so the TOC highlights the right
  // row before the user scrolls.
  window.requestAnimationFrame(() => {
    if (!isCurrent()) {
      return;
    }

    let active: HTMLHeadingElement | null = null;
    for (const node of headingNodes) {
      const rect = node.getBoundingClientRect();
      if (rect.top <= 10) {
        active = node;
      } else {
        break;
      }
    }
    if (active === null) {
      active = headingNodes[0] ?? null;
    }
    if (active && active.id && active.id !== lastPostedActiveHeadingId) {
      lastPostedActiveHeadingId = active.id;
      postHostMessage({ type: "active-heading-changed", id: active.id });
    }
  });
}

function shouldShowMinimap(layoutState?: CachedLayoutState): boolean {
  const root = document.scrollingElement ?? document.documentElement;
  const documentHeight = layoutState?.scrollHeight ?? root.scrollHeight;
  const viewportHeight = layoutState?.clientHeight ?? root.clientHeight;
  // F-07 fix: minimap decisions require both host preferences AND the
  // canonical minimap policy delivered via the minimap-policy IPC
  // message. Either missing means the renderer is still in the pre-
  // policy bootstrap window; deny the decision so a stale built-in
  // literal cannot drive a minimap show/hide.
  if (!hasReceivedHostPreferences
    || !minimapPolicy
    || !viewerChromeEnabled
    || !minimapSourceReady
    || minimapMode === "off"
    || viewportHeight <= 0
    || documentHeight <= viewportHeight) {
    return false;
  }

  if (minimapMode === "on") {
    return true;
  }

  if (documentHeight > minimapPolicy.maxDetailedDocumentHeight) {
    return false;
  }

  return window.innerWidth >= minimapPolicy.minHostWidth
    && documentHeight >= viewportHeight * minimapPolicy.minScrollableViewportRatio;
}

function updateMinimapVisibility(forcePostState = false, layoutState?: CachedLayoutState): boolean {
  ensureMinimap();
  if (!minimapRoot) {
    return false;
  }

  const wasVisible = !minimapRoot.hidden;
  const hadClass = document.body.classList.contains(MINIMAP_VISIBLE_CLASS);
  const visible = shouldShowMinimap(layoutState);
  minimapRoot.hidden = !visible;
  document.body.classList.toggle(MINIMAP_VISIBLE_CLASS, visible);
  postMinimapState(visible, forcePostState);
  // Explicit handle re-alignment on minimap visibility transition. The body
  // class toggle changes .mm-document padding-right (240↔72) and max-width
  // calc (X+168↔X). When content forces a column min-width that exceeds the
  // user-set max-width (wide formulas/tables/code), the BORDER-box width
  // stays constant across the toggle while only padding-right shifts —
  // ResizeObserver default observes content-box but its callback delivery
  // relative to paint is not guaranteed same-frame in WebView2, producing
  // a visible one-frame gap where the handle sits at the OLD textRight+24
  // while text expands by 168px to the new position. Directly calling
  // updateWidthHandlePosition here closes that gap; idempotent with the
  // ResizeObserver fallback, costs one forced layout when (and only when)
  // visibility actually transitioned.
  const changed = wasVisible !== visible || hadClass !== visible;
  if (changed) {
    updateWidthHandlePositionForCurrentLayout();
  }
  return changed;
}

function readConfiguredMinimapReservedWidth(): number {
  const minimapGap = readRootPixelVariable("--mm-minimap-gap", 0);
  const configuredMinimapWidth = readRootPixelVariable("--mm-minimap-width", 0);
  if (configuredMinimapWidth > 0) {
    return Math.max(0, configuredMinimapWidth + minimapGap * 2);
  }

  return 0;
}

function getCurrentMinimapReservedWidth(): number {
  if (!minimapRoot || minimapRoot.hidden) {
    return 0;
  }

  const configuredReservedWidth = readConfiguredMinimapReservedWidth();
  if (configuredReservedWidth > 0) {
    return configuredReservedWidth;
  }

  const minimapGap = readRootPixelVariable("--mm-minimap-gap", 0);
  const minimapWidth = minimapRoot.getBoundingClientRect().width;
  return Math.max(0, minimapWidth + minimapGap * 2);
}

function postMinimapState(visible: boolean, force = false): void {
  const reservedWidth = visible ? getCurrentMinimapReservedWidth() : 0;
  const nextState = { visible, reservedWidth };
  if (!shouldPostMinimapState(lastPostedMinimapState, nextState, force)) {
    return;
  }

  lastPostedMinimapState = { ...nextState, hasPosted: true };
  postHostMessage({ type: "minimap-state", visible, reservedWidth });
}

function postTransactionMinimapSettled(transactionGeneration: number): void {
  if (!Number.isFinite(transactionGeneration) || transactionGeneration <= 0) {
    return;
  }

  ensureDetailedMinimapContentForVisiblePath();
  updateMinimapVisibility(true);
  updateMinimapViewport({ skipVisibilityUpdate: true });
  const visible = minimapRoot ? !minimapRoot.hidden : false;
  const reservedWidth = visible ? getCurrentMinimapReservedWidth() : 0;
  postHostMessage({
    type: "minimap-settled",
    transactionGeneration,
    visible,
    reservedWidth,
  });
}

type MinimapViewportUpdateOptions = {
  skipVisibilityUpdate?: boolean;
  layoutState?: CachedLayoutState;
};

// [block-anchor forward] Clone-space Y of the document viewport's TOP edge via
// the block index shared between document and clone — drift-free under content-
// visibility (unlike root.scrollHeight). Drives the minimap POSITION only; the
// thumb HEIGHT stays on the stable document viewport height (see caller), NOT a
// clone-space viewport span: during fast ("accelerated") scroll/drag content-
// visibility lags, so on-screen blocks are collapsed in the document (~120px)
// but full in the clone (~hundreds px); a clone-space span would then inflate
// and stretch the thumb — up to the whole minimap. Null → caller falls back.
function getDocumentViewportTopCloneY(clone: HTMLElement, topBlockIndex: number | null): number | null {
  return getDocumentViewportTopCloneYFromIndex({
    topBlockIndex,
    documentBlocks: getLiveDocumentBlockElementIndex(),
    cloneBlocks: minimapCloneBlockElementIndex,
    cloneContainer: clone,
    clientY: 0,
  });
}

// [block-anchor inverse] Clone block whose range contains clone-space Y (or the
// gap/tail around it). Mirror of the forward map. Returns null when the clone
// has no annotated blocks.
function getCloneSpaceLayout():
    { blocks: HTMLElement[]; tops: number[]; bottoms: number[]; builtAtWidth: string; builtAtGeneration: number; forElements: readonly HTMLElement[] } | null {
  if (!minimapContent) return null;
  const builtAtWidth = minimapContent.style.width;
  const builtAtGeneration = minimapCloneGeometryGeneration;
  const forElements = minimapCloneDirectBlockElements;
  if (minimapCloneSpaceLayout
      && minimapCloneSpaceLayout.builtAtWidth === builtAtWidth
      && minimapCloneSpaceLayout.builtAtGeneration === builtAtGeneration
      && minimapCloneSpaceLayout.forElements === forElements) {
    return minimapCloneSpaceLayout;
  }

  const blocks: HTMLElement[] = [];
  const tops: number[] = [];
  const bottoms: number[] = [];
  for (const block of forElements) {
    const top = elementTopWithinContainer(block, minimapContent);
    if (top === null) continue;
    blocks.push(block);
    tops.push(top);
    bottoms.push(top + block.offsetHeight);
  }

  minimapCloneSpaceLayout = { blocks, tops, bottoms, builtAtWidth, builtAtGeneration, forElements };
  return minimapCloneSpaceLayout;
}

function cloneBlockAtCloneY(clone: HTMLElement, y: number):
    { block: HTMLElement; mode: "gap" | "frac" | "tail"; value: number } | null {
  const layout = getCloneSpaceLayout();
  if (!layout || layout.blocks.length === 0) return null;

  let lo = 0;
  let hi = layout.bottoms.length - 1;
  let firstBottomAfterY = layout.bottoms.length;
  while (lo <= hi) {
    const mid = lo + ((hi - lo) >> 1);
    if (layout.bottoms[mid]! > y) {
      firstBottomAfterY = mid;
      hi = mid - 1;
    } else {
      lo = mid + 1;
    }
  }

  if (firstBottomAfterY === layout.blocks.length) {
    const last = layout.blocks.length - 1;
    return { block: layout.blocks[last]!, mode: "tail", value: y - layout.bottoms[last]! };
  }

  const block = layout.blocks[firstBottomAfterY]!;
  const top = layout.tops[firstBottomAfterY]!;
  if (y < top) return { block, mode: "gap", value: y - top };
  const bottom = layout.bottoms[firstBottomAfterY]!;
  const height = bottom - top;
  return { block, mode: "frac", value: height > 0 ? (y - top) / height : 0 };
}

// [block-anchor inverse] Document scrollTop that places clone-space Y at the
// viewport top. In frac mode the document block height may be the c-v estimate;
// the click caller refines after the target block renders. Returns null → fall back.
function docScrollTopForCloneY(root: Element, y: number): number | null {
  if (!minimapContent) return null;
  const hit = cloneBlockAtCloneY(minimapContent, y);
  if (!hit) return null;
  const idx = hit.block.dataset["mmBlockIndex"];
  if (idx === undefined) return null;
  const mapHit = getLiveDocumentBlockElementIndex().elementsByBlockIndex.get(Number(idx)) ?? null;
  const docBlock = mapHit
    // NOT liveBlockSelectorForIndex: clone-Y mapping INTENTIONALLY matches rendered-mermaid <pre>
    // (display:none -> zero-rect; the click caller refines after the block renders) so it still
    // participates in inverse mapping — distinct contract from the scroll-anchor restore fallback,
    // which needs a real layout box. Locked by rendererMinimapCloneLookup "uses the original
    // live document selector when the block-index map misses rendered Mermaid".
    ?? document.querySelector<HTMLElement>(`body > main.mm-document [data-mm-block-index="${idx}"]`);
  if (!docBlock) return null;
  const r = docBlock.getBoundingClientRect();
  if (mapHit !== null && r.height <= 0) return null;
  const contribution = hit.mode === "gap"
    ? hit.value
    : hit.mode === "tail"
      ? r.height + hit.value
      : hit.value * r.height;
  const maxScrollTop = Math.max(0, root.scrollHeight - root.clientHeight);
  return Math.max(0, Math.min(maxScrollTop, root.scrollTop + r.top + contribution));
}

export function __testSetMinimapCloneBlockElementsForTesting(
  clone: HTMLElement,
  elements: readonly HTMLElement[],
): void {
  minimapContent = clone;
  minimapCloneBlockElementIndex = createBlockElementIndex(elements);
  minimapCloneDirectBlockElements = elements.filter((block) => block.parentElement === clone);
  invalidateMinimapCloneGeometry();
}

export function __testCloneBlockAtCloneYForTesting(
  clone: HTMLElement,
  y: number,
): { block: HTMLElement; mode: "gap" | "frac" | "tail"; value: number } | null {
  return cloneBlockAtCloneY(clone, y);
}

export function __testInvalidateMinimapCloneGeometryForTesting(): void {
  invalidateMinimapCloneGeometry();
}

export function __testDocScrollTopForCloneYForTesting(root: Element, y: number): number | null {
  refreshTopVisibleBlockIndexCache();
  return docScrollTopForCloneY(root, y);
}

export function __testCloneDocumentForMinimapForTesting(): HTMLElement | null {
  return cloneDocumentForMinimap();
}

export function __testMirrorRenderedMermaidIntoMinimapCloneForTesting(): void {
  mirrorRenderedMermaidIntoMinimapClone();
}

// Producer-capture test seams (design H2). These invoke the real,
// non-literal `postHostMessage` producers so the vitest IPC-contract test can
// assert the captured wire shape stays a subset of RENDERER_MESSAGE_KEYS. A
// stray object spread onto one of these messages (as in DRIFT-2) is then RED at
// the source. They only forward to the production functions — no test-only wire.
export function __testEmitScrollForTesting(renderId: number | null = currentDocumentRenderId): void {
  postScroll(renderId, false);
}

export function __testSetDocumentRenderIdForTesting(renderId: number | null): void {
  currentDocumentRenderId = renderId;
}

export function __testQueueScrollForTesting(renderId: number | null): void {
  queuePostScroll(renderId);
}

export function __testEmitCachedLayoutReadyForTesting(renderId: number | null | undefined): void {
  postCachedLayoutReady(renderId);
}

export function __testEmitLayoutReadyForTesting(renderId: number | null = null): void {
  postLayoutReady(renderId);
}

export function __testEmitHeadingsUpdatedForTesting(): void {
  extractAndPostHeadings();
}

export function __testEmitPerfMarkForTesting(name: string, detail?: Record<string, unknown>): void {
  postPerfMark(name, detail);
}

function updateMinimapViewport(options: MinimapViewportUpdateOptions = {}): void {
  if (hostWindow.__mmMathObserverPerfEnabled !== true) {
    updateMinimapViewportCore(options);
    return;
  }

  const startedAt = performance.now();
  try {
    updateMinimapViewportCore(options);
  } finally {
    postPerfMark("mm-minimap-viewport-update", { ms: performance.now() - startedAt });
  }
}

function updateMinimapViewportCore(options: MinimapViewportUpdateOptions): void {
  ensureMinimap();
  if (!minimapRoot || !minimapContent || !minimapViewport) {
    return;
  }

  if (options.skipVisibilityUpdate !== true) {
    updateMinimapVisibility(false, options.layoutState);
  }
  if (minimapRoot.hidden) {
    currentMinimapLayout = null;
    return;
  }

  const root = document.scrollingElement ?? document.documentElement;
  // root.scrollHeight / root.scrollTop describe the REAL scroll range the user
  // scrolls over; keep them as the basis for scroll PROGRESS so the thumb
  // tracks actual user scroll (thumb correctness is not negotiable).
  const knownPolicyHeavyDocument = isPolicyHeavyMinimapDocument();
  // RESTORE (455c485): progress must track the LIVE scroll range. The cached
  // minimapDocumentHeight (c-v estimate, fixed at build) goes stale as content-visibility
  // grows the document during through-scroll, freezing the minimap in the lower portion.
  const documentScrollHeight = options.layoutState?.scrollHeight ?? root.scrollHeight;
  const policyHeavyDocument = knownPolicyHeavyDocument
    || (minimapPolicy !== null && documentScrollHeight > minimapPolicy.maxDetailedDocumentHeight);
  const source = policyHeavyDocument ? null : document.querySelector<HTMLElement>(".mm-document");
  if (!policyHeavyDocument && !source) {
    return;
  }
  const minimapWidth = policyHeavyDocument
    ? readRootPixelVariable("--mm-minimap-width", 136)
    : minimapRoot.clientWidth;
  const minimapHeight = policyHeavyDocument
    ? Math.max(0, window.innerHeight - 128)
    : minimapRoot.clientHeight;
  const documentWidth = policyHeavyDocument
    ? calculateDocumentContentWidthFromCssModel(!minimapRoot.hidden)
    : (() => {
        const sourceElement = source!;
        const sourceStyle = getComputedStyle(sourceElement);
        return calculateMinimapDocumentWidth({
          borderBoxWidth: sourceElement.clientWidth || sourceElement.getBoundingClientRect().width,
          paddingLeft: readPixelValue(sourceStyle.paddingLeft),
          paddingRight: readPixelValue(sourceStyle.paddingRight),
        });
      })();
  const viewportHeight = policyHeavyDocument
    ? Math.max(0, window.innerHeight)
    : (options.layoutState?.clientHeight ?? root.clientHeight);
  if (minimapHeight <= 0 || minimapWidth <= 0 || documentScrollHeight <= 0 || viewportHeight <= 0) {
    return;
  }

  // Content height must be the CLONE's true rendered height (455c485). The minimap clone is
  // intentionally NOT content-visibility-covered, so it renders every block at full height;
  // root.scrollHeight is the c-v ESTIMATE and underestimates a heavy document until every
  // block has scrolled into view, which stops the content short of the bottom. Lay the clone
  // out at the source width first (a no-op on plain scroll, so the read stays cheap), then
  // measure it.
  const nextContentWidth = `${documentWidth}px`;
  if (minimapContent.style.width !== nextContentWidth) {
    minimapContent.style.width = nextContentWidth;
    invalidateMinimapCloneMeasuredGeometry();
  }
  // Scroll frames reuse the height measured for this clone/width generation.
  // Non-scroll callers invalidate it so font, resize, restore, and rebuild paths
  // retain the existing fresh-measure behavior without a forced read per scroll.
  if (options.layoutState === undefined) {
    invalidateMinimapCloneMeasuredGeometry();
  }
  if (minimapContentHeight === null) {
    minimapContentHeight = minimapContent.scrollHeight;
  }
  const contentHeight = minimapContentHeight > 0 ? minimapContentHeight : documentScrollHeight;

  // Map document→clone position through the BLOCK INDEX (identical in document
  // and clone), which is drift-free under content-visibility — unlike the
  // floating root.scrollHeight, whose live reshaping made a single dimensionless
  // scrollProgress mis-place both content and thumb (runtime-measured: up to
  // ~11k px drift, sign-flipping by scroll direction). The legacy floating-
  // progress path is kept as the fallback when no block anchor is available
  // (no annotated blocks, missing/mismatched clone block during a rebuild).
  let layout: MinimapViewportLayout | null;
  // Block-anchor drives the POSITION (anchor.topY); the thumb HEIGHT stays on the
  // stable document viewport height so it cannot jump/stretch during fast drag.
  const topBlockIndex = options.layoutState?.topBlockIndex ?? findTopVisibleBlockIndex();
  const anchorTopY = getDocumentViewportTopCloneY(minimapContent, topBlockIndex);
  if (anchorTopY !== null) {
    layout = calculateMinimapViewportLayout({
      minimapWidth,
      minimapHeight,
      documentWidth,
      documentHeight: contentHeight,
      viewportHeight,
      scrollTop: anchorTopY
    });
  } else {
    const realMaxScrollTop = Math.max(0, documentScrollHeight - viewportHeight);
    const scrollProgress = realMaxScrollTop > 0
      ? Math.min(1, Math.max(0, (options.layoutState?.scrollTop ?? root.scrollTop) / realMaxScrollTop))
      : 0;
    const contentScrollTop = scrollProgress * Math.max(0, contentHeight - viewportHeight);
    layout = calculateMinimapViewportLayout({
      minimapWidth,
      minimapHeight,
      documentWidth,
      documentHeight: contentHeight,
      viewportHeight,
      scrollTop: contentScrollTop
    });
  }
  if (!layout) {
    currentMinimapLayout = null;
    return;
  }

  currentMinimapLayout = layout;
  minimapContent.style.transform = layout.transform;
  // width already set above (same value as layout.contentWidth) for measurement
  minimapViewport.style.transform = `translateY(${layout.thumbTop}px)`;
  minimapViewport.style.height = `${layout.thumbHeight}px`;
}

function getCurrentMinimapThumbTravel(): number {
  if (currentMinimapLayout) {
    return Math.max(1, currentMinimapLayout.thumbTravel);
  }

  const minimapHeight = minimapRoot?.clientHeight ?? 0;
  return Math.max(1, minimapHeight - 22);
}

function scrollFromMinimapClientY(clientY: number): void {
  if (!minimapRoot) {
    return;
  }

  const root = document.scrollingElement ?? document.documentElement;
  const rect = minimapRoot.getBoundingClientRect();
  const minimapY = Math.max(0, Math.min(rect.height, clientY - rect.top));

  // [block-anchor inverse] Click-jump: invert the forward minimap-space mapping
  // (rawThumbTop = scrollTop*scale + contentTranslateY) to the clone-space Y
  // under the cursor, then resolve that to the document block at that Y, so the
  // click lands on the block the user actually pointed at (the linear inverse
  // below would land on the wrong block now that the forward map is non-linear).
  // A bounded rAF settle re-aims once an off-screen content-visibility-collapsed
  // target block renders its true height (the first pass used the c-v estimate).
  // NOTE: the pan/grab DRAG (handleMinimapPointerMove) uses the same block-anchor
  // math on its primary path; only its fallback, taken when no clone layout is
  // available, is still linear. It cannot lean on the scroll-driven update either —
  // that is suppressed for the whole gesture — so it pins both minimap surfaces
  // itself. This note previously claimed the drag was linear WITH live feedback;
  // both halves had stopped being true.
  if (currentMinimapLayout && minimapContent) {
    const cloneYTarget = (minimapY - currentMinimapLayout.contentTranslateY) / currentMinimapLayout.scale;
    const firstTarget = docScrollTopForCloneY(root, cloneYTarget);
    if (firstTarget !== null) {
      window.scrollTo({ top: firstTarget, behavior: "instant" as ScrollBehavior });
      let attempts = 0;
      const refine = () => {
        if (++attempts > 3) return;
        const next = docScrollTopForCloneY(root, cloneYTarget);
        if (next !== null && Math.abs(next - root.scrollTop) > 2) {
          window.scrollTo({ top: next, behavior: "instant" as ScrollBehavior });
          window.requestAnimationFrame(refine);
        }
      };
      window.requestAnimationFrame(refine);
      return;
    }
  }

  // Fallback (legacy linear, bit-identical to pre-block-anchor): cursor at
  // minimap_y maps linearly to scrollTop so the viewport indicator's top ends
  // up at minimap_y. Used when no block-anchor layout/clone is available.
  const thumbTravel = getCurrentMinimapThumbTravel();
  const maxScrollTop = Math.max(0, root.scrollHeight - root.clientHeight);
  const targetScrollTop = (Math.min(minimapY, thumbTravel) / thumbTravel) * maxScrollTop;
  const clamped = Math.max(0, Math.min(maxScrollTop, targetScrollTop));
  window.scrollTo({ top: clamped, behavior: "instant" as ScrollBehavior });
}

function scrollToProgress(progressPercent: number): void {
  const root = document.scrollingElement ?? document.documentElement;
  const maximum = Math.max(0, root.scrollHeight - root.clientHeight);
  const progress = Number.isFinite(progressPercent) ? Math.max(0, Math.min(100, progressPercent)) : 0;
  window.scrollTo({ top: maximum * (progress / 100), behavior: "instant" as ScrollBehavior });
}

// Pointer-down records start state but does NOT scroll yet. Tap-vs-drag is
// distinguished on the first pointer-move that exceeds MINIMAP_DRAG_THRESHOLD_PX.
// - Below threshold (and on pointer-up while still tentative): treat as a
//   tap → centered click-jump (existing scrollbar-trough-click behavior).
// - At/above threshold: switch to "panning" mode — drag DOWN on the minimap
//   pulls the document content DOWN (i.e., scrolls scrollTop UP), so the
//   point under the cursor stays anchored. Pan/grab UX, like dragging a
//   paper map under a fixed crosshair. Opposite direction from a scrollbar.
function handleMinimapPointerDown(event: PointerEvent): void {
  minimapDragging = true;
  minimapDragStartClientY = event.clientY;
  const root = document.scrollingElement ?? document.documentElement;
  minimapDragStartScrollTop = root.scrollTop;
  minimapDragMode = "tentative";
  // Record where inside the viewport indicator the user grabbed (minimap-local Y)
  // so panning can keep that point under the cursor instead of drifting.
  minimapDragGrabOffset = 0;
  if (minimapRoot && minimapViewport) {
    const rootTop = minimapRoot.getBoundingClientRect().top;
    const thumbTop = minimapViewport.getBoundingClientRect().top - rootTop;
    minimapDragGrabOffset = (event.clientY - rootTop) - thumbTop;
  }
  minimapRoot?.setPointerCapture(event.pointerId);
  event.preventDefault();
}

function isMinimapPanningDrag(): boolean {
  return minimapDragging && minimapDragMode === "panning";
}

function handleMinimapPointerMove(event: PointerEvent): void {
  if (!minimapDragging || minimapDragStartClientY === null) {
    return;
  }

  const delta = event.clientY - minimapDragStartClientY;
  if (minimapDragMode === "tentative" && Math.abs(delta) < MINIMAP_DRAG_THRESHOLD_PX) {
    return;
  }
  if (minimapDragMode === "tentative") {
    minimapDragMode = "panning";
    minimapDragSuppressedScrollFrames = 0;
    minimapDragFinalFlushPending = false;
    emitMinimapDragSuppressPerfMark("mm-minimap-drag-suppress-start", {
      startScrollTop: minimapDragStartScrollTop,
    });
  }

  const root = document.scrollingElement ?? document.documentElement;
  const maxScrollTop = Math.max(0, root.scrollHeight - root.clientHeight);

  // Block-anchor drag: keep the grabbed point of the viewport indicator under the
  // cursor. The indicator's top is thumbTop = anchorTopY * thumbSlope (the UNCLAMPED
  // forward map in minimapLayout.ts; thumbSlope = scale - overflowHeight/maxScroll,
  // NOT scale, because contentTranslateY itself moves with the scroll). So to put the
  // thumb top at desiredThumbTop we need anchorTopY = desiredThumbTop / thumbSlope,
  // then resolve that clone-Y to a document scrollTop through the block-index map.
  // (The earlier attempt used the click "content-under-cursor" inverse — divide by
  // scale, subtract a constant contentTranslateY — which has the WRONG slope and made
  // the drift worse the farther you dragged.)
  if (minimapRoot && minimapViewport && currentMinimapLayout && minimapContent && currentMinimapLayout.thumbSlope > 0) {
    const rootTop = minimapRoot.getBoundingClientRect().top;
    const desiredThumbTop = event.clientY - rootTop - minimapDragGrabOffset;
    const cloneY = desiredThumbTop / currentMinimapLayout.thumbSlope;
    const target = docScrollTopForCloneY(root, cloneY);
    if (target !== null) {
      window.scrollTo({ top: Math.max(0, Math.min(maxScrollTop, target)), behavior: "instant" as ScrollBehavior });

      // Optimistic pin of BOTH surfaces, from the one cursor-derived quantity above.
      // updateMinimapViewport — which normally writes both — is suppressed for the whole
      // panning drag, so a surface left unpinned simply freezes until pointerup. The
      // indicator has been pinned since 250bd01; the content was not, which froze the
      // thumbnail under a moving indicator and made it point at the wrong region.
      //
      // cloneY is exactly what the canonical path receives as its scrollTop. Solving the
      // forward map (minimapLayout.ts:65, rawThumbTop = scrollTop*scale + contentTranslateY)
      // at rawThumbTop = desiredThumbTop gives contentTranslateY = desiredThumbTop -
      // cloneY*scale, and the [-overflowHeight, 0] clamp reproduces the scrollProgress
      // clamp. So the release flush writes the SAME value: no snap, by construction.
      //
      // Feed the UNCLAMPED desiredThumbTop here, NOT pinnedTop below. Where thumbTravel is
      // capped by maximumClampedThumbTop rather than maximumRawThumbTop the two differ, and
      // reusing pinnedTop under-pans the content by up to ~13 px.
      //
      // Costs one style write per move and nothing else: no geometry read, no layout
      // (measured 0 layouts over ~49k writes, 0.0033 ms each), and the clone cannot realize
      // content-visibility because those rules are scoped to body > main.mm-document and the
      // clone hangs below aside.mm-minimap.
      const pinnedContentTranslateY = Math.max(
        -currentMinimapLayout.overflowHeight,
        Math.min(0, desiredThumbTop - cloneY * currentMinimapLayout.scale));
      minimapContent.style.transform =
        `translateY(${pinnedContentTranslateY}px) scale(${currentMinimapLayout.scale})`;

      const pinnedTop = Math.max(0, Math.min(currentMinimapLayout.thumbTravel, desiredThumbTop));
      minimapViewport.style.transform = `translateY(${pinnedTop}px)`;
      event.preventDefault();
      return;
    }
  }

  // Fallback (legacy linear): no block-anchor layout/clone available.
  const thumbTravel = getCurrentMinimapThumbTravel();
  const scrollDelta = delta * (maxScrollTop / thumbTravel);
  const clampedScrollTop = Math.max(0, Math.min(maxScrollTop, minimapDragStartScrollTop + scrollDelta));
  window.scrollTo({ top: clampedScrollTop, behavior: "instant" as ScrollBehavior });
  event.preventDefault();
}

function handleMinimapPointerUp(event: PointerEvent): void {
  if (!minimapDragging) {
    return;
  }
  const wasTap = minimapDragMode === "tentative";
  const wasPanning = minimapDragMode === "panning";
  minimapDragging = false;
  minimapDragStartClientY = null;
  minimapDragMode = "tentative";
  try {
    minimapRoot?.releasePointerCapture(event.pointerId);
  } catch {
    // Pointer capture may already be gone after WebView focus changes.
  }
  if (wasTap) {
    // Below drag threshold — treat as click → centered jump.
    scrollFromMinimapClientY(event.clientY);
  }
  if (wasPanning) {
    minimapDragFinalFlushPending = true;
    queuePostScroll(currentDocumentRenderId);
    if (shouldQueuePreviewSourceLinePost(viewerChromeEnabled)) {
      queuePreviewSourceLinePost();
    }
  }
}

function queueMinimapViewportUpdate(layoutState?: CachedLayoutState, perfMarkName?: string): void {
  if (layoutState !== undefined) {
    pendingMinimapViewportLayoutState = { ...layoutState };
  } else {
    invalidateMinimapCloneMeasuredGeometry();
  }
  if (minimapViewportFrameRequested) {
    return;
  }

  minimapViewportFrameRequested = true;
  minimapViewportFrameHandle = window.requestAnimationFrame(() => {
    minimapViewportFrameHandle = undefined;
    minimapViewportFrameRequested = false;
    const queuedLayoutState = pendingMinimapViewportLayoutState;
    pendingMinimapViewportLayoutState = null;
    updateMinimapViewport(queuedLayoutState === null ? {} : { layoutState: queuedLayoutState });
    if (perfMarkName) {
      postPerfMark(perfMarkName);
    }
  });
}

function queueMinimapRefreshAfterLayoutSettles(): void {
  window.clearTimeout(minimapRefreshTimer);
  minimapRefreshTimer = window.setTimeout(() => {
    // The panning-drag suppression (269cc51) is read HERE, on the frame the work
    // would actually run, not where the debounce was armed: a drag that begins
    // inside the pre-existing 100 ms window is exactly the case an arm-time read
    // misses. Dropping — not deferring — because the release path already runs a
    // canonical update: handleMinimapPointerUp clears minimapDragging and THEN
    // calls queuePostScroll, so that postScroll is unsuppressed and its
    // layoutState reaches queueMinimapViewportUpdate through the coalescer.
    // Re-arming the debounce instead would be time-based drag coordination,
    // which this repository forbids outright.
    // (Symbol names, not line numbers: anchors in this file drift.)
    if (isMinimapPanningDrag()) {
      return;
    }
    // Stage 2 decoupling: only viewport update on resize; content rebuild
    // is driven by content-change OR Phase B (Task 15) — not by layout settling.
    queueMinimapViewportUpdate();
  }, MINIMAP_REFRESH_DEBOUNCE_MS);
}

function cancelDeferredMinimapContentRefresh(invalidate = true): void {
  if (invalidate) {
    ++progressiveMinimapRefreshGeneration;
  }

  const handle = minimapDeferredContentRefreshHandle;
  minimapDeferredContentRefreshHandle = null;
  if (!handle) {
    return;
  }

  if (handle.kind === "idle") {
    (window as Window & { cancelIdleCallback?: (id: number) => void }).cancelIdleCallback?.(handle.id);
  } else {
    window.clearTimeout(handle.id);
  }
}

function queueMinimapContentRefreshAfterLayoutSettles(phase: "A" | "B" = "A"): void {
  cancelDeferredMinimapContentRefresh();
  window.clearTimeout(minimapContentRefreshTimer);
  minimapContentRefreshTimer = window.setTimeout(() => {
    minimapContentRefreshTimer = undefined;
    refreshMinimapContent(phase);
  }, MINIMAP_REFRESH_DEBOUNCE_MS);
}

function queueProgressiveMinimapAppendRefresh(message: Extract<HostMessage, { type: "append-document" }>): void {
  if (message.html.length === 0) {
    return;
  }

  const generation = ++progressiveMinimapRefreshGeneration;
  const renderId = message.renderId;
  cancelDeferredMinimapContentRefresh(false);

  const run = () => {
    minimapDeferredContentRefreshHandle = null;
    if (generation !== progressiveMinimapRefreshGeneration) {
      return;
    }

    if (
      renderId !== undefined
      && currentDocumentRenderId !== null
      && renderId !== currentDocumentRenderId
    ) {
      postPerfMark("mm-minimap-progressive-append-stale", {
        renderId,
        currentRenderId: currentDocumentRenderId
      });
      return;
    }

    emitMark("mm-minimap-progressive-append-start", { renderId: renderId ?? null });
    postPerfMark("mm-minimap-progressive-append-start", { renderId: renderId ?? null });
    // RESTORE (455c485): rebuild the FULL clone from the completed document so it holds every
    // block. The incremental append only added the final chunk, leaving the clone stuck at its
    // early partial block count, so its measured height and content stopped far short.
    refreshMinimapContent("A");
    emitMark("mm-minimap-progressive-append-end", {
      renderId: renderId ?? null,
      documentHeight: minimapDocumentHeight,
    });
    postPerfMark("mm-minimap-progressive-append-end", {
      renderId: renderId ?? null,
      documentHeight: minimapDocumentHeight,
    });
  };

  const requestIdle = (window as Window & {
    requestIdleCallback?: (callback: () => void, options?: { timeout?: number }) => number;
  }).requestIdleCallback;
  if (requestIdle) {
    minimapDeferredContentRefreshHandle = {
      kind: "idle",
      id: requestIdle(run, { timeout: 1200 }),
    };
    return;
  }

  minimapDeferredContentRefreshHandle = {
    kind: "timeout",
    id: window.setTimeout(run, 160),
  };
}

// Coalesces resize-time reactive work to at most one synchronous-layout pass
// per frame. Both `window.addEventListener("resize", ...)` and the
// ResizeObserver watching .mm-document + body route through this. Without
// coalescing, a fast window-edge drag fires getBoundingClientRect() reads on
// every event, causing the width-handle to snap visibly each tick. The actual
// minimap viewport update is itself rAF-coalesced via queueMinimapViewportUpdate
// (single token); coalescing the synchronous-layout reads here is the missing
// piece for stable chrome positions during drag.
function scheduleResizeReactions(): void {
  if (resizeReactFrameRequested) {
    return;
  }

  if (modeRevealPrepared) {
    return;
  }

  resizeReactFrameRequested = true;
  window.requestAnimationFrame(() => {
    resizeReactFrameRequested = false;
    if (widthHandleDragging) {
      // The drag pipeline owns width preview during pointer drag and performs
      // canonical handle/minimap reconciliation on release.
      // Resize ticks during drag must not double-process.
      return;
    }
    updateWidthHandlePositionForCurrentLayout();
    // The minimap half — and ONLY the minimap half — is suppressed during a
    // panning drag. `updateMinimapViewport` is one of the four things 269cc51
    // exists to keep out of drag frames; the width-handle reposition above is
    // not, and it must stay. Unlike the width drag — whose release path
    // (handleWidthHandlePointerUp / cancelWidthHandleDrag) calls
    // updateWidthHandlePosition itself — handleMinimapPointerUp runs NO handle
    // reconciliation, so widening this gate to cover the line above would strand
    // the handle at a stale x whenever the document resized mid-pan.
    if (isMinimapPanningDrag()) {
      return;
    }
    queueMinimapViewportUpdate();
  });
}

type AppliedReadingPreferences = {
  fontFamily: FontFamilyMode;
  fontSize: number;
  lineHeight: number;
  maxWidth: number;
  minimapMode: MinimapMode;
  viewerChromeEnabled: boolean;
  documentScrollEnabled: boolean;
  wheelProxyEnabled: boolean;
  widthResizerVisibility: WidthResizerVisibility;
};

// Which fields the not-yet-deferred half still owes work for. Computed by
// publishReadingPreferences at the moment it applies Phase A, because that is
// the moment `lastAppliedReadingPreferences` moves — a diff taken any later
// would compare `next` against itself and report "nothing changed", silently
// disabling Phase B.
type ReadingPreferenceChanges = {
  fontFamily: boolean;
  fontSize: boolean;
  lineHeight: boolean;
  maxWidth: boolean;
  minimapMode: boolean;
  viewerChrome: boolean;
  documentScroll: boolean;
  wheelProxy: boolean;
  widthResizerVisibility: boolean;
};

let lastAppliedReadingPreferences: AppliedReadingPreferences | null = null;
let pendingReadingPreferences: AppliedReadingPreferences | null = null;
let pendingReadingPreferenceChanges: ReadingPreferenceChanges | null = null;
// The before-image the first-prefs bootstrap is gated on. It used to be a local
// snapshot taken one line above the flag raise; it is module state now only
// because the raise can happen a frame before the flush that consumes it.
// Cleared by the flush, never by the publish, so the bootstrap decision keeps
// running on exactly the frame it ran on before.
let pendingFirstHostPreferencesArrival = false;
let pendingReadingPreferencesSkipFrameWait = false;
let applyPrefsFrameRequested = false;
// Host-provided floor for max-width during drag (mirrors host's clamp).
// Without it, drag preview can dip below host's min and snap wider on release.
const RENDERER_FALLBACK_MIN_MAX_WIDTH = 320;
let hostMinMaxWidth = RENDERER_FALLBACK_MIN_MAX_WIDTH;
let heavyLiveUpdateTimer: number | undefined;
const HEAVY_LIVE_UPDATE_DEBOUNCE_MS = 80;

function normalizeFontFamilyMode(value: string | undefined): FontFamilyMode {
  if (value === "sans" || value === "mono") return value;
  return "serif";
}

// Single canonical live-preference application:
//   Step 1 — stash latest desired values; coalesce rapid IPC bursts via rAF
//   Step 2 (rAF) — diff vs last-applied → Phase A (sync CSS) → Phase B (debounced)
// Coalescing matters on heavy docs: each delta causes a CSS reflow over the
// whole document, and when reflow takes >16ms the browser naturally skips rAFs
// until done — so apply rate self-throttles to what the device can sustain.
// One pipeline, one fast path, data-driven by which fields actually changed.
function applyReadingPreferences(message: Extract<HostMessage, { type: "reading-preferences" }>): void {
  if (typeof message.minMaxWidth === "number" && Number.isFinite(message.minMaxWidth) && message.minMaxWidth > 0) {
    hostMinMaxWidth = message.minMaxWidth;
  }
  const next: AppliedReadingPreferences = {
    fontFamily: normalizeFontFamilyMode(message.fontFamily),
    fontSize: message.fontSize,
    lineHeight: message.lineHeight,
    maxWidth: message.maxWidth,
    minimapMode: message.minimapMode,
    viewerChromeEnabled: message.viewerChromeEnabled ?? true,
    documentScrollEnabled: message.documentScrollEnabled ?? true,
    wheelProxyEnabled: message.wheelProxyEnabled ?? false,
    widthResizerVisibility: normalizeWidthResizerVisibility(message.widthResizerVisibility),
  };
  pendingReadingPreferences = next;
  pendingReadingPreferencesSkipFrameWait =
    pendingReadingPreferencesSkipFrameWait || message.skipFrameWait === true;
  // The FIRST reading-preferences message is not a live update — it is the
  // renderer's transition from built-in defaults (minimapMode "off" :126,
  // viewerChromeEnabled false :224, hasReceivedHostPreferences false :127) to
  // host truth, and it must be atomic with its own arrival. Deferring it to a
  // frame made "the host has told us" and "we act on what the host told us" two
  // separate instants, and the host posts reading-preferences and load-document
  // back-to-back (ApplicateWebMarkdownDocumentView.HandleWebMessageBody raises
  // the shell gate in its `document-ready` shell arm, through the
  // RunContinuationsAsynchronously TCS that QueueRenderShellAsync creates, and
  // calls SendReadingPreferences in that same arm, so both are queued
  // before the load's continuation runs). Two messages posted back-to-back have
  // no frame between them, so the load's chrome pass read the DEFAULTS and
  // refused the minimap with `host-prefs-missing`; the frame then arrived, the
  // minimap turned on, and `body.mm-has-minimap` added 168 px to the document's
  // own max-width and padding-right AFTER the document was already on screen.
  //
  // Publishing here, and only on the first arrival, changes nothing about WHEN
  // the deferred half runs: the rAF below is still queued, still carries Phase B
  // and the first-prefs bootstrap, and still sees `hadHostPreferences === false`
  // via pendingFirstHostPreferencesArrival. Live updates keep the coalescing
  // above verbatim — they are value changes inside an already-published
  // contract, and no reader denies on them.
  if (!hasReceivedHostPreferences) {
    publishReadingPreferences(next);
  } else if (!next.viewerChromeEnabled) {
    viewerChromeEnabled = false;
    applyViewerChromeState();
    updateMinimapVisibility(true);
    updateWidthHandlePositionForCurrentLayout();
  }
  if (applyPrefsFrameRequested) return;
  applyPrefsFrameRequested = true;
  requestAnimationFrame(flushPendingReadingPreferences);
}

// Phase A — presentation. Extracted from flushPendingReadingPreferences so the
// arrival owner can run it in the task the message arrived in; the flush still
// calls it for every message that did NOT already publish.
//
// Writers, enumerated by name (not by call shape) — both sets verified:
//   hasReceivedHostPreferences: publishReadingPreferences — this function — is
//     the ONLY writer past the module-scope `false` initializer. The arrival
//     flag and the values it vouches for therefore cannot be published apart.
//   lastAppliedReadingPreferences: publishReadingPreferences is the only writer
//     of the WHOLE record and the only one on the preferences path, but it is
//     NOT the only writer. Two width-drag syncs also write it, each replacing
//     the single `maxWidth` field: handleWidthHandlePointerUp and
//     cancelWidthHandleDrag. Both exist because the drag applies
//     --mm-document-max-width directly, bypassing this path, so the tracked
//     value must be re-synced to the DOM or the next host echo diffs against a
//     stale width and skips re-applying it. Do not reason about this value as
//     if only this function moved it — the maxWidth field can change under you
//     between two calls here without any host message.
function publishReadingPreferences(next: AppliedReadingPreferences): void {
  const prev = lastAppliedReadingPreferences;
  const changes: ReadingPreferenceChanges = {
    fontFamily: !prev || prev.fontFamily !== next.fontFamily,
    fontSize: !prev || prev.fontSize !== next.fontSize,
    lineHeight: !prev || prev.lineHeight !== next.lineHeight,
    maxWidth: !prev || prev.maxWidth !== next.maxWidth,
    minimapMode: !prev || prev.minimapMode !== next.minimapMode,
    viewerChrome: !prev || prev.viewerChromeEnabled !== next.viewerChromeEnabled,
    documentScroll: !prev || prev.documentScrollEnabled !== next.documentScrollEnabled,
    wheelProxy: !prev || prev.wheelProxyEnabled !== next.wheelProxyEnabled,
    widthResizerVisibility: !prev || prev.widthResizerVisibility !== next.widthResizerVisibility,
  };
  const owed = pendingReadingPreferenceChanges;
  // OR, not replace: when the first arrival publishes here and a second message
  // lands in the same frame, the flush publishes the second one too, and Phase B
  // owes the union. Replacing would drop the first message's fields.
  pendingReadingPreferenceChanges = owed === null ? changes : {
    fontFamily: owed.fontFamily || changes.fontFamily,
    fontSize: owed.fontSize || changes.fontSize,
    lineHeight: owed.lineHeight || changes.lineHeight,
    maxWidth: owed.maxWidth || changes.maxWidth,
    minimapMode: owed.minimapMode || changes.minimapMode,
    viewerChrome: owed.viewerChrome || changes.viewerChrome,
    documentScroll: owed.documentScroll || changes.documentScroll,
    wheelProxy: owed.wheelProxy || changes.wheelProxy,
    widthResizerVisibility: owed.widthResizerVisibility || changes.widthResizerVisibility,
  };

  const fontFamilyChanged = changes.fontFamily;
  const fontSizeChanged = changes.fontSize;
  const lineHeightChanged = changes.lineHeight;
  const maxWidthChanged = changes.maxWidth;
  const minimapModeChanged = changes.minimapMode;
  const viewerChromeChanged = changes.viewerChrome;
  const documentScrollChanged = changes.documentScroll;
  const wheelProxyChanged = changes.wheelProxy;
  const widthResizerVisibilityChanged = changes.widthResizerVisibility;

  // Arrival is a fact the moment we hold `next`, so record it BEFORE any work
  // that reads it. Phase A calls updateWidthHandlePositionForCurrentLayout on
  // both branches of `viewerChromeChanged`, and its `hidden` predicate
  // (updateWidthHandlePosition / ...FromCssModel) reads
  // hasReceivedHostPreferences. Raising the flag after those calls made the
  // function announce that preferences had arrived having just acted as though
  // they had not: when the host delivers reading-preferences and load-document
  // in ONE task the load's settle owner (initialVisibleReady.then, which raises
  // hasInitialLayoutSettled and re-runs the write) runs BEFORE this frame, so
  // nothing re-ran the write afterwards and the handle stayed hidden for the
  // life of the document. Same defect class as the cached-restore reveal.
  // The before-image moves WITH the raise: it is what the first-prefs bootstrap
  // is gated on, so the two are one transaction and splitting them would disable
  // that bootstrap entirely. It is recorded into module state rather than a local
  // because the raise now happens in the arrival task while the bootstrap still
  // runs on the frame — the flush reads it there, so the bootstrap's timing and
  // its answer are both unchanged.
  if (!hasReceivedHostPreferences) {
    pendingFirstHostPreferencesArrival = true;
    hasReceivedHostPreferences = true;
  }

  // Phase A — presentation (cheap, synchronous).
  const root = document.documentElement;
  if (fontFamilyChanged) root.dataset.mmFontFamily = next.fontFamily;
  if (fontSizeChanged) root.style.setProperty("--mm-document-font-size", `${next.fontSize}px`);
  if (lineHeightChanged) root.style.setProperty("--mm-document-line-height", `${next.lineHeight}`);
  // Width drag owns its own local preview via handleWidthHandlePointerMove;
  // skip applying host's echo during drag so the column doesn't snap.
  // Not `root`: --mm-document-max-width is declared on the live document root, its
  // only consumer. See readDocumentMaxWidthDeclaration for why.
  if (maxWidthChanged && !widthHandleDragging) {
    writeDocumentMaxWidthDeclaration(next.maxWidth);
  }
  if (minimapModeChanged) minimapMode = next.minimapMode;
  if (viewerChromeChanged) {
    viewerChromeEnabled = next.viewerChromeEnabled;
    applyViewerChromeState();
    // Anti-blink for edit/reading toggle. When chrome flips to false
    // (entering edit-preview), minimap + width-handle must hide in this
    // synchronous Phase-A rather than waiting for the 80 ms scheduleHeavy-
    // LiveUpdate timer that eventually runs queueMinimapViewportUpdate
    // → updateMinimapVisibility. The delayed path leaves them painted
    // from the prior viewer state for ~80–180 ms after the toggle
    // ("minimap+resizer не успевают спрятаться, из-за этого
    // перерисовывается render"). updateMinimapVisibility is idempotent;
    // updateWidthHandlePosition reads viewerChromeEnabled for its
    // hidden flag. For the chrome=true (entering reader) direction
    // we keep the heavy-update path for minimap (shouldShowMinimap
    // requires policy + layout signals that may not be ready in
    // Phase A), but call updateWidthHandlePosition synchronously on
    // BOTH branches — without the chrome=true call the width-handle
    // stays hidden after edit→viewer round-trip because
    // hasInitialLayoutSettled remains true (correct, doc settled
    // previously) yet nothing fires updateWidthHandlePosition on the
    // chrome=true branch unless minimap visibility flips or window
    // is resized (Codex polish-05 r1 finding).
    if (!viewerChromeEnabled) {
      updateMinimapVisibility(true);
      updateWidthHandlePositionForCurrentLayout();
    } else {
      updateWidthHandlePositionForCurrentLayout();
    }
  }
  if (documentScrollChanged) {
    documentScrollEnabled = next.documentScrollEnabled;
    applyDocumentScrollState();
  }
  if (wheelProxyChanged) {
    wheelProxyEnabled = next.wheelProxyEnabled;
  }
  if (widthResizerVisibilityChanged) {
    widthResizerVisibility = next.widthResizerVisibility;
    const widthResizerClasses = getWidthResizerVisibilityClasses(widthResizerVisibility);
    document.body.classList.toggle(WIDTH_RESIZER_ALWAYS_CLASS, widthResizerClasses.alwaysClass);
  }

  lastAppliedReadingPreferences = next;

  // Width handle anchor depends purely on .mm-document size + body size →
  // observed by the canonical ResizeObserver wired in DOMContentLoaded. The
  // explicit per-pref-change call here was redundant defensive code from
  // an earlier era when there was no observer; removed for one-path clarity.
}

function flushPendingReadingPreferences(): void {
  applyPrefsFrameRequested = false;
  const next = pendingReadingPreferences;
  pendingReadingPreferences = null;
  if (next) {
    // Idempotent by construction, and that is load-bearing rather than
    // incidental: when the first arrival already published this same record,
    // every `*Changed` guard below diffs `next` against itself, reports false,
    // and Phase A writes nothing a second time. Publishing here unconditionally
    // is what keeps ONE owner for the arrival flag and the values — do not
    // "optimize" it into a has-published flag, which would be a second copy of
    // the same fact.
    publishReadingPreferences(next);
  }

  const changes = pendingReadingPreferenceChanges;
  const skipFrameWait = pendingReadingPreferencesSkipFrameWait;
  const hadHostPreferences = !pendingFirstHostPreferencesArrival;
  pendingReadingPreferenceChanges = null;
  pendingReadingPreferencesSkipFrameWait = false;
  pendingFirstHostPreferencesArrival = false;
  // Nothing owed. Reached by the mode-settle-probe's direct calls when the queue
  // is already drained, exactly as the `!next` early return did before.
  if (!changes) return;

  const fontFamilyChanged = changes.fontFamily;
  const fontSizeChanged = changes.fontSize;
  const lineHeightChanged = changes.lineHeight;
  const maxWidthChanged = changes.maxWidth;
  const minimapModeChanged = changes.minimapMode;
  const viewerChromeChanged = changes.viewerChrome;

  // Phase B — heavy work (minimap viewport recompute). Only schedule when a
  // layout-affecting field actually changed; debounce so rapid slider drags
  // coalesce to one recompute per quiet period instead of one per IPC frame.
  // widthResizerVisibility changes only handle opacity → no minimap impact.
  const layoutAffectingChange = fontFamilyChanged
    || fontSizeChanged
    || lineHeightChanged
    || maxWidthChanged
    || minimapModeChanged
    || viewerChromeChanged;
  if (layoutAffectingChange) {
    invalidateMinimapCloneMeasuredGeometry();
    if (!minimapSourceReady && shouldBuildDetailedMinimapContent().allowed) {
      queueMinimapContentRefreshAfterLayoutSettles();
    } else {
      scheduleHeavyLiveUpdate();
    }
  }

  const suppressFirstPrefsBootstrap =
    !hadHostPreferences
    && firstPrefsBootstrapSuppressedByLoadGeneration === initialRenderPipelineGeneration;
  if (!hadHostPreferences) {
    firstPrefsBootstrapSuppressedByLoadGeneration = null;
  }
  if (!hadHostPreferences && !suppressFirstPrefsBootstrap) {
    // First reading-preferences — the pipeline owns layout-ready; heavy
    // Mermaid/code-block enhancement is deferred behind the first readable
    // paint so large full-DOM documents do not block on off-screen work.
    const pipelineGeneration = ++initialRenderPipelineGeneration;
    // Snapshot the render this bootstrap pipeline belongs to HERE (construction time). Reading
    // the global inside the callback would let a later document's id be stamped on this
    // pipeline's layout-ready — see scheduleLayoutReady.
    const bootstrapRenderId = currentDocumentRenderId;
    void runInitialRenderPipeline({
      getCurrentTheme,
      applyTheme,
      initMermaidWithTheme,
      renderMath,
      renderMermaid,
      renderCodeBlocks,
      deferPostReadyWork: deferPostReadyEnhancements,
      scheduleLayoutReady: () => {
        initialRenderPipelineCompleted = true;
        scheduleLayoutReady(skipFrameWait, bootstrapRenderId);
      },
      postPerfMark,
      notifyPostReadyEnhancementsComplete: () => {
        // Echo the C#-authoritative renderId (stored on load-document /
        // load-cached-document) so the host's reveal gate
        // (HandlePostReadyEnhancementsComplete, which rejects renderId-less
        // messages) accepts it. Without this the initial-render-pipeline path
        // posted no renderId → _postReadyEnhancementsComplete never set →
        // document-reveal-ready never fired → startup cover released only by
        // the 15s fallback (~16-18s startup on docs requiring post-ready).
        // `?? undefined` preserves the prior behavior if no load set the id.
        postPostReadyEnhancementsComplete(currentDocumentRenderId ?? undefined, undefined, undefined);
      },
      isCurrent: () => pipelineGeneration === initialRenderPipelineGeneration,
    });
  }

  // Live updates intentionally do NOT call scheduleLayoutReady(). The host's
  // SendReadingPreferences no longer resets _awaitingLayoutReady on live
  // updates, so re-emitting it would only add per-frame IPC noise.
}

function scheduleHeavyLiveUpdate(): void {
  if (heavyLiveUpdateTimer !== undefined) {
    window.clearTimeout(heavyLiveUpdateTimer);
  }
  heavyLiveUpdateTimer = window.setTimeout(() => {
    heavyLiveUpdateTimer = undefined;
    queueMinimapViewportUpdate();
  }, HEAVY_LIVE_UPDATE_DEBOUNCE_MS);
}

// Cancellation owner for the deferred minimap *viewport* pipeline — the
// counterpart of cancelDeferredMinimapContentRefresh, which already owns the
// deferred *content* pipeline. Both are called from
// resetModuleGlobalsForLoadDocument, the single document lifecycle owner that
// `load-document`, `load-cached-document` and `clear-document` all route
// through. That owner already cancelled layoutReadyTimer,
// minimapContentRefreshTimer, cachedGeometryRefreshTimer,
// mermaidCacheResumeTimer and themeMermaidRefreshTimer; these three deferred
// entries were simply missed, so viewport work scheduled against a document
// that no longer exists stayed armed with no cancellation path at all.
// Declared here so every module-global it clears is lexically above it.
function cancelDeferredMinimapViewportWork(): void {
  if (minimapViewportFrameHandle !== undefined) {
    window.cancelAnimationFrame(minimapViewportFrameHandle);
    minimapViewportFrameHandle = undefined;
  }
  // Must be released together with the handle: leaving the flag latched would
  // make every later queueMinimapViewportUpdate early-return forever.
  minimapViewportFrameRequested = false;
  // The snapshot belongs to the outgoing document; never let it reach the next one.
  pendingMinimapViewportLayoutState = null;
  if (minimapRefreshTimer !== undefined) {
    window.clearTimeout(minimapRefreshTimer);
    minimapRefreshTimer = undefined;
  }
  if (heavyLiveUpdateTimer !== undefined) {
    window.clearTimeout(heavyLiveUpdateTimer);
    heavyLiveUpdateTimer = undefined;
  }
}

function handleHostMessage(raw: unknown): void {
  const message = raw as HostMessage;
  if (message.type === "host-shortcuts-reset") {
    resetHostShortcutsForModeSwitch?.();
    return;
  }

  if (message.type === "theme") {
    if (initialRenderPipelineCompleted) {
      void handleThemeChange(message.theme, message.requestId);
    } else {
      // Pre-pipeline theme — just set the attribute; the pipeline will
      // re-initialize Mermaid with the right theme when it runs.
      document.documentElement.dataset.theme = message.theme;
      postThemeAppliedAfterPaint(message.theme, message.requestId);
    }
    return;
  }

  if (message.type === "minimap-policy") {
    minimapPolicy = message.minimapPolicy;
    if (!minimapSourceReady && shouldBuildDetailedMinimapContent().allowed) {
      queueMinimapContentRefreshAfterLayoutSettles();
    } else {
      queueMinimapViewportUpdate();
    }
    return;
  }

  if (message.type === "reading-preferences") {
    applyReadingPreferences(message);
    return;
  }

  if (message.type === "scroll-to") {
    document.getElementById(message.anchor)?.scrollIntoView({ block: "start" });
    return;
  }

  if (message.type === "scroll-to-heading") {
    // Avalonia-side TOC click handler. The heading id matches the slug
    // used by MarkdownHeadingAnchorSlugger when generating <h1..h6 id="...">
    // in ApplicateHtmlMarkdownRenderer, so getElementById resolves the
    // exact heading the user clicked in the host-side TOC panel.
    const target = document.getElementById(message.id);
    if (target) {
      // The host arms a one-shot latch on the clicked id and swallows every
      // active-heading update until that id comes back (MainWindowViewModel
      // .TableOfContents.cs: ScrollToHeading arms it,
      // UpdateActiveHeadingFromRenderer swallows and then clears it) -- that is
      // how it avoids flickering the TOC through the headings the smooth scroll
      // passes over.
      //
      // But when the clicked heading is ALREADY the active one, scrollIntoView
      // moves nothing, so no intersection changes, so the observer below never
      // runs and nobody ever posts that id back. The latch then stays armed for
      // good and the TOC highlight stops following the reader.
      //
      // Runtime-proven: clicking the already-active heading produced 0 observer
      // callbacks and 0 posts, while clicking any other heading produced 4 of
      // each (.scratch/bug9/toc_probe.py). Note this is NOT the dedup at the
      // observer suppressing a post -- the observer is never invoked at all, so
      // clearing lastPostedActiveHeadingId would fix nothing.
      //
      // So answer directly for exactly that edge: the request IS the current
      // state, and only this handler can say so.
      if (message.id === lastPostedActiveHeadingId) {
        postHostMessage({ type: "active-heading-changed", id: message.id });
      }
      const reduceMotion = window.matchMedia("(prefers-reduced-motion: reduce)").matches;
      target.scrollIntoView({ behavior: reduceMotion ? ("instant" as ScrollBehavior) : "smooth", block: "start" });
    }
    return;
  }

  if (message.type === "scroll-to-source-line") {
    scrollToSourceLine(message.sourceLine);
    return;
  }

  if (message.type === "open-find-bar") {
    // Magnifier toolbar button — open the same find bar the Ctrl+F
    // keystroke would open. Toggle, so a second magnifier click closes it.
    findBarController?.toggle();
    return;
  }

  if (message.type === "host-scrollbar") {
    // When the Avalonia host installs its own overlay ScrollBar (edit mode
    // preview pane), hide the Chromium ::-webkit-scrollbar so the two
    // scrollbars don't compete visually and the host control is the only
    // visible scroll affordance. Wheel/touch/keyboard scrolling continues
    // to work natively because overflow-y stays auto.
    document.documentElement.dataset.mmHostScrollbar = message.active ? "on" : "off";
    return;
  }

  if (message.type === "scroll-to-progress") {
    scrollToProgress(message.progressPercent);
    return;
  }

  if (message.type === "scroll-by") {
    window.scrollBy({ top: message.deltaY, behavior: "instant" as ScrollBehavior });
    return;
  }

  if (message.type === "scroll-to-block") {
    const target = document.querySelector<HTMLElement>(
      `[data-mm-block-index="${message.blockIndex}"]`
    );
    if (target) {
      target.scrollIntoView({ block: "start", behavior: "instant" as ScrollBehavior });
    }
    return;
  }

  if (message.type === "load-document") {
    currentDocumentRenderId = message.renderId ?? null;
    const loadMessage: import("./loadDocument").LoadDocumentMessage = { html: message.html };
    if (message.documentName !== undefined) {
      loadMessage.documentName = message.documentName;
    }
    if (message.theme !== undefined) {
      loadMessage.theme = message.theme;
    }
    if (message.renderId !== undefined) {
      loadMessage.renderId = message.renderId;
    }
    if (message.skipFrameWait !== undefined) {
      loadMessage.skipFrameWait = message.skipFrameWait;
    }
    // PE r2 item G — propagate hasMermaid from the IPC payload (the host sends
    // it as load-document.hasMermaid, from the HasMermaidBlock that
    // ApplicateHtmlMarkdownRenderer.RenderBodyAsync returns, in
    // ApplicateWebMarkdownDocumentView.QueueRenderShellAsync). Undefined →
    // mermaid runs by default; false → mermaid init+render are skipped in the
    // pipeline.
    if (message.hasMermaid !== undefined) {
      loadMessage.hasMermaid = message.hasMermaid;
    }
    if (message.hasHljs !== undefined) {
      loadMessage.hasHljs = message.hasHljs;
    }
    if (message.cacheKey === null) {
      // Host intentionally disabled renderer-document caching for a partial
      // progressive first load. The full key arrives with append-document.
      loadMessage.cacheKey = null;
    } else if (typeof message.cacheKey === "string" && message.cacheKey.length > 0) {
      loadMessage.cacheKey = message.cacheKey;
    } else {
      loadMessage.cacheKey = createProcessedDocumentCacheKey(
        message.html,
        message.theme ?? getCurrentTheme());
    }
    applyLoadDocument(loadMessage, buildLoadDocumentDeps());
    setProgressiveAppendPending(message.cacheKey === null);
    return;
  }

  if (message.type === "append-document") {
    appendProgressiveDocumentHtml(message);
    return;
  }

  if (message.type === "prepare-for-export") {
    void handlePrepareForExport(message);
    return;
  }

  if (message.type === "cancel-full-render") {
    cancelFullRenderBarrier(message);
    return;
  }

  if (message.type === "capture-rendered-html") {
    handleCaptureRenderedHtml(message);
    return;
  }

  if (message.type === "load-cached-document") {
    currentDocumentRenderId = message.renderId ?? null;
    const loadMessage: import("./loadDocument").LoadDocumentMessage = {
      cacheKey: message.cacheKey,
    };
    if (message.documentName !== undefined) {
      loadMessage.documentName = message.documentName;
    }
    if (message.theme !== undefined) {
      loadMessage.theme = message.theme;
    }
    if (message.renderId !== undefined) {
      loadMessage.renderId = message.renderId;
    }
    if (message.skipFrameWait !== undefined) {
      loadMessage.skipFrameWait = message.skipFrameWait;
    }
    if (message.hasMermaid !== undefined) {
      loadMessage.hasMermaid = message.hasMermaid;
    }
    if (message.hasHljs !== undefined) {
      loadMessage.hasHljs = message.hasHljs;
    }
    applyLoadDocument(loadMessage, buildLoadDocumentDeps());
    setProgressiveAppendPending(false);
    return;
  }

  if (message.type === "clear-document") {
    currentDocumentRenderId = null;
    clearModeRevealShield();
    clearDocumentState(buildLoadDocumentDeps());
    setProgressiveAppendPending(false);
    return;
  }

  if (message.type === "invalidate-document-cache-key") {
    // In-place update channel (task-toggle commit): the DOM now shows content
    // whose hash differs from the load-time key. Null the key so a later
    // tab-away cannot store this DOM under the stale key (cache poisoning);
    // the next tab-return then does a full truthful render.
    currentDocumentCacheKey = null;
    return;
  }

  if (message.type === "set-task-checkbox") {
    if (!isHostPatchForCurrentRender(message)) {
      return;
    }
    // Surgical single-checkbox revert: programmatic .checked fires no change
    // event, so this cannot loop back into a task-toggle post.
    const box = document.querySelector<HTMLInputElement>(
      `input.mm-task-checkbox[data-task-line="${message.line}"]`
    );
    if (box) {
      box.checked = message.checked;
    }
    return;
  }

  if (message.type === "table-cell-updated") {
    if (!isHostPatchForCurrentRender(message)) {
      return;
    }
    handleTableCellUpdatedMessage(message);
    return;
  }

  if (message.type === "mode-settle-probe") {
    postPerfMark("mm-mode-settle-probe-received");
    applyModeSettleProbePreferences(message);
    const transactionGeneration = readModeSettleTransactionGeneration(message);
    if (modeToggleProbeFrameRequested) {
      if (
        transactionGeneration === undefined
        || (
          modeToggleProbeTransactionGeneration !== undefined
          && transactionGeneration <= modeToggleProbeTransactionGeneration
        )
      ) {
        postPerfMark("mm-mode-settle-probe-duplicate");
        return;
      }

      postPerfMark("mm-mode-settle-probe-superseded", {
        previousGeneration: modeToggleProbeTransactionGeneration,
        transactionGeneration,
      });
    }

    modeToggleProbeFrameRequested = true;
    modeToggleProbeTransactionGeneration = transactionGeneration;
    const settleSequence = ++modeToggleSettleSequence;
    const isCurrentProbe = () => settleSequence === modeToggleSettleSequence;
    const postModeToggleSettleAck = () => {
      if (!isCurrentProbe()) {
        return;
      }

      postPerfMark("mm-mode-settle-chrome-ready");
      modeToggleProbeFrameRequested = false;
      modeToggleProbeTransactionGeneration = undefined;
      if (transactionGeneration === undefined) {
        postHostMessage({ type: "mode-toggle-settled" });
      } else {
        postHostMessage({ type: "mode-toggle-settled", transactionGeneration });
      }
    };
    flushPendingReadingPreferences();
    ensureDetailedMinimapContentForVisiblePath();
    if (message.skipFrameWait === true) {
      postPerfMark("mm-mode-settle-frame-wait-skipped", {
        transactionGeneration,
      });
      postModeToggleSettleAck();
      return;
    }

    const completeModeToggleSettleAfterPaint = () => {
      if (!isCurrentProbe()) {
        return;
      }

      updateMinimapViewport();
      updateWidthHandlePositionForCurrentLayout();
      window.requestAnimationFrame(() => {
        if (!isCurrentProbe()) {
          return;
        }

        postPerfMark("mm-mode-settle-post-chrome-paint");
        postModeToggleSettleAck();
      });
    };

    const settleAfterViewportReady = (attempt: number) => {
      if (!isCurrentProbe()) {
        return;
      }

      if (!isModeSettleViewportReady(message) && attempt < MODE_SETTLE_VIEWPORT_MAX_FRAMES) {
        postPerfMark("mm-mode-settle-viewport-wait", {
          attempt,
          width: window.innerWidth,
          height: window.innerHeight,
          expectedWidth: message.viewportWidth,
          expectedHeight: message.viewportHeight,
        });
        window.requestAnimationFrame(() => settleAfterViewportReady(attempt + 1));
        return;
      }

      postPerfMark("mm-mode-settle-first-raf");
      flushPendingReadingPreferences();
      ensureDetailedMinimapContentForVisiblePath();
      updateMinimapVisibility();
      updateMinimapViewport({ skipVisibilityUpdate: true });
      updateWidthHandlePositionForCurrentLayout();

      if (!viewerChromeEnabled) {
        completeModeToggleSettleAfterPaint();
        return;
      }

      window.requestAnimationFrame(() => {
        if (!isCurrentProbe()) {
          return;
        }

        postPerfMark("mm-mode-settle-second-raf");
        flushPendingReadingPreferences();
        ensureDetailedMinimapContentForVisiblePath();
        updateMinimapVisibility();
        updateMinimapViewport({ skipVisibilityUpdate: true });
        updateWidthHandlePositionForCurrentLayout();
        completeModeToggleSettleAfterPaint();
      });
    };

    window.requestAnimationFrame(() => settleAfterViewportReady(0));
    return;
  }

  if (message.type === "mode-reveal-prepare") {
    prepareModeReveal(message.durationMs);
    return;
  }

  if (message.type === "mode-reveal-start") {
    startModeReveal(message.durationMs);
    return;
  }

  if (message.type === "document-reveal-prepare") {
    // DIAGNOSTIC (2026-08-12 warm-tab A/B split). Receipt instant of the
    // message whose host-side post is bracketed by
    // host-document-reveal-prepare-post-begin/-end. The pair splits the
    // formerly opaque gap that ends at mm-document-reveal-shield-created into
    // "host had not posted yet" versus "renderer had not drained its queue
    // yet" -- the ambiguity that made the next fix unassignable to C# or TS.
    //
    // Carries `t` (perfMarkTime, the renderer's own performance.now()) for the
    // reason spelled out at perfMarkTime's definition: the host stamps this
    // line with its ARRIVAL time, so a stalled pump would bunch it against
    // later marks. `t` makes renderer-clock spans against the other
    // t-carrying marks of the SAME shell readable without the hop, and
    // (host ms - t) isolates the hop itself.
    //
    // Scoped to this one message type deliberately: a mark at the top of
    // handleHostMessage would fire for every inbound message and add an IPC
    // post to a genuinely hot path. The ladder walk it therefore excludes is
    // a handful of string compares.
    postPerfMark("mm-document-reveal-prepare-received", { t: perfMarkTime() });
    prepareDocumentReveal(message.durationMs, message.theme);
    return;
  }

  if (message.type === "document-reveal-start") {
    startDocumentReveal(message.durationMs);
    return;
  }

  if (message.type === "minimap-settle-probe") {
    postTransactionMinimapSettled(message.transactionGeneration);
    return;
  }

  // Exhaustiveness guard (compile-time only). Every HostMessage member is
  // handled above and returns, so `message` narrows to `never` here. Adding a
  // new HostMessage type without a dispatch branch makes this assignment fail
  // `npm run check:renderer`. Runtime is unaffected: an unknown wire type simply
  // reaches here and falls through (forward-compatible with newer hosts).
  const _exhaustiveHostMessage: never = message;
  void _exhaustiveHostMessage;
}

function isHostPatchForCurrentRender(message: { renderId?: unknown }): boolean {
  return !(
    typeof message.renderId === "number"
    && currentDocumentRenderId !== null
    && message.renderId !== currentDocumentRenderId
  );
}

function isModeSettleViewportReady(message: Extract<HostMessage, { type: "mode-settle-probe" }>): boolean {
  const widthReady = typeof message.viewportWidth !== "number"
    || !Number.isFinite(message.viewportWidth)
    || message.viewportWidth <= 0
    || Math.abs(window.innerWidth - message.viewportWidth) <= MODE_SETTLE_VIEWPORT_TOLERANCE;
  const heightReady = typeof message.viewportHeight !== "number"
    || !Number.isFinite(message.viewportHeight)
    || message.viewportHeight <= 0
    || Math.abs(window.innerHeight - message.viewportHeight) <= MODE_SETTLE_VIEWPORT_TOLERANCE;
  return widthReady && heightReady;
}

function readModeSettleTransactionGeneration(message: Extract<HostMessage, { type: "mode-settle-probe" }>): number | undefined {
  if (typeof message.transactionGeneration !== "number"
    || !Number.isFinite(message.transactionGeneration)
    || message.transactionGeneration <= 0) {
    return undefined;
  }

  return message.transactionGeneration;
}

function applyModeSettleProbePreferences(message: Extract<HostMessage, { type: "mode-settle-probe" }>): void {
  if (
    typeof message.fontSize !== "number" ||
    typeof message.lineHeight !== "number" ||
    typeof message.maxWidth !== "number" ||
    message.minimapMode === undefined
  ) {
    return;
  }

  const preferences: Extract<HostMessage, { type: "reading-preferences" }> = {
    type: "reading-preferences",
    fontSize: message.fontSize,
    lineHeight: message.lineHeight,
    maxWidth: message.maxWidth,
    minimapMode: message.minimapMode,
  };

  if (message.minMaxWidth !== undefined) {
    preferences.minMaxWidth = message.minMaxWidth;
  }
  if (message.fontFamily !== undefined) {
    preferences.fontFamily = message.fontFamily;
  }
  if (message.viewerChromeEnabled !== undefined) {
    preferences.viewerChromeEnabled = message.viewerChromeEnabled;
  }
  if (message.documentScrollEnabled !== undefined) {
    preferences.documentScrollEnabled = message.documentScrollEnabled;
  }
  if (message.wheelProxyEnabled !== undefined) {
    preferences.wheelProxyEnabled = message.wheelProxyEnabled;
  }
  if (message.widthResizerVisibility !== undefined) {
    preferences.widthResizerVisibility = message.widthResizerVisibility;
  }
  if (message.skipFrameWait !== undefined) {
    preferences.skipFrameWait = message.skipFrameWait;
  }

  applyReadingPreferences(preferences);
}

function resetModuleGlobalsForLoadDocument(): void {
  setProgressiveAppendPending(false);
  settleDocumentWarmupWaiters();
  // The document swap itself. Sole write site of documentLoadGeneration — see its
  // declaration for why deferred per-document work keys off it rather than off a counter
  // that a pipeline can also move.
  ++documentLoadGeneration;
  ++initialRenderPipelineGeneration;
  ++progressiveMinimapRefreshGeneration;
  cancelDeferredMinimapContentRefresh(false);
  cancelDeferredMinimapViewportWork();
  initialRenderPipelineCompleted = false;
  firstPrefsBootstrapSuppressedByLoadGeneration = null;
  postReadyEnhancementsCompleted = false;
  warmupAllowed = false;
  warmupRunning = false;
  // A deferred arm belongs to the document being replaced. The generation bump
  // above already invalidates it; dropping the record keeps this owner the
  // single place the warm-up lifecycle is reset rather than leaving stale state.
  pendingWarmupArm = null;
  currentController?.cancel();
  currentController = null;
  // A document swap is the SOLE invalidation owner of the cached-headings rebuild debt: the old
  // document's observer must not be rebuilt against the new document's DOM.
  pendingCachedActiveHeadingObserverRebuild = false;
  ++layoutReadyGeneration;
  if (layoutReadyTimer !== undefined) {
    window.clearTimeout(layoutReadyTimer);
    layoutReadyTimer = undefined;
  }
  if (minimapContentRefreshTimer !== undefined) {
    window.clearTimeout(minimapContentRefreshTimer);
    minimapContentRefreshTimer = undefined;
  }
  if (cachedGeometryRefreshTimer !== undefined) {
    window.clearTimeout(cachedGeometryRefreshTimer);
    cachedGeometryRefreshTimer = undefined;
  }
  if (mermaidCacheResumeTimer !== undefined) {
    window.clearTimeout(mermaidCacheResumeTimer);
    mermaidCacheResumeTimer = undefined;
  }
  postLayoutReadyWorkQueue = [];
  if (themeMermaidRefreshTimer !== undefined) {
    window.clearTimeout(themeMermaidRefreshTimer);
    themeMermaidRefreshTimer = undefined;
  }
  ++themeMermaidRefreshGeneration;
  disconnectMermaidLazyObserver();
  mermaidLazyRenderQueue = Promise.resolve();
  // INCREMENT, not reset-to-0 — invalidates in-flight mermaid render callbacks
  // that compare against the old generation token. Resetting to 0 would let a
  // stale callback whose generation === 0 pass the check, painting an
  // old-document diagram onto the new document. (Codex review 2026-05-15.)
  ++mermaidRenderGeneration;
  minimapDocumentHeight = 0;
  clearMinimapCloneReadCache();
  lastPostedMinimapState = { hasPosted: false, visible: false, reservedWidth: 0 };
  minimapSourceReady = false;
  // Polish #5 — reset the width-handle reveal gate so the next document's
  // initialVisibleReady has to fire again before the handle becomes visible
  // at its (now-correct) post-settle x. Without this reset, every doc after
  // the first would skip the gate (it stays true from the prior doc) and the
  // pre-layout updateWidthHandlePosition call in ensureChromeNodes would
  // briefly show the handle at the wrong x — the same jitter the gate was
  // added to prevent, just on the second-and-subsequent doc loads.
  hasInitialLayoutSettled = false;
  // Find bar — close on doc swap. The bar lives as a body sibling so it
  // survives the <main> innerHTML write, but its match-state references
  // detached nodes after the swap. Close clears state and removes
  // the open class; the controller node stays for fast reopen.
  findBarController?.close();
  // TOC active-heading observer holds references to heading nodes that
  // are about to be replaced by the new document's innerHTML. Disconnect
  // here; ensureChromeNodes's extractAndPostHeadings call rebuilds the
  // observer against the new heading set right after the swap.
  if (activeHeadingObserver) {
    activeHeadingObserver.disconnect();
    activeHeadingObserver = null;
  }
  lastPostedActiveHeadingId = null;
  sourceLineAnchors = [];
  invalidateTopVisibleBlockIndexCache();
  previewSourceLineFrameRequested = false;
  suppressPreviewSourceLineEmit = false;
  lastPostedPreviewSourceLine = null;
  pendingSourceLineTarget = null;
}

type EnsureChromeNodesOptions = {
  refreshMinimap?: boolean;
};

function ensureChromeNodes(useCachedDocumentState = false, options: EnsureChromeNodesOptions = {}): void {
  ensureMinimap();
  ensureWidthHandle();
  ensureDropOverlay();
  refreshTopVisibleBlockIndexCache();
  // Width-handle X depends on the new .mm-document bounding rect after innerHTML
  // swap; ensureWidthHandle only ensures the node exists.
  updateWidthHandlePositionForCurrentLayout();
  // Cold path still needs a synchronous Phase A seed because cancelled async
  // pipelines may never reach initialVisibleReady. Cache hits carry the already
  // rendered minimap DOM, so restore it here and defer geometry reconciliation
  // out of the cache-hit layout-ready path.
  if (options.refreshMinimap === false) {
    updateMinimapVisibility(true);
    updateMinimapViewport({ skipVisibilityUpdate: true });
  } else if (!useCachedDocumentState || !restoreCachedMinimapContent()) {
    refreshMinimapContent("A");
  }
  // v0.3.2 — TOC migrated from renderer-side panel (deleted 4aee666) to
  // Avalonia. Scan headings after each chrome rebuild and push the list to
  // the host so the host-side Table of Contents panel populates. Stable
  // anchor ids from MarkdownHeadingAnchorSlugger drive scroll-to-heading
  // round-trips back from the host.
  if (useCachedDocumentState) {
    postCachedHeadings();
  } else {
    extractAndPostHeadings();
  }
}

async function runLoadDocumentInitialRenderPipeline(
  hasMermaid?: boolean,
  skipFrameWait?: boolean,
  renderId?: number,
  hasHljs?: boolean,
  suppressFirstPrefsBootstrap = false
): Promise<void> {
  const pipelineGeneration = ++initialRenderPipelineGeneration;
  firstPrefsBootstrapSuppressedByLoadGeneration = suppressFirstPrefsBootstrap
    ? pipelineGeneration
    : null;
  await runInitialRenderPipeline({
    getCurrentTheme,
    applyTheme,
    initMermaidWithTheme,
    renderMath,
    renderMermaid,
    renderCodeBlocks,
    deferPostReadyWork: deferPostReadyEnhancements,
    scheduleLayoutReady: () => {
      initialRenderPipelineCompleted = true;
      // This pipeline's OWN renderId (param), never the global — see scheduleLayoutReady.
      scheduleLayoutReady(skipFrameWait === true, renderId ?? null);
      // Re-emit document-ready so the host's _hasLoadedDocument state
      // machine restarts for the new document.
      postHostMessage({
        type: "document-ready",
        mathCount: document.querySelectorAll("[data-tex]").length
      });
    },
    hasMermaid,
    postPerfMark,
    notifyPostReadyEnhancementsComplete: () => {
      postPostReadyEnhancementsComplete(renderId, hasMermaid, hasHljs);
    },
    isCurrent: () => pipelineGeneration === initialRenderPipelineGeneration,
  });
}

function buildLoadDocumentDeps(): import("./loadDocument").LoadDocumentDeps {
  return {
    // PE r2 item G — accept the per-document `hasMermaid` so the pipeline
    // skips mermaid init+render for docs without mermaid blocks. Undefined
    // passes through to the pipeline's `!== false` default, preserving the
    // pre-G behavior for any caller that doesn't carry the flag.
    runInitialRenderPipeline: (hasMermaid, skipFrameWait, renderId, hasHljs, ownsCompleteFreshBody) =>
      runLoadDocumentInitialRenderPipeline(
        hasMermaid,
        skipFrameWait,
        renderId,
        hasHljs,
        ownsCompleteFreshBody === true),
    cancelCurrentMathController: () => { currentController?.cancel(); },
    resetModuleGlobals: resetModuleGlobalsForLoadDocument,
    scrollWindowToTop: () => {
      // The swap's own scroll-to-top must NOT post preview-source-line≈0 —
      // that echo zeroed the editor on every cold load (entry, tab switch,
      // keystroke/checkbox re-render; rule-0 probe P1 caught it live).
      // resetModuleGlobals cleared the flag earlier in this load, so
      // re-suppress right before the write.
      suppressPreviewSourceLinePost();
      window.scrollTo({ left: 0, top: 0, behavior: "instant" as ScrollBehavior });
    },
    // Mirror selected renderer-side perf marks into the host's
    // [renderer-perf] stream. Only `mm-load-document` is bridged from this
    // path per round-2 plan item C; other marks are bridged at their own
    // emission sites in renderer.ts so the bridging is colocated with the
    // semantic anchor rather than centralized here.
    emitMark: (name, detail) => {
      emitMark(name, detail);
      if (name === "mm-load-document"
        || name === "mm-load-document-cache-hit"
        || name === "mm-load-document-cache-miss"
        // DIAGNOSTIC, block B. loadDocument.ts owns the double rAF that spans
        // this block and has no other host channel, so its two frame-boundary
        // marks bridge through the same selected-mark list.
        || name === "mm-load-frame-1"
        || name === "mm-load-frame-2") {
        postPerfMark(name, (detail as Record<string, unknown> | undefined) ?? undefined);
      }
    },
    ensureChromeNodes: (useCachedDocumentState) => {
      ensureChromeNodes(useCachedDocumentState);
      // DIAGNOSTIC boundary, block A. Wrapped here rather than inside
      // ensureChromeNodes so the mark lands after the WHOLE call, including the
      // postCachedHeadings tail that follows the mm-minimap-cache-hit emitted
      // mid-way through it. mm-minimap-cache-hit → this bounds that tail; this →
      // mm-restore-scroll-end bounds the scroll restore. Fires on the cold path
      // too, where `cached` is false and no minimap-cache-hit precedes it.
      postPerfMark("mm-chrome-nodes-end", {
        renderId: currentDocumentRenderId,
        cached: useCachedDocumentState === true,
        t: perfMarkTime(),
      });
    },
    applyTheme,
    onDocumentBodyMutated: establishNormalMermaidOwnerAfterBodyMutation,
    debugLog: postDebugLog,
    preserveCurrentDocumentCache: preserveCurrentProcessedDocument,
    getCachedDocumentFragment: getCachedProcessedDocumentFragment,
    setCurrentDocumentCacheKey: setCurrentProcessedDocumentCacheKey,
    restoreCachedScrollPosition: () => {
      restoreCachedScrollPosition();
      // DIAGNOSTIC boundary, block A — closes the scroll restore
      // (scrollIntoView + blockDocumentTop + window.scrollTo), which is one of
      // the four candidates the block was decomposed against.
      postPerfMark("mm-restore-scroll-end", {
        renderId: currentDocumentRenderId,
        t: perfMarkTime(),
      });
    },
    completeCachedDocumentLoad: (renderId, hasMermaid, hasHljs, skipFrameWait) => {
      if (hasUnrenderedDocumentMath()) {
        void runLoadDocumentInitialRenderPipeline(hasMermaid, skipFrameWait, renderId, hasHljs, false);
        return;
      }

      initialRenderPipelineCompleted = true;
      hasInitialLayoutSettled = true;
      postReadyEnhancementsCompleted = true;
      // This is the restore path's settle owner, so it owes the same pairing the
      // cold path's initialVisibleReady owes: raising the flag is not observable
      // on its own. ensureChromeNodes already ran the width-handle write earlier
      // in this same burst (from loadDocument.ts, before this callback), while
      // resetModuleGlobals still had the flag false, so it left the handle
      // hidden. Without this call the handle stays hidden until some unrelated
      // event happens to run the updater.
      // Layout is clean here — restoreCachedScrollPosition flushed it and
      // nothing since has written style — so this reads geometry rather than
      // forcing a reflow, and on a policy-heavy document it takes the CSS-model
      // branch and reads no geometry at all.
      updateWidthHandlePositionForCurrentLayout();
      postHostMessage({
        type: "document-ready",
        mathCount: document.querySelectorAll("[data-tex]").length
      });
      // DIAGNOSTIC boundary, block A — closes the two whole-document selector
      // walks this entry runs before layout-ready (hasUnrenderedDocumentMath
      // above the early return, and the [data-tex] count on the line above).
      // They are a different cost class from the forced layout inside
      // postCachedLayoutReady, so they get their own boundary.
      postPerfMark("mm-restore-math-scan-end", {
        renderId: renderId ?? currentDocumentRenderId,
        t: perfMarkTime(),
      });
      postCachedLayoutReady(renderId);
      // armWarmup: false — this runs synchronously with the DOM attach, so the
      // warm-up would otherwise start on the very frames the host's reveal cover
      // is waiting for. Handed to the double rAF in loadDocument.ts instead,
      // which is this load's first-settled-paint owner. Everything else here
      // stays synchronous; in particular postReadyEnhancementsCompleted must,
      // or this document stops being cacheable on a fast switch-away.
      postPostReadyEnhancementsComplete(renderId, hasMermaid, hasHljs, false);
      armDocumentWarmupAfterFirstPaint(renderId);
      scheduleCachedMermaidResume(hasMermaid);
      // DIAGNOSTIC boundary, block B — the last statement of the restore's
      // synchronous burst. Block B is measured from the host's
      // post-ready-enhancements-complete, which is posted three statements
      // above this one; without this mark the arming and the mermaid resume sit
      // inside the block unattributed. From here the renderer runs nothing until
      // a frame callback fires.
      postPerfMark("mm-restore-sync-end", {
        renderId: renderId ?? currentDocumentRenderId,
        t: perfMarkTime(),
      });
    },
    notifyDocumentCacheMiss: (renderId, cacheKey) => {
      const message: RendererMessage = {
        type: "document-cache-miss",
      };
      if (renderId !== undefined) {
        message.renderId = renderId;
      }
      if (cacheKey !== undefined) {
        message.cacheKey = cacheKey;
      }
      postHostMessage(message);
    },
    notifyDocumentFirstPaint: (renderId) => {
      if (renderId !== undefined) {
        postHostMessage({ type: "document-first-paint", renderId });
      }
      // This callback IS the tail of loadDocument.ts's double rAF, i.e. the one
      // existing "first settled paint of this load generation" signal. A
      // cache-restored document arms its warm-up here rather than at the swap.
      // No new readiness mechanism and no timer: rAF is a frame event.
      consumePendingWarmupArm(renderId);
    },
  };
}

// BEGIN TABLE CELL EDIT MODULE
// This is the single renderer owner for editable-table state. It stashes the
// focus-time DOM, emits only event-driven edits, and observes the host's
// canonical acknowledgement before replacing or restoring cell content.
type TableCellEditState = {
  stashedInnerHtml: string;
  lastSubmittedText: string | null;
};

const tableCellEditStates = new WeakMap<HTMLTableCellElement, TableCellEditState>();
const composingTableCells = new WeakSet<HTMLTableCellElement>();
const tableCellDiscoveryObserver = new MutationObserver((records) => {
  for (const record of records) {
    for (const addedNode of record.addedNodes) {
      if (addedNode instanceof Element) {
        prepareEditableTableCells(addedNode);
      }
    }
  }
});
let tableCellEditingWired = false;

function editableTableCellFromEventTarget(target: EventTarget | null): HTMLTableCellElement | null {
  if (!(target instanceof Element) || target.closest(".mm-minimap-content") !== null) {
    return null;
  }

  const cell = target.closest<HTMLTableCellElement>("th.mm-editable-cell, td.mm-editable-cell");
  if (!(cell instanceof HTMLTableCellElement)) {
    return null;
  }

  return cell;
}

function prepareEditableTableCell(cell: HTMLTableCellElement): void {
  if (cell.closest(".mm-minimap-content") !== null) {
    return;
  }

  // Assigning contentEditable invalidates the element's style EVEN WHEN THE
  // VALUE IS UNCHANGED — one forced UpdateLayoutTree per cell. Reading the
  // attribute forces none. Measured on Chromium 150.0.4078.105 (the shipped
  // WebView2 engine version) over 8000 already-marked cells: unguarded 8000
  // recalculations / 80.0 ms, guarded 0 / 4.5 ms, reproduced twice.
  //
  // The no-op write is the common case, not a corner: preserveCurrentProcessed-
  // Document MOVES live nodes into the cache fragment rather than cloning them,
  // so on a cache hit the observer re-discovers the very same elements still
  // carrying the mark this function gave them on a previous switch.
  //
  // The guard matches only the SUCCESS end state — attribute set AND no
  // fallback marker. A cell that took the fallback below ends at
  // contenteditable="true", so it never matches and is re-prepared in full:
  // the fallback branch is never skipped for a cell that needs it.
  if (
    cell.getAttribute("contenteditable") === "plaintext-only"
    && !cell.hasAttribute("data-mm-cell-plaintext-fallback")
  ) {
    return;
  }

  cell.contentEditable = "plaintext-only";
  if (cell.contentEditable === "plaintext-only") {
    delete cell.dataset.mmCellPlaintextFallback;
    return;
  }

  cell.contentEditable = "true";
  cell.dataset.mmCellPlaintextFallback = "true";
}

function prepareEditableTableCells(root: ParentNode = document): void {
  if (root instanceof HTMLTableCellElement && root.matches("th.mm-editable-cell, td.mm-editable-cell")) {
    prepareEditableTableCell(root);
  }
  root.querySelectorAll<HTMLTableCellElement>("th.mm-editable-cell, td.mm-editable-cell")
    .forEach(prepareEditableTableCell);
}

function readTableCellCoordinate(cell: HTMLTableCellElement, attributeName: string): number | null {
  const raw = cell.getAttribute(attributeName);
  if (raw === null || raw.trim().length === 0) {
    return null;
  }

  const value = Number(raw);
  return Number.isInteger(value) && value >= 0 ? value : null;
}

function readEditableTableCellText(cell: HTMLTableCellElement): string {
  return cell.dataset.mmCellPlaintextFallback === "true"
    ? cell.innerText
    : (cell.textContent ?? "");
}

// A RICH cell (math, emphasis, link, code, <br>) carries its markdown in
// data-mm-cell-raw because its DOM holds RENDERED content that is not its
// source: committing cell.textContent there would write the rendered glyphs
// back over the user's `$x^2$`. Presence of the attribute IS the raw-mode
// marker; a plain cell has none and keeps the literal contract untouched.
function rawTableCellSource(cell: HTMLTableCellElement): string | null {
  return cell.getAttribute("data-mm-cell-raw");
}

// Swap a rich cell's rendered DOM for its markdown so the caret edits SOURCE.
// Returns the raw text now displayed, or null when the cell is plain.
function showRawTableCellSource(cell: HTMLTableCellElement): string | null {
  const raw = rawTableCellSource(cell);
  if (raw === null) {
    return null;
  }

  cell.textContent = raw;
  placeCaretAtEndOfTableCell(cell);
  return raw;
}

// Replacing every child under the caret leaves the selection undefined, so the
// caret is re-anchored explicitly rather than left to engine-specific recovery.
function placeCaretAtEndOfTableCell(cell: HTMLTableCellElement): void {
  const selection = window.getSelection();
  if (!selection || typeof document.createRange !== "function") {
    return;
  }

  const range = document.createRange();
  range.selectNodeContents(cell);
  range.collapse(false);
  selection.removeAllRanges();
  selection.addRange(range);
}

// The rendered/source duality has ONE rule, shared by the settle branch and by
// both restore paths (Escape, a validation refusal): while a raw-mode cell holds
// the caret its DOM text is the markdown SOURCE, and once the caret leaves the
// cell shows RENDERED content again.
//
// Restoring rendered content UNDER a live caret is document corruption, not a
// cosmetic slip. Escape used to revert `**bold**` to <strong>bold</strong> and
// latch the submit guard on the rendered word; one further keystroke made the
// cell read `bold!`, and the blur posted THAT under raw:true, so the host
// spliced it over the markdown and the `**` was gone from the file. Escape means
// "undo my edit", not "commit whatever glyphs you happen to be showing".
//
// Re-swapping the source in — rather than blurring on Escape and letting the
// blur path restore — keeps showRawTableCellSource the SINGLE owner of "a
// focused raw cell shows its source". The validation refusal arrives
// asynchronously while the user is legitimately still typing: that path cannot
// blur without stealing the caret, and would additionally need a second channel
// to stop the blur handler re-posting the very text the host just refused.
function restoreRenderedTableCellContent(cell: HTMLTableCellElement, state: TableCellEditState): void {
  cell.innerHTML = state.stashedInnerHtml;
  if (document.activeElement === cell) {
    showRawTableCellSource(cell);
  }

  // Latched AFTER the possible swap, so it describes the text actually in the
  // DOM. Seeding it from the rendered glyphs is what let a cancelled edit post.
  state.lastSubmittedText = readEditableTableCellText(cell);
}

// Re-run the pre-existing enhancement passes over ONE settled cell. The
// renderer owns no markdown parser — the HTML arrived rendered from the host —
// but KaTeX and highlight.js are renderer-side passes that only ever ran over
// the initial document, so a freshly spliced fragment must be walked too.
// Scoped to the cell: a document-wide pass would re-queue every formula in the
// document for a single-cell edit.
function enhanceSettledTableCell(cell: HTMLTableCellElement): void {
  const katex = hostWindow.katex;
  if (katex) {
    cell.querySelectorAll<HTMLElement>("[data-tex]").forEach((node) => {
      if (isTerminalMathState(node.dataset["mmMathRendered"])) {
        return;
      }

      try {
        katex.render(node.dataset.tex ?? node.getAttribute("data-tex") ?? "", node, {
          throwOnError: false,
          displayMode: node.classList.contains("math-display"),
          strict: "warn",
          trust: false,
        });
        node.dataset["mmMathRendered"] = "true";
      } catch (error) {
        node.dataset["mmMathRendered"] = "failed";
        emitMark("mm-render-math-fail", { tex: node.getAttribute("data-tex") ?? "", error: String(error) });
      }
    });
  }

  renderCodeBlocks(cell);
}

function getOrCreateTableCellEditState(cell: HTMLTableCellElement): TableCellEditState {
  const existing = tableCellEditStates.get(cell);
  if (existing) {
    return existing;
  }

  const state: TableCellEditState = {
    stashedInnerHtml: cell.innerHTML,
    lastSubmittedText: null,
  };
  tableCellEditStates.set(cell, state);
  return state;
}

function postTableCellEdit(cell: HTMLTableCellElement): boolean {
  const line = readTableCellCoordinate(cell, "data-mm-cell-line");
  const cellIndex = readTableCellCoordinate(cell, "data-mm-cell-index");
  if (line === null || cellIndex === null) {
    return false;
  }

  const text = readEditableTableCellText(cell);
  const state = getOrCreateTableCellEditState(cell);
  if (state.lastSubmittedText === text) {
    return false;
  }

  postHostMessage({
    type: "table-cell-edit",
    line,
    cellIndex,
    text,
    key: cell.getAttribute("data-mm-cell-key"),
    // Declares WHICH surface was edited, so the host knows whether `text` is
    // literal content or markdown. Both host policies are independently
    // fail-closed, so this selects escaping, never document safety.
    raw: rawTableCellSource(cell) !== null,
    // Currency stamp: the render generation this renderer currently holds. The
    // host refuses the write if a different document has since become active
    // (the addressed line/index/key can collide with an unrelated cell there).
    renderId: currentDocumentRenderId,
  });
  state.lastSubmittedText = text;
  return true;
}

function sanitizePastedTableCellText(text: string): string {
  return text.replace(/(?:\r\n?|\n)+/g, " ");
}

function insertPlainTextAtTableCellSelection(cell: HTMLTableCellElement, text: string): void {
  const selection = window.getSelection();
  if (!selection || selection.rangeCount === 0) {
    cell.append(document.createTextNode(text));
    return;
  }

  const range = selection.getRangeAt(0);
  if (!cell.contains(range.commonAncestorContainer)) {
    cell.append(document.createTextNode(text));
    return;
  }

  range.deleteContents();
  const textNode = document.createTextNode(text);
  range.insertNode(textNode);
  range.setStartAfter(textNode);
  range.collapse(true);
  selection.removeAllRanges();
  selection.addRange(range);
}

function findLiveEditableTableCell(line: number, cellIndex: number): HTMLTableCellElement | null {
  const cells = document.querySelectorAll<HTMLTableCellElement>("th.mm-editable-cell, td.mm-editable-cell");
  for (const cell of cells) {
    if (
      cell.closest(".mm-minimap-content") === null
      && readTableCellCoordinate(cell, "data-mm-cell-line") === line
      && readTableCellCoordinate(cell, "data-mm-cell-index") === cellIndex
    ) {
      return cell;
    }
  }

  return null;
}

function handleTableCellUpdatedMessage(raw: unknown): void {
  if (typeof raw !== "object" || raw === null) {
    return;
  }

  const message = raw as Record<string, unknown>;
  const { line, cellIndex, ok } = message;
  if (
    !Number.isInteger(line)
    || (line as number) < 0
    || !Number.isInteger(cellIndex)
    || (cellIndex as number) < 0
    || typeof ok !== "boolean"
  ) {
    return;
  }

  const cell = findLiveEditableTableCell(line as number, cellIndex as number);
  if (!cell) {
    return;
  }

  const state = getOrCreateTableCellEditState(cell);
  if (ok) {
    if (typeof message.text !== "string" || typeof message.key !== "string") {
      return;
    }

    if (typeof message.html === "string") {
      // RAW settle: `text` is the cell's canonical markdown and `html` is that
      // markdown RENDERED by the host (the only side that owns a parser), so
      // the cell lands re-rendered instead of displaying literal `$x^2$`.
      cell.innerHTML = message.html;
      // The COMMITTED markdown decides the cell's mode, not the mode it had
      // before. Editing `$x^2$` down to `hello` leaves a PLAIN cell; keeping
      // data-mm-cell-raw there would hold the cell on the raw lane for the rest
      // of the session, so a later `**bold**` would reach the file UNESCAPED —
      // while a cold reload of the same document refuses it, because the host
      // re-derives the mode from the source. Read the mode off the fragment the
      // host just rendered: ApplicateHtmlMarkdownRenderer.RenderInlineAsync
      // emits escaped text and NO element for MarkdownTextInline, and at least
      // one element for every other inline (<strong>, <em>, <code>, <a>,
      // <img> / <span class="image-placeholder">, <br>, <span class="math-inline">),
      // so "the fragment holds no element" is exactly that renderer's own
      // IsPlainTextCell verdict. Read before enhancement, which mutates children.
      if (cell.querySelector("*") === null) {
        cell.removeAttribute("data-mm-cell-raw");
      } else {
        cell.setAttribute("data-mm-cell-raw", message.text);
      }
      enhanceSettledTableCell(cell);
      state.stashedInnerHtml = cell.innerHTML;
      // An Enter commit does not blur. If the caret is still here the user is
      // mid-edit, so hand the SOURCE straight back — otherwise the next blur
      // would post the freshly rendered glyphs as if they were markdown.
      if (document.activeElement === cell) {
        showRawTableCellSource(cell);
      }
      state.lastSubmittedText = readEditableTableCellText(cell);
      cell.dataset.mmCellKey = message.key;
      return;
    }

    cell.textContent = message.text;
    cell.dataset.mmCellKey = message.key;
    state.stashedInnerHtml = cell.innerHTML;
    state.lastSubmittedText = readEditableTableCellText(cell);
    return;
  }

  // A BUSY refusal (the host serializer was mid-commit) must NOT discard the
  // user's typed text: restoring the pre-focus stash here would silently drop a
  // second cell's edit made during the first commit's IO window. Keep the typed
  // text and clear the submit latch so a re-blur re-posts once the in-flight
  // commit settles. Only a VALIDATION refusal (no reason) restores the stash.
  if (message.reason === "busy") {
    state.lastSubmittedText = null;
    return;
  }

  restoreRenderedTableCellContent(cell, state);
}

function wireTableCellEditing(): void {
  if (tableCellEditingWired) {
    return;
  }
  tableCellEditingWired = true;
  tableCellDiscoveryObserver.observe(document, { childList: true, subtree: true });
  prepareEditableTableCells();

  document.addEventListener("focusin", (event) => {
    const cell = editableTableCellFromEventTarget(event.target);
    if (!cell) {
      return;
    }

    // Stash the RENDERED html before any swap: Escape and a validation refusal
    // both restore exactly what the host rendered.
    const stashedInnerHtml = cell.innerHTML;
    // A rich cell hands the caret its markdown instead of the rendered content.
    showRawTableCellSource(cell);
    tableCellEditStates.set(cell, {
      stashedInnerHtml,
      // Seed the submit latch with the cell's CURRENT text (post-swap for a rich
      // cell) so an unmodified blur posts nothing: a no-op write would rewrite
      // the file on read-only interaction and re-pad the source, destroying
      // hand-aligned cell padding.
      lastSubmittedText: readEditableTableCellText(cell),
    });
  });

  document.addEventListener("compositionstart", (event) => {
    const cell = editableTableCellFromEventTarget(event.target);
    if (cell) composingTableCells.add(cell);
  });

  document.addEventListener("compositionend", (event) => {
    const cell = editableTableCellFromEventTarget(event.target);
    if (cell) composingTableCells.delete(cell);
  });

  document.addEventListener("keydown", (event) => {
    const cell = editableTableCellFromEventTarget(event.target);
    if (!cell) {
      return;
    }

    if (event.key === "Escape") {
      restoreRenderedTableCellContent(cell, getOrCreateTableCellEditState(cell));
      event.preventDefault();
      event.stopPropagation();
      return;
    }

    if (event.key !== "Enter" || event.isComposing || composingTableCells.has(cell)) {
      return;
    }

    event.preventDefault();
    event.stopPropagation();
    postTableCellEdit(cell);
  });

  document.addEventListener("blur", (event) => {
    const cell = editableTableCellFromEventTarget(event.target);
    if (!cell) {
      return;
    }

    // The caret has left, so the other half of the raw-mode invariant applies: a
    // raw cell goes back to showing RENDERED content instead of lingering on its
    // literal `$x^2$`. Only when nothing was posted — a posted edit's typed text
    // must survive in the DOM until the host either settles it (which replaces
    // the content outright) or refuses it, and a BUSY refusal explicitly relies
    // on that text still being there so a re-blur can retry. A plain cell needs
    // no restore at all: its DOM text already IS its source.
    if (!postTableCellEdit(cell) && rawTableCellSource(cell) !== null) {
      restoreRenderedTableCellContent(cell, getOrCreateTableCellEditState(cell));
    }
  }, true);

  document.addEventListener("beforeinput", (event) => {
    const cell = editableTableCellFromEventTarget(event.target);
    if (!cell || cell.dataset.mmCellPlaintextFallback !== "true") {
      return;
    }

    const blockedInput = event.inputType.startsWith("format")
      || event.inputType === "insertParagraph"
      || event.inputType === "insertLineBreak"
      || event.inputType === "insertHTML"
      || event.inputType === "insertFromPaste"
      || event.inputType === "insertFromDrop"
      || event.inputType === "insertOrderedList"
      || event.inputType === "insertUnorderedList";
    if (blockedInput) event.preventDefault();
  });

  document.addEventListener("paste", (event) => {
    const cell = editableTableCellFromEventTarget(event.target);
    if (!cell || cell.dataset.mmCellPlaintextFallback !== "true") {
      return;
    }

    event.preventDefault();
    const text = sanitizePastedTableCellText(event.clipboardData?.getData("text/plain") ?? "");
    insertPlainTextAtTableCellSelection(cell, text);
  });
}

export function __testPrepareEditableTableCellsForTesting(root: ParentNode = document): void {
  prepareEditableTableCells(root);
}

export function __testWireTableCellEditingForTesting(): void {
  wireTableCellEditing();
}
// END TABLE CELL EDIT MODULE

function wireLinks(): void {
  document.addEventListener("click", (event) => {
    const target = event.target instanceof Element
      ? event.target.closest<HTMLAnchorElement>("a[href]")
      : null;
    if (!target) {
      return;
    }

    event.preventDefault();
    postHostMessage({
      // `target.href` is the absolute URI the browser resolved against the
      // generated HTML's base URL (which lives in the OS temp folder). For
      // relative markdown links like `[doc](other.md)` this hides the
      // actual relative path inside a temp-folder file URI — useless to
      // the host because the host needs to resolve against the ORIGINAL
      // markdown source directory. Send the raw attribute value too so
      // the host can pick the right one for resolution.
      type: "link-clicked",
      href: target.dataset.mmHref ?? target.getAttribute("href") ?? target.href,
      button: event.button,
      ctrlKey: event.ctrlKey,
      shiftKey: event.shiftKey,
      altKey: event.altKey,
      metaKey: event.metaKey
    });
  });
}

function wireTaskCheckboxes(): void {
  // GFM task-list checkbox: after the native toggle, ask the host to flip
  // [ ]/[x] on the source line. The host writes the file (or the edit buffer)
  // and reloads, re-rendering the checkbox from the authoritative source.
  // Delegated on document so it survives document re-renders.
  document.addEventListener("change", (event) => {
    const target = event.target;
    if (
      !(target instanceof HTMLInputElement) ||
      !target.classList.contains("mm-task-checkbox")
    ) {
      return;
    }
    const lineAttr = target.getAttribute("data-task-line");
    if (lineAttr === null) {
      return;
    }
    const line = Number.parseInt(lineAttr, 10);
    if (Number.isNaN(line)) {
      return;
    }
    // Identity key of the item's raw source line (host-computed). The host
    // refuses the write when it no longer matches the disk line (stale view
    // after an external edit); missing key → host refuses (fail-closed).
    const key = target.getAttribute("data-task-key");
    postHostMessage({
      type: "task-toggle",
      line,
      checked: target.checked,
      key,
      // Currency stamp: reject a delayed task write when this host has since
      // revealed a different document with a colliding line/key.
      renderId: currentDocumentRenderId,
    });
  });
}

function wireViewerInteraction(): void {
  document.addEventListener("pointerdown", (event) => {
    if (event.button === 0) {
      postHostMessage({ type: "viewer-interaction" });
    }
  }, true);
}

function wireWheelProxy(): void {
  document.addEventListener("wheel", (event) => {
    // Orthogonal to document scroll: wheel proxying is its own routing
    // decision. Some surfaces (viewer mode) need to forward wheel to the
    // host even when the document itself owns scroll — the host translates
    // the wheel into a scroll-by IPC back into the document. Surfaces that
    // rely on Chromium's default wheel handling leave the proxy disabled.
    if (!wheelProxyEnabled) {
      return;
    }

    // Ctrl/Cmd + wheel is the browser zoom gesture — leave it to Chromium's
    // built-in zoom (WebView2 IsZoomControlEnabled is on by default) instead of
    // consuming it as a document scroll. Without this the proxy preventDefault'd
    // every wheel event, swallowing ctrl+wheel zoom (the "zoom disappeared" bug).
    if (event.ctrlKey || event.metaKey) {
      return;
    }

    if (Math.abs(event.deltaY) <= Number.EPSILON || Math.abs(event.deltaX) > Math.abs(event.deltaY)) {
      return;
    }

    postHostMessage({
      type: "wheel",
      deltaY: event.deltaY,
      deltaMode: event.deltaMode
    });
    event.preventDefault();
  }, { capture: true, passive: false });
}

// File drop on viewer body — bridges Windows OLE drop (which is captured
// by the WebView2 HWND and never reaches the Avalonia parent) to the host
// via JS. Visual: in-page overlay matching the upstream IsDragHovering
// Border. Behaviour: read dropped .md/.markdown file content, post it to
// the host, which writes a temp file and routes through the existing
// MainWindowViewModel.OpenDroppedFileAsync pipeline.
const MARKDOWN_EXTENSIONS = [".md", ".markdown", ".mdown", ".markdn"] as const;
const DROP_OVERLAY_ID = "mm-drop-overlay";
const DROP_OVERLAY_TEXT = "Drop your Markdown file to open";
let dropDragCounter = 0;

function isFileDrag(event: DragEvent): boolean {
  const types = event.dataTransfer?.types;
  if (!types) return false;
  for (let i = 0; i < types.length; i++) {
    if (types[i] === "Files") return true;
  }
  return false;
}

function isMarkdownFileName(name: string): boolean {
  const lower = name.toLowerCase();
  return MARKDOWN_EXTENSIONS.some(ext => lower.endsWith(ext));
}

function ensureDropOverlay(): HTMLElement {
  const existing = document.getElementById(DROP_OVERLAY_ID);
  if (existing) return existing;
  const node = document.createElement("div");
  node.id = DROP_OVERLAY_ID;
  node.className = "mm-drop-overlay";
  node.textContent = DROP_OVERLAY_TEXT;
  // Append to documentElement so the overlay survives even when body is
  // briefly empty during a re-render.
  (document.body ?? document.documentElement).appendChild(node);
  return node;
}

function setDropOverlayVisible(visible: boolean): void {
  const node = ensureDropOverlay();
  if (visible) {
    node.setAttribute("data-visible", "true");
  } else {
    node.removeAttribute("data-visible");
  }
}

// Forward window-level KeyBindings (declared in MainWindow.axaml) from inside
// the WebView2 native HWND to the Avalonia host. When the user clicks inside
// the rendered document, focus moves to the WebView2 child window and the OS
// delivers WM_KEYDOWN directly to it — bypassing Avalonia's keyboard routing,
// so window-level KeyBindings stop firing until focus returns to the
// host-side tab strip or title bar. This handler captures the accelerator
// combos the host cares about, posts them to the host, and preventDefault's
// the in-WebView behavior so the user can use shortcuts without first
// clicking back into the title bar.
let resetHostShortcutsForModeSwitch: (() => void) | undefined;

function wireHostShortcuts(): void {
  let editModeShortcutDown = false;
  let editModeShortcutResetTimer: number | undefined;
  const resetEditModeShortcut = () => {
    editModeShortcutDown = false;
    window.clearTimeout(editModeShortcutResetTimer);
  };
  resetHostShortcutsForModeSwitch = resetEditModeShortcut;
  const keepEditModeShortcutHeld = () => {
    editModeShortcutDown = true;
    window.clearTimeout(editModeShortcutResetTimer);
    editModeShortcutResetTimer = window.setTimeout(resetEditModeShortcut, 1000);
  };
  const hostShortcuts = new Set<string>([
    "ctrl+1",
    "ctrl+2",
    "ctrl+3",
    "ctrl+4",
    "ctrl+5",
    "ctrl+6",
    "ctrl+7",
    "ctrl+8",
    "ctrl+9",
    "ctrl+e",
    "ctrl+z",
    "ctrl+y",
    "ctrl+o",
    "ctrl+s",
    "ctrl+shift+s",
    "ctrl+n",
    "ctrl+r",
    "ctrl+t",
    "f5",
    "escape"
  ]);

  window.addEventListener(
    "keydown",
    (event) => {
      const key = event.key.toLowerCase();
      const combo =
        (event.ctrlKey || event.metaKey ? "ctrl+" : "") +
        (event.shiftKey ? "shift+" : "") +
        (event.altKey ? "alt+" : "") +
        key;
      if (
        editableTableCellFromEventTarget(event.target)
        && (key === "escape" || combo === "ctrl+z" || combo === "ctrl+y")
      ) {
        return;
      }
      if (!hostShortcuts.has(combo)) {
        return;
      }
      event.preventDefault();
      event.stopPropagation();
      if (combo === "ctrl+e") {
        if (editModeShortcutDown || event.repeat) {
          keepEditModeShortcutHeld();
          return;
        }

        keepEditModeShortcutHeld();
      }
      // Settle the focused cell BEFORE the shortcut leaves. preventDefault does
      // not move focus, so without this the cell keeps the caret and its typed
      // text — which reaches the host ONLY via `table-cell-edit` (blur/Enter) —
      // while the host acts on a document that never received it. For ctrl+s
      // that is data loss: SaveCommand persists EditorSession.SourceText and
      // reports success, with the typed text absent from the saved file.
      //
      // General by construction, not per-combo: every combo that gets here
      // means "act on the document", so all of them must carry the cell's text.
      // The exempt set above returns before this point precisely because those
      // combos mean something INSIDE the cell (Escape reverts; ctrl+z/ctrl+y
      // drive the native undo stack with the caret still in place), so they
      // must keep NOT committing. Ordering needs no timer: this rides the same
      // FIFO postMessage channel ahead of the shortcut, and the host handles
      // `table-cell-edit` synchronously while `host-shortcut` costs a
      // Dispatcher turn. A later blur re-posts nothing — postTableCellEdit's
      // lastSubmittedText guard already dedupes it.
      const pendingCell = editableTableCellFromEventTarget(event.target);
      if (pendingCell) {
        postTableCellEdit(pendingCell);
      }
      postHostMessage({ type: "host-shortcut", combo });
    },
    { capture: true }
  );
  window.addEventListener(
    "keyup",
    (event) => {
      const key = event.key.toLowerCase();
      if (key === "e" || (!event.ctrlKey && !event.metaKey)) {
        resetEditModeShortcut();
      }
    },
    { capture: true }
  );
  window.addEventListener("blur", resetEditModeShortcut);
}

function wireFileDrop(): void {
  document.addEventListener("dragenter", (event) => {
    if (!isFileDrag(event)) return;
    event.preventDefault();
    dropDragCounter++;
    if (dropDragCounter === 1) {
      setDropOverlayVisible(true);
      postHostMessage({ type: "drag-hover", hovering: true });
    }
  });

  document.addEventListener("dragover", (event) => {
    if (!isFileDrag(event)) return;
    event.preventDefault();
    if (event.dataTransfer) {
      event.dataTransfer.dropEffect = "copy";
    }
  });

  document.addEventListener("dragleave", (event) => {
    if (!isFileDrag(event)) return;
    dropDragCounter--;
    if (dropDragCounter <= 0) {
      dropDragCounter = 0;
      setDropOverlayVisible(false);
      postHostMessage({ type: "drag-hover", hovering: false });
    }
  });

  document.addEventListener("drop", async (event) => {
    if (!isFileDrag(event)) return;
    event.preventDefault();
    dropDragCounter = 0;
    setDropOverlayVisible(false);
    postHostMessage({ type: "drag-hover", hovering: false });

    const files = event.dataTransfer?.files;
    if (!files || files.length === 0) return;
    for (let i = 0; i < files.length; i++) {
      const file = files.item(i);
      if (file && isMarkdownFileName(file.name)) {
        try {
          const text = await file.text();
          postHostMessage({ type: "drop-file", name: file.name, text });
        } catch {
          // Ignore unreadable file; user can retry.
        }
        return;
      }
    }
  });
}

// Ctrl+F → in-document find bar. Renderer-side MVP: pure DOM, no host
// involvement. Limitation: the keystroke only fires when WebView2 has
// keyboard focus; if focus is on the Avalonia chrome (title bar, tab
// strip, etc.) the OS routes WM_KEYDOWN to Avalonia and this handler
// never sees it. Host-level Ctrl+F forwarding is a v0.3.1 backlog
// item — once Avalonia.Controls.WebView exposes the managed
// CoreWebView2 surface we can either bridge host KeyBindings into the
// WebView (same approach as `wireHostShortcuts` does for ctrl+e etc.)
// or call CoreWebView2.FindController natively.
//
// We register on `window` with capture so that Esc-while-find-bar-open
// is consumed before reaching the host-shortcuts forwarder (which
// would otherwise post "escape" to the host and trigger the global
// escape action). Ctrl+F is not in the host-shortcuts set, so the
// forwarder ignores it regardless.
function wireFindBar(): void {
  findBarController = createFindBar();
  window.addEventListener(
    "keydown",
    (event) => {
      // Toggle on Ctrl+F / Cmd+F. Treat any modifier-combo as
      // distinct from the bare key so e.g. Ctrl+Shift+F (potential
      // future "find in folder") does not steal the same accelerator.
      const isFindCombo =
        (event.ctrlKey || event.metaKey) &&
        !event.shiftKey &&
        !event.altKey &&
        event.key.toLowerCase() === "f";
      if (isFindCombo) {
        event.preventDefault();
        event.stopPropagation();
        findBarController?.toggle();
        return;
      }
      // Escape while find bar is open → close, and prevent the host
      // from also acting on Escape. When the bar is closed, let
      // Escape bubble normally (host may map it to "exit edit mode"
      // or similar).
      if (event.key === "Escape" && findBarController?.isOpen === true) {
        event.preventDefault();
        event.stopPropagation();
        findBarController.close();
      }
    },
    { capture: true }
  );
}

// Right-click → "Save Page As" snapshots the live DOM and writes it to
// disk. `@media print` does not apply, so the minimap and width handle
// (built by JS as direct children of <body>) leak into the saved HTML.
// We do NOT want to hide chrome on every context menu open — the user
// often invokes other items (Copy, Inspect Image, etc.) and the visual
// blink is unwelcome. Pattern that almost always means a save/inspect
// dialog opened: a `contextmenu` was just raised AND the window then
// loses focus. Hide chrome at that moment so Edge's DOM snapshot at
// save-confirm time does not include it; restore on focus return.
// No timers — the contextMenuPending flag is reset on focus along
// with the class, so false positives self-correct as soon as the user
// returns to the window.
let contextMenuPending = false;
function wireSaveAsPageChromeSuppress(): void {
  document.addEventListener("contextmenu", () => {
    contextMenuPending = true;
  });
  window.addEventListener("blur", () => {
    if (contextMenuPending) {
      document.body.classList.add("mm-saving");
    }
  });
  window.addEventListener("focus", () => {
    contextMenuPending = false;
    document.body.classList.remove("mm-saving");
  });
}

// === Applicate fork: PDF / print scale-to-fit ==================================
// Goal: the PDF/print output reproduces the READING VIEW, scaled to fit the
// printable page width (same column, same line breaks, same proportions as on
// screen). Two composed scales, both driven from measured widths (no timers):
//
//   1. GLOBAL document scale (`--mm-print-doc-scale`, consumed by the @media
//      print `zoom` on body > main.mm-document). The reading column is kept at
//      its on-screen width (--mm-document-max-width) and the whole document is
//      zoomed by min(1, printableWidth / readingColumnWidth) so the column maps
//      onto the printable width. `zoom` (not transform) so pagination reflows.
//   2. PER-BLOCK scale (`applyPrintFit`, printFit.ts): a block still wider than
//      the reading CONTENT column (max-width - 2*base-padding) after break-out
//      is scaled to the reading column; the global zoom then carries it, with
//      everything else, down to the page. The two compose (block->column,
//      column->page) — they do not double-shrink, so a wide formula fits the
//      column and no block is clipped.
//
// Both scales are written as inline custom properties consumed ONLY inside
// @media print, so the live on-screen reading view is never touched.
//
// Two trigger paths, both event/state-driven:
//   * window.__mmApplyPrintFit(pageWidthPx) / window.__mmClearPrintFit() - the
//     host awaits these via ExecuteScriptAsync right before/after
//     CoreWebView2.PrintToPdfAsync. Programmatic PDF export does NOT fire the
//     beforeprint event, so this deterministic host-driven hook is required for
//     the export path; the host passes the exact printable width from its own
//     CoreWebView2PrintSettings.
//   * beforeprint / afterprint - cover interactive OS / Ctrl+P printing (which
//     does fire them), using the derived A4 default printable width.
function applyPrintScaleToFit(printableWidthCssPx: number): void {
  // Reading COLUMN border-box width (the width-handle value) = what the @media
  // print `width` pins main to and what the global zoom must map onto the page.
  const readingColumnWidth = readDocumentMaxWidthFromCssModel();
  // Reading CONTENT column width = the column the text/blocks actually occupy
  // (border-box minus the symmetric base padding pinned in print). A block
  // wider than this is scaled to it by the per-block pass.
  const basePaddingX = readRootPixelVariable("--mm-document-base-padding-x", 72);
  const readingContentWidth = Math.max(1, readingColumnWidth - 2 * basePaddingX);

  const globalScale = computeGlobalPrintScale(printableWidthCssPx, readingColumnWidth);
  const main = document.querySelector<HTMLElement>(LIVE_DOCUMENT_ROOT_SELECTOR);
  if (main) {
    main.style.setProperty(PRINT_DOC_SCALE_VAR, `${globalScale}`);
  }
  applyPrintFit(document, readingContentWidth);
}

function clearPrintScaleToFit(): void {
  const main = document.querySelector<HTMLElement>(LIVE_DOCUMENT_ROOT_SELECTOR);
  if (main) {
    main.style.removeProperty(PRINT_DOC_SCALE_VAR);
  }
  clearPrintFit(document);
}

function wirePrintScaleToFit(): void {
  const rendererWindow = window as RendererWindow;
  rendererWindow.__mmApplyPrintFit = (pageContentWidthCssPx?: number): void => {
    const width =
      typeof pageContentWidthCssPx === "number" &&
      Number.isFinite(pageContentWidthCssPx) &&
      pageContentWidthCssPx > 0
        ? pageContentWidthCssPx
        : DEFAULT_PRINT_PAGE_CONTENT_WIDTH_PX;
    applyPrintScaleToFit(width);
  };
  rendererWindow.__mmClearPrintFit = (): void => {
    clearPrintScaleToFit();
  };
  window.addEventListener("beforeprint", () => {
    applyPrintScaleToFit(DEFAULT_PRINT_PAGE_CONTENT_WIDTH_PX);
  });
  window.addEventListener("afterprint", () => {
    clearPrintScaleToFit();
  });
}

document.addEventListener("securitypolicyviolation", (e) => {
  postHostMessage({
    type: "csp-violation",
    blockedURI: (e.blockedURI ?? "").substring(0, 200),
    violatedDirective: (e.violatedDirective ?? "").substring(0, 200),
    sourceFile: (e.sourceFile ?? "").substring(0, 200),
    lineNumber: e.lineNumber ?? 0,
    columnNumber: e.columnNumber ?? 0
  });
});

document.addEventListener("DOMContentLoaded", () => {
  let shellReadyPosted = false;
  const reportShellInitFailure = (reason: unknown): void => {
    if (shellReadyPosted) {
      return;
    }

    const message = getShellInitFailureMessage(reason);
    const failure: Extract<RendererMessage, { type: "shell-init-failed" }> = {
      type: "shell-init-failed",
    };
    if (message !== undefined) {
      failure.message = message;
    }
    postHostMessage(failure);
  };

  window.addEventListener("error", (event) => {
    reportShellInitFailure(event.message);
  });
  window.addEventListener("unhandledrejection", (event) => {
    reportShellInitFailure(event.reason);
  });

  emitMark("mm-doc-loaded");
  postPerfMark("mm-doc-loaded");
  requestAnimationFrame(() => {
    emitMark("mm-doc-painted");
    postPerfMark("mm-doc-painted");
  });
  installLongTaskObserver();
  applyViewerChromeState();
  applyDocumentScrollState();
  // Defer renderMath / renderMermaid / renderCodeBlocks to runInitialRenderPipeline,
  // which is triggered by the first reading-preferences message from the host.
  wireLinks();
  wireTaskCheckboxes();
  wireTableCellEditing();
  wireViewerInteraction();
  wireWheelProxy();
  wireFileDrop();
  // Find bar BEFORE host shortcuts so capture-phase Esc-while-bar-open
  // is consumed by the find bar's handler before reaching the
  // host-shortcuts forwarder.
  wireFindBar();
  wireHostShortcuts();
  wireSaveAsPageChromeSuppress();
  wirePrintScaleToFit();
  postHostMessage({
    type: "document-ready",
    mathCount: document.querySelectorAll("[data-tex]").length
  });
  shellReadyPosted = true;
  postScroll(currentDocumentRenderId);

  // Background observer for handle + minimap repositioning. Observes:
  //   .mm-document — catches max-width / padding changes (host reading-prefs,
  //     theme/font changes that affect column metrics)
  //   document.body — catches body content-area changes (html scrollbar
  //     appearing/disappearing as content-visibility blocks settle their real
  //     heights → shifts .mm-document's centered position without changing
  //     its own size, invisible to the .mm-document observer)
  // Gated during drag because scheduleWidthDragApply owns the live preview
  // without synchronous .mm-document geometry reads; canonical handle position
  // and minimap viewport are reconciled once the drag settles. Minimap
  // visibility toggles call updateWidthHandlePosition directly (see
  // updateMinimapVisibility) so they don't depend on this observer landing in
  // the same frame as the body class change.
  const documentElement = document.querySelector<HTMLElement>(".mm-document");
  if (documentElement) {
    const resizeObserver = new ResizeObserver(() => {
      if (widthHandleDragging) {
        return;
      }
      // Recovery door for the cold-start warm-up race: a phase-A refresh that
      // lands BEFORE the warm-up frame measures the contain-intrinsic-size
      // placeholders (~1089px), answers "not-scrollable", and latches
      // minimapSourceReady=false — which shouldShowMinimap then treats as a
      // permanent no. The growth to the real height is exactly the body-size
      // change this observer already exists to catch (see the comment above),
      // but both sinks below are viewport-only, so the correction was observed
      // and discarded; the minimap stayed hidden until a width drag happened
      // to re-enter via applyReadingPreferences.
      // This owner self-gates on `minimapSourceReady || !allowed`, so with a
      // live minimap it returns on its first line: the deliberate "resize does
      // not rebuild content" decoupling below is preserved, and no per-tick
      // rebuild appears while dragging the window. A successful build sets the
      // flag (cloneDocumentForMinimap), so the body-class toggle it triggers
      // re-enters here exactly once and then no-ops.
      // Now reached through the single height sink, which adds the VALUE half the
      // door never had: with a live minimap it refreshes the cached
      // minimapDocumentHeight instead of returning, and it does so BEFORE
      // scheduleResizeReactions() below, whose rAF calls
      // updateWidthHandlePositionForCurrentLayout — the one cached-height
      // consumer with no live fallback. Same tick, no added read at that consumer.
      //
      // DELIBERATELY OUTSIDE the minimap-panning suppression the three sinks below
      // now carry. Two independent reasons, either sufficient:
      //   * it performs none of the four things 269cc51 removes from drag frames.
      //     With a live clone this is one root.scrollHeight read, one scalar assign
      //     and invalidateMinimapCloneMeasuredGeometry — no block-index search, no
      //     math-observation-window recompute, no source-line IPC, no
      //     updateMinimapViewport. The heavy branch is behind its own
      //     `!minimapSourceReady` gate, and shouldShowMinimap lists that same flag
      //     among its preconditions, so the minimap a pointer can grab is by
      //     construction on the cheap branch;
      //   * suppressing it would REGRESS. minimapDocumentHeight has one OTHER
      //     refresh edge — the warm-up's own terminal frame, which reaches this same
      //     sink (the sink's own header names both, and warmupSlice calls its edge
      //     "a best-effort SECOND edge"). But that edge fires only when a warm-up
      //     run terminates, so it cannot serve a height change arriving at an
      //     arbitrary moment: this observer is the only edge reachable inside a
      //     minimap-panning gesture.
      //     And a dropped tick is not replayed: the
      //     release flush passes a layoutState, which takes the NON-invalidating
      //     branch of queueMinimapViewportUpdate. The warm-up's terminal-edge
      //     comment names exactly this shape for the widthHandleDragging gate —
      //     "nothing re-asks until the next unrelated resize". Adding a second
      //     drag flag to that gate would reproduce the dead end this door closed.
      //     Pinned by vitest/rendererMinimapDragResizeSuppress.test.ts.
      reconcileMinimapWithDocumentHeight();
      // 100ms-debounced rebuild path stays as-is — it's already coarse.
      queueMinimapRefreshAfterLayoutSettles();
      // Synchronous-layout reads (updateWidthHandlePosition reads
      // getBoundingClientRect) plus the viewport refresh are coalesced into
      // a single rAF via scheduleResizeReactions, so a fast window-edge drag
      // does not snap the chrome on every observer tick.
      scheduleResizeReactions();
      invalidateSourceLineAnchors();
      // Same suppression argument the scroll coalescer (queuePostScroll, below)
      // already passes, spelled identically — this call site was the ONLY
      // per-frame-reachable postScroll still taking the default `false`.
      // Suppressed, postScroll still publishes scrollTop/scrollHeight/
      // clientHeight, so the host scrollbar overlay keeps tracking a document
      // that resizes mid-pan; only the block-index searches and the
      // math-observation-window recompute defer to the unsuppressed release
      // flush. Read INSIDE the frame, not at schedule time, so a drag that
      // starts between the two is still seen.
      const renderId = currentDocumentRenderId;
      window.requestAnimationFrame(() => postScroll(renderId, isMinimapPanningDrag()));
    });
    resizeObserver.observe(documentElement);
    resizeObserver.observe(document.body);
  }

  document.fonts?.ready.then(() => {
    queueMinimapRefreshAfterLayoutSettles();
    invalidateSourceLineAnchors();
  }).catch(() => undefined);
});

const queuePostScroll = createScrollCoalescer({
  postScroll: (renderId) => {
    const layoutState = postScroll(renderId, isMinimapPanningDrag());
    if (layoutState !== null) {
      queueMinimapViewportUpdate(layoutState);
    }
  },
  schedule: (cb) => { window.requestAnimationFrame(cb); },
});

document.addEventListener("scroll", () => {
  queuePostScroll(currentDocumentRenderId);
  if (shouldQueuePreviewSourceLinePost(viewerChromeEnabled)) {
    queuePreviewSourceLinePost();
  }
}, { passive: true });

hostWindow.chrome?.webview?.addEventListener?.("message", (event) => handleHostMessage(event.data));
window.addEventListener("message", (event) => handleHostMessage(event.data));
// Resize-time reactive work (chrome reposition + minimap viewport refresh)
// is coalesced to at most one rAF per frame via scheduleResizeReactions; see
// its declaration for the rationale. CSS reflow on the document itself stays
// browser-native and is not affected by this debounce.
window.addEventListener("resize", () => {
  scheduleResizeReactions();
});

(window as unknown as { __mmPerfReport: typeof getReport; __mmFpsSampler: ReturnType<typeof getFpsSampler> }).__mmPerfReport = getReport;
(window as unknown as { __mmPerfReport: typeof getReport; __mmFpsSampler: ReturnType<typeof getFpsSampler> }).__mmFpsSampler = getFpsSampler();
(window as unknown as { __mmRendererState: { initialVisibleReady: Promise<void>; allMathRendered: Promise<void> } }).__mmRendererState = {
  get initialVisibleReady() { return currentController?.initialVisibleReady ?? Promise.resolve(); },
  get allMathRendered() { return currentController?.allMathRendered ?? Promise.resolve(); },
};

// Test-only seam — lets vitest exercise load-document/clear-document against
// the real renderer module-globals via the same dispatcher the WebView uses.
(window as unknown as { __mmRendererLoad: (msg: unknown) => void }).__mmRendererLoad =
  (msg) => handleHostMessage(msg);

// Narrow test reachability for the real Mermaid starter/lifecycle owners. The
// exports do not create an alternate implementation path; Vitest invokes the
// same functions used by the WebView dispatcher and initial render pipeline.
let fullRenderBarrierFailureForTesting: unknown | null = null;

function getMermaidLifecycleSnapshotForTesting() {
  return {
    documentIdentity,
    owner: mermaidLifecycleState.owner,
    retainedErrorCount: mermaidLifecycleState.owner === "terminal"
      ? mermaidLifecycleState.mermaidErrorCount
      : null,
    activeRenderCount: activeMermaidRenderCalls.size,
    generation: mermaidRenderGeneration,
    observerPresent: mermaidLazyObserver !== null,
    cacheResumeScheduled: mermaidCacheResumeTimer !== undefined,
    themeRefreshScheduled: themeMermaidRefreshTimer !== undefined,
  };
}

function setFullRenderBarrierFailureForTesting(reason: unknown | null): void {
  fullRenderBarrierFailureForTesting = reason;
}

export {
  PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES,
  PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET,
  captureRenderedHtmlSnapshot,
  enqueueLazyMermaidRender,
  evictProcessedDocumentCacheEntries,
  getMermaidLifecycleSnapshotForTesting,
  handlePrepareForExport,
  handleCaptureRenderedHtml,
  initMermaidWithTheme,
  installLazyMermaidObserver,
  renderMermaid,
  renderMermaidNodes,
  scheduleCachedMermaidResume,
  scheduleThemeMermaidRefresh,
  setFullRenderBarrierFailureForTesting,
};
