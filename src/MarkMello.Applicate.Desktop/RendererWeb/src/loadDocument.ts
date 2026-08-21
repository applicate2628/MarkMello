export type LoadDocumentMessage = {
  html?: string;
  documentName?: string;
  theme?: "light" | "dark" | "classic-white";
  renderId?: number;
  cacheKey?: string | null;
  skipFrameWait?: boolean;
  // PE r2 item G — host-provided per-document mermaid presence flag. The host
  // computes it as `body.HasMermaidBlock`, returned by
  // ApplicateHtmlMarkdownRenderer.RenderBodyAsync, and puts it on the
  // load-document message inside
  // ApplicateWebMarkdownDocumentView.QueueRenderShellAsync; renderer.ts copies
  // it across in handleHostMessage's "load-document" arm. The type is declared
  // HERE, not in renderer.ts.
  //
  // (Re-anchored 2026-08-21, because BOTH line numbers that stood here were
  // dead: `ApplicateWebMarkdownDocumentView.cs:557` had drifted onto an
  // unrelated comment about TOC-empty-on-open, and `renderer.ts:108` onto the
  // tail of a Window declaration. The identical `.cs:557` citation was
  // corrected in renderer.ts by `455b8bd`; this second copy survived because
  // the audit that found the first one scoped itself to renderer.ts. A wrong
  // citation propagates by copy, so finding one is a reason to search for its
  // siblings.)
  //
  // Threaded down into runInitialRenderPipeline so its mermaid init/render
  // calls skip when false. `undefined` defaults to running (backward-compat
  // for older docs that don't carry the flag).
  hasMermaid?: boolean;
  hasHljs?: boolean;
};

export type LoadDocumentDeps = {
  // PE r2 item G — accepts the per-document `hasMermaid` so the deps
  // closure in renderer.ts can build InitialRenderPipelineDeps with the
  // mermaid guard set correctly for this specific load. Omitting the arg
  // (e.g. test harness, first-reading-preferences bootstrap) leaves the
  // pipeline at the "run mermaid" default.
  runInitialRenderPipeline: (hasMermaid?: boolean, skipFrameWait?: boolean, renderId?: number, hasHljs?: boolean, ownsCompleteFreshBody?: boolean) => Promise<void>;
  cancelCurrentMathController: () => void;
  resetModuleGlobals: () => void;
  scrollWindowToTop: () => void;
  emitMark: (name: string, detail?: Record<string, unknown>) => void;
  ensureChromeNodes: (useCachedDocumentState?: boolean) => void;
  applyTheme: (theme: "light" | "dark" | "classic-white") => void;
  debugLog: (text: string) => void;
  // Takes the key of the document being switched TO, which the cache owner must
  // not evict while storing the outgoing one. See the call site below.
  preserveCurrentDocumentCache?: (pinnedKey?: string | null) => void;
  getCachedDocumentFragment?: (cacheKey: string) => DocumentFragment | undefined;
  setCurrentDocumentCacheKey?: (cacheKey: string | null) => void;
  restoreCachedScrollPosition?: () => void;
  completeCachedDocumentLoad?: (renderId?: number, hasMermaid?: boolean, hasHljs?: boolean, skipFrameWait?: boolean) => void;
  notifyDocumentCacheMiss?: (renderId?: number, cacheKey?: string) => void;
  notifyDocumentFirstPaint?: (renderId?: number) => void;
  onDocumentBodyMutated?: () => void;
};

export function applyLoadDocument(message: LoadDocumentMessage, deps: LoadDocumentDeps): void {
  const main = document.querySelector<HTMLElement>("main.mm-document");
  if (!main) {
    return;
  }

  deps.emitMark("mm-load-document", {
    documentName: message.documentName ?? "",
    htmlLength: message.html?.length ?? 0,
    renderId: message.renderId ?? null,
  });
  deps.debugLog(`load-document:start id=${message.renderId ?? "(none)"} name=${message.documentName ?? ""} theme=${message.theme ?? "(none)"} currentTheme=${document.documentElement.dataset.theme ?? "(none)"} htmlLength=${message.html?.length ?? 0}`);

  // Cancel before swap — the in-flight MathReadinessController owns Promises
  // that observers will resolve from the about-to-be-discarded DOM nodes.
  // Failing to cancel keeps frozen initialVisibleNodes pointing into the
  // detached subtree, producing phantom math marks against the previous doc.
  const restoreOnly = message.html === undefined;
  const isProgressiveInitial = message.cacheKey === null;
  let cachedFragment = restoreOnly && message.cacheKey
    ? deps.getCachedDocumentFragment?.(message.cacheKey)
    : undefined;
  if (cachedFragment === undefined && restoreOnly) {
    deps.emitMark("mm-load-document-cache-miss", {
      documentName: message.documentName ?? "",
      renderId: message.renderId ?? null,
    });
    deps.notifyDocumentCacheMiss?.(message.renderId, message.cacheKey ?? undefined);
    return;
  }

  // The store below evicts, and the lookup at the `!restoreOnly` branch further
  // down asks for `message.cacheKey` AFTER it. Hand the incoming key over as
  // non-evictable so a store can never destroy the entry this same load is about
  // to fetch. Passed unconditionally: on either path the incoming key is the one
  // document this load must not lose. Deliberately NOT fixed by reordering the
  // two calls — that would leave the invariant implicit in the call order of a
  // module already carrying the ordering-sensitivity note above.
  deps.preserveCurrentDocumentCache?.(message.cacheKey);
  deps.cancelCurrentMathController();
  deps.resetModuleGlobals();
  if (message.theme) {
    deps.applyTheme(message.theme);
  }

  if (!restoreOnly && message.cacheKey) {
    cachedFragment = deps.getCachedDocumentFragment?.(message.cacheKey);
  }

  if (cachedFragment !== undefined) {
    deps.emitMark("mm-load-document-cache-hit", {
      documentName: message.documentName ?? "",
      nodeCount: cachedFragment.childNodes.length,
      renderId: message.renderId ?? null,
    });
  }

  // Body swap (single innerHTML write). Minimap aside / width-handle / drop-overlay
  // are siblings of <main> under <body>, so they survive this swap. Their event
  // wiring (document-bound + window-bound listeners from wireLinks / wireFileDrop
  // etc.) survives too because the swap does not touch document or window.
  if (cachedFragment !== undefined) {
    main.replaceChildren(cachedFragment);
  } else {
    main.innerHTML = message.html ?? "";
  }
  deps.onDocumentBodyMutated?.();
  if (deps.notifyDocumentFirstPaint) {
    const notifyDocumentFirstPaint = deps.notifyDocumentFirstPaint;
    const renderId = message.renderId;
    const fromCache = cachedFragment !== undefined;
    // DIAGNOSTIC ONLY — these two marks add no scheduling and no branch; the
    // frame chain below is byte-for-byte the same chain as before.
    //
    // The window this double rAF spans is the ~1 s unlogged block after the
    // host's post-ready-enhancements-complete. Nothing distinguished "the
    // renderer is stuck inside a frame callback" from "the browser has not
    // reached the next frame yet", and those have completely different
    // explanations, so the frame boundaries themselves are the measurement.
    // `t` is the renderer's own clock: host perf-mark lines are stamped on
    // arrival, so a starved message pump would otherwise collapse these two
    // into one instant. Both carry renderId, and the host tags every
    // [renderer-perf] line with its shellDocumentId, so neither frame can be
    // attributed to the wrong host or the wrong switch by adjacency.
    window.requestAnimationFrame(() => {
      deps.emitMark("mm-load-frame-1", {
        renderId: renderId ?? null,
        cached: fromCache,
        t: Math.round(performance.now() * 10) / 10,
      });
      window.requestAnimationFrame(() => {
        deps.emitMark("mm-load-frame-2", {
          renderId: renderId ?? null,
          cached: fromCache,
          t: Math.round(performance.now() * 10) / 10,
        });
        notifyDocumentFirstPaint(renderId);
      });
    });
  }
  deps.setCurrentDocumentCacheKey?.(message.cacheKey ?? null);

  // The shell page is navigated once and reused for every document, so its
  // <title> ("MarkMello", ApplicateHtmlDocumentTemplate.BuildShell) is only ever
  // correct while no document is loaded. Nothing updated it on a swap, and the
  // page title is EXPORTED metadata: WebView2's PrintToPdfAsync writes it into
  // the PDF's Title field, and captureRenderedHtmlSnapshot clones
  // document.documentElement — <head><title> included — into the HTML export. So
  // every exported file was titled with the editor's name instead of its own.
  // This is the single write point for it: both "load-document" and
  // "load-cached-document" funnel through here carrying the host-supplied
  // documentName (= MarkdownSource.FileName, a bare file name — never the
  // absolute path, which must not leak into exported metadata). Setting it here
  // rather than from the host keeps one owner and no ordering race against the
  // body swap. Blank/absent name leaves the shell title standing.
  if (message.documentName) {
    document.title = message.documentName;
  }

  const firstHeading = main.querySelector("h1,h2,h3")?.textContent?.trim().replace(/\s+/g, " ").slice(0, 120) ?? "";
  deps.debugLog(`load-document:swapped id=${message.renderId ?? "(none)"} name=${message.documentName ?? ""} theme=${document.documentElement.dataset.theme ?? "(none)"} firstHeading=${firstHeading}`);

  // Re-anchor any chrome nodes that depend on the new body geometry (width-handle
  // position references the .mm-document bounding rect; minimap re-clones the new
  // contents on its Phase A/B rebuild). The ensureChromeNodes() callback wraps
  // ensureMinimap() / ensureWidthHandle() / ensureDropOverlay() so they recreate
  // detached nodes if a previous call accidentally removed them.
  deps.ensureChromeNodes(cachedFragment !== undefined);

  if (cachedFragment !== undefined) {
    deps.restoreCachedScrollPosition?.();
  } else {
    // Cold load starts at top. Cached loads restore their previous scroll
    // before layout-ready so the host never reveals the document at 0 first.
    deps.scrollWindowToTop();
  }

  // Re-run the initial render pipeline against the new body. The pipeline owns
  // math, layout-ready, document-ready emission, and post-ready rich enhancement.
  // PE r2 item G — thread the per-document `hasMermaid` flag down so the
  // pipeline can skip mermaid init+render entirely for docs without mermaid
  // blocks. Undefined defaults to running (backward-compat).
  if (cachedFragment !== undefined && deps.completeCachedDocumentLoad) {
    deps.completeCachedDocumentLoad(message.renderId, message.hasMermaid, message.hasHljs, message.skipFrameWait);
    return;
  }

  void deps.runInitialRenderPipeline(
    message.hasMermaid,
    message.skipFrameWait,
    message.renderId,
    message.hasHljs,
    !isProgressiveInitial);
}

export function clearDocumentState(deps: LoadDocumentDeps): void {
  const main = document.querySelector<HTMLElement>("main.mm-document");
  deps.emitMark("mm-clear-document");
  deps.debugLog("clear-document");
  deps.cancelCurrentMathController();
  deps.resetModuleGlobals();
  deps.setCurrentDocumentCacheKey?.(null);
  if (main) {
    main.innerHTML = "";
    deps.onDocumentBodyMutated?.();
  }
}
