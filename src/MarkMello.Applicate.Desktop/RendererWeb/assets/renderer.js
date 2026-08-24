"use strict";
(() => {
  // RendererWeb/src/minimapState.ts
  var DEFAULT_MINIMAP_POST_EPSILON = 0.5;
  function shouldPostMinimapState(previous, next, force = false, epsilon = DEFAULT_MINIMAP_POST_EPSILON) {
    if (force || !previous.hasPosted || previous.visible !== next.visible) {
      return true;
    }
    return Math.abs(next.reservedWidth - previous.reservedWidth) >= epsilon;
  }

  // RendererWeb/src/minimapLayout.ts
  var DEFAULT_MINIMUM_THUMB_HEIGHT = 22;
  function calculateMinimapDocumentWidth(input) {
    const width = input.borderBoxWidth - input.paddingLeft - input.paddingRight;
    return Number.isFinite(width) && width > 0 ? width : 1;
  }
  function calculateMinimapViewportLayout(input) {
    if (input.minimapWidth <= 0 || input.minimapHeight <= 0 || input.documentWidth <= 0 || input.documentHeight <= 0 || input.viewportHeight <= 0) {
      return null;
    }
    const minimumThumbHeight = input.minimumThumbHeight ?? DEFAULT_MINIMUM_THUMB_HEIGHT;
    const scale = Math.min(1, input.minimapWidth / input.documentWidth);
    const projectedDocumentHeight = input.documentHeight * scale;
    const maximumScrollTop = Math.max(0, input.documentHeight - input.viewportHeight);
    const scrollProgress = maximumScrollTop > 0 ? Math.max(0, Math.min(1, input.scrollTop / maximumScrollTop)) : 0;
    const overflowHeight = Math.max(0, projectedDocumentHeight - input.minimapHeight);
    const contentTranslateY = overflowHeight > 0 ? -scrollProgress * overflowHeight : 0;
    const thumbHeight = Math.min(
      input.minimapHeight,
      Math.max(minimumThumbHeight, input.viewportHeight * scale)
    );
    const rawThumbTop = input.scrollTop * scale + contentTranslateY;
    const maximumRawThumbTop = Math.max(0, maximumScrollTop * scale - overflowHeight);
    const maximumClampedThumbTop = Math.max(0, input.minimapHeight - thumbHeight);
    const thumbTravel = Math.min(maximumClampedThumbTop, maximumRawThumbTop);
    const thumbTop = Math.max(0, Math.min(thumbTravel, rawThumbTop));
    const thumbSlope = maximumScrollTop > 0 ? scale - overflowHeight / maximumScrollTop : scale;
    return {
      contentWidth: input.documentWidth,
      scale,
      contentTranslateY,
      transform: `translateY(${contentTranslateY}px) scale(${scale})`,
      thumbTop,
      thumbHeight,
      thumbTravel,
      thumbSlope,
      overflowHeight
    };
  }

  // RendererWeb/src/widthResizerVisibility.ts
  function normalizeWidthResizerVisibility(raw) {
    return raw === "always" ? "always" : "on-hover";
  }
  function getWidthResizerVisibilityClasses(visibility) {
    return {
      alwaysClass: visibility === "always"
    };
  }

  // RendererWeb/src/mermaidCostGuard.ts
  var MERMAID_MAX_LAYOUT_ELEMENTS = 500;
  var RELATION_TYPE_PREFIXES = [
    "classdiagram",
    "erdiagram",
    "statediagram",
    "requirement",
    // requirement | requirementDiagram
    "flowchart",
    // flowchart | flowchart-elk
    "graph"
  ];
  var HIERARCHY_TYPE_PREFIXES = ["mindmap"];
  var EDGE_CONNECTOR = /-->|---|--o|--\*|--\||<\|--|\*--|o--|\.\.>|\.\.\||<\.\.|\|\|--|\}o|o\{|\}\||\|\{|==>|===|-\.->|-\.-|-\.|->|<-|--|\.\./;
  var FRONT_MATTER_FENCE = /^\s*---\s*$/;
  var COMMENT_OR_DIRECTIVE = /^\s*%%/;
  function meaningfulLines(source) {
    let lines = source.split(/\r?\n/);
    let start = 0;
    while (start < lines.length && lines[start].trim() === "") start++;
    if (start < lines.length && FRONT_MATTER_FENCE.test(lines[start])) {
      let end = start + 1;
      while (end < lines.length && !FRONT_MATTER_FENCE.test(lines[end])) end++;
      lines = lines.slice(end < lines.length ? end + 1 : end);
    } else if (start > 0) {
      lines = lines.slice(start);
    }
    return lines.filter((line) => !COMMENT_OR_DIRECTIVE.test(line));
  }
  function classify(header) {
    for (const prefix of RELATION_TYPE_PREFIXES) {
      if (header.startsWith(prefix)) return "relation";
    }
    for (const prefix of HIERARCHY_TYPE_PREFIXES) {
      if (header.startsWith(prefix)) return "hierarchy";
    }
    return "other";
  }
  function assessMermaidRenderCost(source, limit = MERMAID_MAX_LAYOUT_ELEMENTS) {
    const lines = meaningfulLines(source);
    let headerIndex = -1;
    for (let i = 0; i < lines.length; i++) {
      if (lines[i].trim() !== "") {
        headerIndex = i;
        break;
      }
    }
    if (headerIndex === -1) {
      return { refuse: false, count: 0, limit, kind: "none", diagramType: "" };
    }
    const diagramType = lines[headerIndex].trim().toLowerCase().split(/\s+/)[0] ?? "";
    const family = classify(diagramType);
    const body = lines.slice(headerIndex + 1);
    if (family === "relation") {
      let count = 0;
      for (const line of body) {
        if (EDGE_CONNECTOR.test(line)) count++;
      }
      return { refuse: count > limit, count, limit, kind: "edges", diagramType };
    }
    if (family === "hierarchy") {
      let count = 0;
      for (const line of body) {
        if (line.trim() !== "") count++;
      }
      return { refuse: count > limit, count, limit, kind: "nodes", diagramType };
    }
    return { refuse: false, count: 0, limit, kind: "none", diagramType };
  }

  // RendererWeb/src/mermaidRender.ts
  function renderOversizePlaceholder(node, source, verdict) {
    let host = node.nextElementSibling;
    if (!host || !host.classList.contains("mm-mermaid-svg")) {
      host = document.createElement("div");
      host.className = "mm-mermaid-svg";
      node.after(host);
    }
    host.classList.add("mm-mermaid-oversize");
    host.replaceChildren();
    const noun = verdict.kind === "nodes" ? "nodes" : "elements";
    const note = document.createElement("div");
    note.className = "mm-mermaid-oversize-note";
    note.setAttribute("role", "note");
    note.textContent = `Diagram too large to render safely (${verdict.count} ${noun}, limit ${verdict.limit}). Rendering it would freeze the app, so the source is shown instead.`;
    const src = document.createElement("pre");
    src.className = "mm-mermaid-oversize-source";
    const code = document.createElement("code");
    code.textContent = source;
    src.appendChild(code);
    host.append(note, src);
  }
  function isMermaidNodeNearViewport(node, viewportHeight, marginPx) {
    const rect = node.getBoundingClientRect();
    return rect.bottom >= -marginPx && rect.top <= viewportHeight + marginPx;
  }
  var MIRROR_ID_SUFFIX = "-mm-mirror-";
  var IDREF_ATTRIBUTES = /* @__PURE__ */ new Set([
    "aria-labelledby",
    "aria-describedby",
    "aria-owns",
    "aria-controls",
    "aria-flowto"
  ]);
  var ID_REFERENCE_PATTERN = /#([A-Za-z0-9_\-\u0080-\uFFFF]+)/g;
  function mermaidSlotHost(node) {
    const sibling = node.nextElementSibling;
    if (sibling === null || !(sibling instanceof HTMLElement)) return null;
    return sibling.classList.contains("mm-mermaid-svg") ? sibling : null;
  }
  function makeCopiedSlotSelfContained(copy, suffix) {
    const elements = [copy, ...Array.from(copy.querySelectorAll("*"))];
    const renamed = /* @__PURE__ */ new Map();
    for (const element of elements) {
      const id = element.getAttribute("id");
      if (id === null || id === "" || renamed.has(id)) continue;
      renamed.set(id, id + suffix);
    }
    if (renamed.size === 0) return;
    for (const element of elements) {
      const id = element.getAttribute("id");
      const renamedId = id === null ? void 0 : renamed.get(id);
      if (renamedId !== void 0) element.setAttribute("id", renamedId);
      for (const attribute of Array.from(element.attributes)) {
        if (attribute.name === "id") continue;
        const value = attribute.value;
        const rewritten = rewriteIdReferences(value, renamed, IDREF_ATTRIBUTES.has(attribute.name));
        if (rewritten === value) continue;
        if (attribute.namespaceURI) element.setAttributeNS(attribute.namespaceURI, attribute.name, rewritten);
        else element.setAttribute(attribute.name, rewritten);
      }
      if (element.tagName.toLowerCase() !== "style") continue;
      const css = element.textContent ?? "";
      const rewrittenCss = rewriteIdReferences(css, renamed, false);
      if (rewrittenCss !== css) element.textContent = rewrittenCss;
    }
  }
  function rewriteIdReferences(value, renamed, isIdRefList) {
    if (isIdRefList) {
      const trimmed = value.trim();
      if (trimmed === "") return value;
      return trimmed.split(/\s+/).map((token) => renamed.get(token) ?? token).join(" ");
    }
    if (!value.includes("#")) return value;
    return value.replace(ID_REFERENCE_PATTERN, (match, name) => {
      const renamedId = renamed.get(name);
      return renamedId === void 0 ? match : `#${renamedId}`;
    });
  }
  function mirrorMermaidSlot(node, mirrors) {
    const sourceHost = mermaidSlotHost(node);
    const sourceRendered = node.classList.contains("is-rendered");
    for (let index = 0; index < mirrors.length; index++) {
      const mirror = mirrors[index];
      if (mirror === node) continue;
      const existingHost = mermaidSlotHost(mirror);
      if (!sourceRendered || sourceHost === null) {
        existingHost?.remove();
        mirror.classList.remove("is-rendered");
        continue;
      }
      const copy = sourceHost.cloneNode(true);
      makeCopiedSlotSelfContained(copy, `${MIRROR_ID_SUFFIX}${index}`);
      if (existingHost === null) mirror.after(copy);
      else existingHost.replaceWith(copy);
      mirror.classList.add("is-rendered");
    }
  }
  function propagateMermaidSlot(node, resolveMirrors) {
    if (resolveMirrors === void 0) return;
    const mirrors = resolveMirrors(node);
    if (mirrors.length === 0) return;
    mirrorMermaidSlot(node, mirrors);
  }
  async function renderMermaidNode(node, generation, getCurrentGeneration, mermaid, onLayoutBoxChange, resolveMirrors) {
    const codeEl = node.querySelector("code[data-mm-mermaid]");
    if (!codeEl) return;
    const source = codeEl.textContent ?? "";
    const cost = assessMermaidRenderCost(source);
    if (cost.refuse) {
      const wasRendered = node.classList.contains("is-rendered");
      renderOversizePlaceholder(node, source, cost);
      node.classList.add("is-rendered");
      propagateMermaidSlot(node, resolveMirrors);
      if (!wasRendered) onLayoutBoxChange?.();
      return;
    }
    let notifyLayoutBoxChange = false;
    try {
      const id = `mm-mermaid-${generation}-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
      const { svg } = await mermaid.render(id, source);
      if (getCurrentGeneration() !== generation) return;
      let svgHost = node.nextElementSibling;
      if (!svgHost || !svgHost.classList.contains("mm-mermaid-svg")) {
        svgHost = document.createElement("div");
        svgHost.className = "mm-mermaid-svg";
        node.after(svgHost);
      }
      svgHost.innerHTML = svg;
      const wasRendered = node.classList.contains("is-rendered");
      node.classList.add("is-rendered");
      notifyLayoutBoxChange = !wasRendered;
    } catch {
      if (getCurrentGeneration() !== generation) return;
      const wasRendered = node.classList.contains("is-rendered");
      node.classList.remove("is-rendered");
      const sibling = node.nextElementSibling;
      if (sibling?.classList.contains("mm-mermaid-svg")) sibling.remove();
      notifyLayoutBoxChange = wasRendered;
    }
    propagateMermaidSlot(node, resolveMirrors);
    if (notifyLayoutBoxChange) onLayoutBoxChange?.();
  }

  // RendererWeb/src/topVisibleBlockIndex.ts
  var LIVE_DOCUMENT_ROOT_SELECTOR = "body > main.mm-document";
  var LIVE_DOCUMENT_BLOCK_SELECTOR = `${LIVE_DOCUMENT_ROOT_SELECTOR} [data-mm-block-index]:not(.is-rendered)`;
  function liveBlockSelectorForIndex(blockIndex) {
    return `${LIVE_DOCUMENT_ROOT_SELECTOR} [data-mm-block-index="${blockIndex}"]:not(.is-rendered)`;
  }
  function collectLiveDocumentBlockElements(ownerDocument) {
    return Array.from(ownerDocument.querySelectorAll(LIVE_DOCUMENT_BLOCK_SELECTOR));
  }
  function createBlockElementIndex(elements) {
    const elementsByBlockIndex = /* @__PURE__ */ new Map();
    const positionsByBlockIndex = /* @__PURE__ */ new Map();
    for (let position = 0; position < elements.length; position++) {
      const element = elements[position];
      const blockIndex = readBlockIndex(element);
      if (blockIndex === null) {
        continue;
      }
      if (!elementsByBlockIndex.has(blockIndex)) {
        elementsByBlockIndex.set(blockIndex, element);
        positionsByBlockIndex.set(blockIndex, position);
      }
    }
    return { elements, elementsByBlockIndex, positionsByBlockIndex };
  }
  function findTopVisibleBlockIndexFromBlocks(blocks, scrollTop) {
    if (blocks.length === 0) {
      return null;
    }
    let lo = 0;
    let hi = blocks.length - 1;
    let firstAtOrBelowViewportTop = blocks.length;
    while (lo <= hi) {
      const mid = lo + (hi - lo >> 1);
      const block = blocks[mid];
      if (blockDocumentBottom(block) >= scrollTop) {
        firstAtOrBelowViewportTop = mid;
        hi = mid - 1;
      } else {
        lo = mid + 1;
      }
    }
    const index = firstAtOrBelowViewportTop === blocks.length ? blocks.length - 1 : firstAtOrBelowViewportTop;
    return readBlockIndex(blocks[index]);
  }
  function getDocumentViewportTopCloneYFromIndex(input) {
    if (input.topBlockIndex === null) {
      return null;
    }
    const startPosition = input.documentBlocks.positionsByBlockIndex.get(input.topBlockIndex);
    if (startPosition === void 0) {
      return null;
    }
    for (let position = startPosition; position < input.documentBlocks.elements.length; position++) {
      const documentBlock = input.documentBlocks.elements[position];
      const rect = documentBlock.getBoundingClientRect();
      if (rect.height <= 0 || rect.bottom < input.clientY) {
        continue;
      }
      const blockIndex = readBlockIndex(documentBlock);
      if (blockIndex === null) {
        continue;
      }
      const cloneBlock = input.cloneBlocks.elementsByBlockIndex.get(blockIndex);
      if (!cloneBlock) {
        continue;
      }
      const cloneTop = elementTopWithinContainer(cloneBlock, input.cloneContainer);
      if (cloneTop === null) {
        continue;
      }
      const offset = input.clientY - rect.top;
      const contribution = offset <= 0 ? offset : rect.height > 0 ? offset / rect.height * cloneBlock.offsetHeight : 0;
      return cloneTop + contribution;
    }
    return null;
  }
  function readBlockIndex(block) {
    const raw = block.dataset["mmBlockIndex"];
    const parsed = raw === void 0 ? Number.NaN : Number.parseInt(raw, 10);
    return Number.isFinite(parsed) ? parsed : null;
  }
  function blockDocumentBottom(block) {
    return blockDocumentTop(block) + block.offsetHeight;
  }
  function blockDocumentTop(block) {
    let top = 0;
    let current = block;
    while (current !== null) {
      top += current.offsetTop;
      const nextOffsetParent = current.offsetParent;
      current = nextOffsetParent instanceof HTMLElement ? nextOffsetParent : null;
    }
    return top;
  }
  function elementTopWithinContainer(element, container) {
    let top = 0;
    let current = element;
    while (current !== null && current !== container) {
      top += current.offsetTop;
      const nextOffsetParent = current.offsetParent;
      current = nextOffsetParent instanceof HTMLElement ? nextOffsetParent : null;
    }
    return current === container ? top : null;
  }

  // RendererWeb/src/mermaidSurface.ts
  function resolveLiveDocumentRoot(ownerDocument) {
    return ownerDocument.querySelector(LIVE_DOCUMENT_ROOT_SELECTOR);
  }
  function classifyMermaidSurface(node, roots) {
    if (roots.liveRoot !== null && roots.liveRoot.contains(node)) {
      return "live";
    }
    if (roots.followerRoot !== null && roots.followerRoot.contains(node)) {
      return "follower";
    }
    return "unscoped";
  }
  function partitionMermaidNodesBySurface(nodes, roots) {
    const deciding = [];
    let live = 0;
    let follower = 0;
    let unscoped = 0;
    for (const node of nodes) {
      const surface = classifyMermaidSurface(node, roots);
      if (surface === "follower") {
        follower++;
        continue;
      }
      if (surface === "live") {
        live++;
      } else {
        unscoped++;
      }
      deciding.push(node);
    }
    return { deciding, live, follower, unscoped };
  }
  function resolveMermaidMirrors(node, followerRoot) {
    if (followerRoot === null) {
      return [];
    }
    const key = readMermaidBlockIndexKey(node);
    if (key === null) {
      return [];
    }
    const mirrors = [];
    const candidates = followerRoot.querySelectorAll(
      `pre.mm-mermaid[data-mm-block-index="${key}"]`
    );
    for (const candidate of candidates) {
      if (candidate !== node) {
        mirrors.push(candidate);
      }
    }
    return mirrors;
  }
  function readMermaidBlockIndexKey(node) {
    const raw = node.dataset["mmBlockIndex"];
    if (raw === void 0) {
      return null;
    }
    return /^\d+$/.test(raw) ? raw : null;
  }

  // RendererWeb/src/hljsLanguage.ts
  var ALIASES = {
    js: "javascript",
    ts: "typescript",
    py: "python",
    rb: "ruby",
    sh: "bash",
    ps1: "powershell",
    rs: "rust",
    cs: "csharp",
    kt: "kotlin"
  };
  function normalizeHljsLanguage(name) {
    if (!name) return "plaintext";
    const lower = name.toLowerCase();
    return ALIASES[lower] ?? lower;
  }

  // RendererWeb/src/initialRenderPipeline.ts
  var DEFAULT_INITIAL_VISIBLE_READY_TIMEOUT_MS = 1200;
  var DEFAULT_INITIAL_VISUAL_SETTLE_TIMEOUT_MS = 1800;
  function deferPostReadyWork(deps, work) {
    if (deps.deferPostReadyWork) {
      deps.deferPostReadyWork(work);
      return;
    }
    globalThis.setTimeout(work, 0);
  }
  function isCurrentPipeline(deps) {
    return deps.isCurrent?.() !== false;
  }
  async function runPostReadyEnhancements(deps, shouldRunMermaid) {
    if (!isCurrentPipeline(deps)) return;
    deps.postPerfMark?.("post-ready-enhancements-start", { hasMermaid: shouldRunMermaid });
    try {
      if (shouldRunMermaid) {
        try {
          await deps.renderMermaid();
        } catch {
        }
      }
      if (!isCurrentPipeline(deps)) return;
      deps.renderCodeBlocks();
    } catch {
      deps.postPerfMark?.("post-ready-enhancements-error");
    } finally {
      if (isCurrentPipeline(deps)) {
        deps.postPerfMark?.("post-ready-enhancements-end", { hasMermaid: shouldRunMermaid });
      }
    }
  }
  async function waitForInitialVisibleReady(deps, mathController) {
    const timeoutMs = deps.initialVisibleReadyTimeoutMs ?? DEFAULT_INITIAL_VISIBLE_READY_TIMEOUT_MS;
    if (!Number.isFinite(timeoutMs) || timeoutMs <= 0) {
      await mathController.initialVisibleReady;
      return;
    }
    let timeout;
    const result = await Promise.race([
      mathController.initialVisibleReady.then(() => "ready"),
      new Promise((resolve) => {
        timeout = globalThis.setTimeout(() => resolve("timeout"), timeoutMs);
      })
    ]);
    if (timeout !== void 0) {
      globalThis.clearTimeout(timeout);
    }
    if (result === "timeout") {
      deps.postPerfMark?.("initial-visible-ready-timeout", {
        timeoutMs,
        totalMathCount: mathController.totalMathCount,
        visibleCount: mathController.initialVisibleNodes.size
      });
    }
  }
  async function waitForInitialVisualSettle(deps, mathController) {
    const visualSettleReady = mathController.initialVisualSettleReady;
    if (!visualSettleReady) {
      return;
    }
    const timeoutMs = DEFAULT_INITIAL_VISUAL_SETTLE_TIMEOUT_MS;
    let timeout;
    const result = await Promise.race([
      visualSettleReady.then(() => "ready", () => "error"),
      new Promise((resolve) => {
        timeout = globalThis.setTimeout(() => resolve("timeout"), timeoutMs);
      })
    ]);
    if (timeout !== void 0) {
      globalThis.clearTimeout(timeout);
    }
    if (result === "timeout") {
      deps.postPerfMark?.("initial-visual-settle-timeout", {
        timeoutMs,
        totalMathCount: mathController.totalMathCount
      });
    } else if (result === "error") {
      deps.postPerfMark?.("initial-visual-settle-error", {
        totalMathCount: mathController.totalMathCount
      });
    }
  }
  async function runInitialRenderPipeline(deps) {
    const theme = deps.getCurrentTheme();
    deps.applyTheme(theme);
    const shouldRunMermaid = deps.hasMermaid !== false;
    if (shouldRunMermaid) {
      deps.initMermaidWithTheme(theme);
    } else {
      deps.postPerfMark?.("mermaid-skipped", { hasMermaid: false });
    }
    const mathController = deps.renderMath();
    await waitForInitialVisibleReady(deps, mathController);
    if (!isCurrentPipeline(deps)) return;
    deps.scheduleLayoutReady();
    deferPostReadyWork(deps, () => {
      if (!isCurrentPipeline(deps)) return;
      void runPostReadyEnhancements(deps, shouldRunMermaid).then(() => {
        if (!isCurrentPipeline(deps)) return;
        deps.notifyPostReadyEnhancementsComplete?.();
        return waitForInitialVisualSettle(deps, mathController);
      });
    });
  }

  // RendererWeb/src/loadDocument.ts
  function applyLoadDocument(message, deps) {
    const main = document.querySelector("main.mm-document");
    if (!main) {
      return;
    }
    deps.emitMark("mm-load-document", {
      documentName: message.documentName ?? "",
      htmlLength: message.html?.length ?? 0,
      renderId: message.renderId ?? null
    });
    deps.debugLog(`load-document:start id=${message.renderId ?? "(none)"} name=${message.documentName ?? ""} theme=${message.theme ?? "(none)"} currentTheme=${document.documentElement.dataset.theme ?? "(none)"} htmlLength=${message.html?.length ?? 0}`);
    const restoreOnly = message.html === void 0;
    const isProgressiveInitial = message.cacheKey === null;
    let cachedFragment = restoreOnly && message.cacheKey ? deps.getCachedDocumentFragment?.(message.cacheKey) : void 0;
    if (cachedFragment === void 0 && restoreOnly) {
      deps.emitMark("mm-load-document-cache-miss", {
        documentName: message.documentName ?? "",
        renderId: message.renderId ?? null
      });
      deps.notifyDocumentCacheMiss?.(message.renderId, message.cacheKey ?? void 0);
      return;
    }
    deps.preserveCurrentDocumentCache?.(message.cacheKey);
    deps.cancelCurrentMathController();
    deps.resetModuleGlobals();
    if (message.theme) {
      deps.applyTheme(message.theme);
    }
    if (!restoreOnly && message.cacheKey) {
      cachedFragment = deps.getCachedDocumentFragment?.(message.cacheKey);
    }
    if (cachedFragment !== void 0) {
      deps.emitMark("mm-load-document-cache-hit", {
        documentName: message.documentName ?? "",
        nodeCount: cachedFragment.childNodes.length,
        renderId: message.renderId ?? null
      });
    }
    if (cachedFragment !== void 0) {
      main.replaceChildren(cachedFragment);
    } else {
      main.innerHTML = message.html ?? "";
    }
    deps.onDocumentBodyMutated?.();
    if (deps.notifyDocumentFirstPaint) {
      const notifyDocumentFirstPaint = deps.notifyDocumentFirstPaint;
      const renderId = message.renderId;
      const fromCache = cachedFragment !== void 0;
      window.requestAnimationFrame(() => {
        deps.emitMark("mm-load-frame-1", {
          renderId: renderId ?? null,
          cached: fromCache,
          t: Math.round(performance.now() * 10) / 10
        });
        window.requestAnimationFrame(() => {
          deps.emitMark("mm-load-frame-2", {
            renderId: renderId ?? null,
            cached: fromCache,
            t: Math.round(performance.now() * 10) / 10
          });
          notifyDocumentFirstPaint(renderId);
        });
      });
    }
    deps.setCurrentDocumentCacheKey?.(message.cacheKey ?? null);
    if (message.documentName) {
      document.title = message.documentName;
    }
    const firstHeading = main.querySelector("h1,h2,h3")?.textContent?.trim().replace(/\s+/g, " ").slice(0, 120) ?? "";
    deps.debugLog(`load-document:swapped id=${message.renderId ?? "(none)"} name=${message.documentName ?? ""} theme=${document.documentElement.dataset.theme ?? "(none)"} firstHeading=${firstHeading}`);
    deps.ensureChromeNodes(cachedFragment !== void 0);
    if (cachedFragment !== void 0) {
      deps.restoreCachedScrollPosition?.();
    } else {
      deps.scrollWindowToTop();
    }
    if (cachedFragment !== void 0 && deps.completeCachedDocumentLoad) {
      deps.completeCachedDocumentLoad(message.renderId, message.hasMermaid, message.hasHljs, message.skipFrameWait);
      return;
    }
    void deps.runInitialRenderPipeline(
      message.hasMermaid,
      message.skipFrameWait,
      message.renderId,
      message.hasHljs,
      !isProgressiveInitial
    );
  }
  function clearDocumentState(deps) {
    const main = document.querySelector("main.mm-document");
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

  // RendererWeb/src/performanceMarks.ts
  var MAX_RETAINED_MARKS = 500;
  var MAX_RETAINED_LONG_TASKS = 200;
  var MAX_RETAINED_QUEUE_SLICES = 200;
  function pushBounded(buffer, entry, cap) {
    buffer.push(entry);
    if (buffer.length > cap) {
      buffer.splice(0, buffer.length - cap);
    }
  }
  var state = {
    marks: [],
    pendingStarts: /* @__PURE__ */ new Map(),
    longTasks: [],
    scrollIpcCount: 0,
    mathRenderCount: 0,
    queueSlices: [],
    fpsSessions: {}
  };
  var hasPerformanceApi = typeof performance !== "undefined" && typeof performance.now === "function";
  function emitMark(name, detail) {
    if (!hasPerformanceApi) return;
    const mark = detail !== void 0 ? { name, startTime: performance.now(), duration: 0, detail } : { name, startTime: performance.now(), duration: 0 };
    pushBounded(state.marks, mark, MAX_RETAINED_MARKS);
  }
  function recordScrollIpc() {
    state.scrollIpcCount++;
    emitMark("mm-scroll-ipc");
  }
  function recordQueueSlice(name, durationMs, tasksCompleted) {
    pushBounded(state.queueSlices, { name, durationMs, tasksCompleted }, MAX_RETAINED_QUEUE_SLICES);
  }
  function getReport() {
    return {
      marks: [...state.marks],
      longTasks: [...state.longTasks],
      scrollIpcCount: state.scrollIpcCount,
      mathRenderCount: state.mathRenderCount,
      queueSlices: [...state.queueSlices],
      fpsSessions: { ...state.fpsSessions }
    };
  }
  function installLongTaskObserver() {
    if (typeof PerformanceObserver === "undefined") return () => {
    };
    try {
      const observer = new PerformanceObserver((list) => {
        for (const entry of list.getEntries()) {
          pushBounded(state.longTasks, entry, MAX_RETAINED_LONG_TASKS);
        }
      });
      observer.observe({ entryTypes: ["longtask"] });
      return () => observer.disconnect();
    } catch {
      emitMark("mm-longtask-observer-unsupported");
      return () => {
      };
    }
  }
  var currentSampler = null;
  function getFpsSampler() {
    return {
      start(key) {
        if (currentSampler?.running) currentSampler.running = false;
        currentSampler = {
          key,
          deltas: [],
          lastTime: 0,
          rafId: 0,
          running: true
        };
        const tick = (t) => {
          if (!currentSampler || !currentSampler.running) return;
          if (currentSampler.lastTime > 0) {
            currentSampler.deltas.push(t - currentSampler.lastTime);
          }
          currentSampler.lastTime = t;
          currentSampler.rafId = requestAnimationFrame(tick);
        };
        currentSampler.rafId = requestAnimationFrame(tick);
      },
      stop() {
        if (!currentSampler) {
          return { minFps: 0, p50: 0, p95: 0, sampleCount: 0 };
        }
        currentSampler.running = false;
        cancelAnimationFrame(currentSampler.rafId);
        const fps = currentSampler.deltas.map((d) => d > 0 ? 1e3 / d : 0).sort((a, b) => a - b);
        const session = {
          minFps: fps[0] ?? 0,
          p50: fps[Math.floor(fps.length * 0.5)] ?? 0,
          p95: fps[Math.floor(fps.length * 0.95)] ?? 0,
          sampleCount: fps.length
        };
        state.fpsSessions[currentSampler.key] = session;
        currentSampler = null;
        return session;
      }
    };
  }

  // RendererWeb/src/mathRenderQueue.ts
  function isTerminalMathState(state2) {
    return state2 === "true" || state2 === "failed";
  }
  var MathRenderQueue = class {
    constructor(deps) {
      this.deps = deps;
      this.high = [];
      this.low = [];
      this.inQueue = /* @__PURE__ */ new Map();
      this.taskListeners = /* @__PURE__ */ new Set();
      this.cancelled = false;
      this.processing = false;
      this.idlePromise = null;
      this.idleResolver = null;
      this.sliceCounter = 0;
    }
    enqueue(task, priority) {
      if (this.cancelled) return;
      if (isTerminalMathState(task.node.dataset["mmMathRendered"])) return;
      const existing = this.inQueue.get(task.node);
      if (existing) {
        if (priority === "high" && existing.priority === "low") {
          const idx = this.low.indexOf(existing);
          if (idx >= 0) this.low.splice(idx, 1);
          existing.priority = "high";
          this.high.push(existing);
        }
        return;
      }
      const entry = { task, priority };
      this.inQueue.set(task.node, entry);
      if (priority === "high") this.high.push(entry);
      else this.low.push(entry);
      this.kick();
    }
    start() {
      if (!this.idlePromise) {
        this.idlePromise = new Promise((resolve) => {
          this.idleResolver = resolve;
        });
      }
      const promise = this.idlePromise;
      if (this.high.length + this.low.length === 0 && !this.processing) {
        this.resolveIdle();
        return promise;
      }
      this.kick();
      return promise;
    }
    kick() {
      if (this.processing || this.cancelled) return;
      if (this.high.length + this.low.length === 0) return;
      this.processing = true;
      void this.processLoop();
    }
    async processLoop() {
      try {
        await this.deps.yield();
        while (!this.cancelled && this.high.length + this.low.length > 0) {
          const frameStart = this.deps.now();
          const budget = this.deps.timeBudgetMs ?? 7;
          let tasksCompleted = 0;
          while (!this.cancelled && this.high.length + this.low.length > 0) {
            const entry = this.high.length > 0 ? this.high.shift() : this.low.shift();
            this.inQueue.delete(entry.task.node);
            if (isTerminalMathState(entry.task.node.dataset["mmMathRendered"])) {
              continue;
            }
            try {
              this.deps.katex.render(entry.task.tex, entry.task.node, {
                throwOnError: false,
                displayMode: entry.task.displayMode,
                strict: "warn",
                trust: false
              });
              entry.task.node.dataset["mmMathRendered"] = "true";
              if (entry.task.displayMode) {
                entry.task.node.style.minHeight = "";
              }
            } catch (e) {
              entry.task.node.dataset["mmMathRendered"] = "failed";
              emitMark("mm-render-math-fail", { tex: entry.task.tex, error: String(e) });
            } finally {
              tasksCompleted++;
              for (const listener of this.taskListeners) listener(entry.task.node);
            }
            if (this.deps.now() - frameStart > budget) break;
          }
          const sliceName = `mm-queue-slice-${this.sliceCounter++}`;
          const sliceDurationMs = this.deps.now() - frameStart;
          emitMark(sliceName, { tasksCompleted, durationMs: sliceDurationMs });
          recordQueueSlice(sliceName, sliceDurationMs, tasksCompleted);
          if (!this.cancelled && this.high.length + this.low.length > 0) {
            await this.deps.yield();
          }
        }
      } finally {
        this.processing = false;
        this.resolveIdle();
      }
    }
    resolveIdle() {
      if (this.idleResolver) {
        const r = this.idleResolver;
        this.idleResolver = null;
        this.idlePromise = null;
        r();
      }
    }
    cancel() {
      this.cancelled = true;
      this.high.length = 0;
      this.low.length = 0;
      this.inQueue.clear();
      if (!this.processing) this.resolveIdle();
    }
    isProcessing() {
      return this.processing;
    }
    size() {
      return { high: this.high.length, low: this.low.length };
    }
    onTaskComplete(listener) {
      this.taskListeners.add(listener);
      return () => {
        this.taskListeners.delete(listener);
      };
    }
  };

  // RendererWeb/src/mathRenderInit.ts
  var INITIAL_LOOKAHEAD_PX = 500;
  var MATH_RENDER_FRAME_FALLBACK_MS = 32;
  var INITIAL_PAST_VIEWPORT_SCAN_LIMIT = 8;
  var MATH_OBSERVER_WINDOW_CAP = 320;
  var MATH_OBSERVER_MIN_PADDING_BLOCKS = 8;
  function complexityScore(tex) {
    let score = 1;
    score += (tex.match(/\\frac/g)?.length ?? 0) * 2;
    score += (tex.match(/\\sum/g)?.length ?? 0) * 2;
    score += (tex.match(/\\int/g)?.length ?? 0) * 2;
    score += (tex.match(/\\\\/g)?.length ?? 0) * 3;
    return score;
  }
  function reserveMathPlaceholder(node) {
    if (!node.classList.contains("math-display")) return;
    const tex = node.dataset["tex"] ?? "";
    const score = complexityScore(tex);
    const minHeight = Math.max(28, 28 * Math.ceil(score / 5));
    node.style.minHeight = `${minHeight}px`;
  }
  function getVisibilityElement(node) {
    if (node.classList.contains("math-inline")) {
      return node.parentElement ?? node;
    }
    return node;
  }
  function parseNonNegativeInt(value) {
    if (value === void 0 || value.trim() === "") {
      return null;
    }
    const parsed = Number.parseInt(value, 10);
    return Number.isFinite(parsed) && parsed >= 0 ? parsed : null;
  }
  function getMathBlockIndex(visEl) {
    const direct = parseNonNegativeInt(visEl.dataset["mmBlockIndex"]);
    if (direct !== null) return direct;
    const ancestor = visEl.closest("[data-mm-block-index]");
    return parseNonNegativeInt(ancestor?.dataset["mmBlockIndex"]);
  }
  function isBucketTerminal(bucket) {
    return bucket.nodes.every((node) => isTerminalMathState(node.dataset["mmMathRendered"]));
  }
  function lowerBound(values, target) {
    let low = 0;
    let high = values.length;
    while (low < high) {
      const mid = low + Math.floor((high - low) / 2);
      if (values[mid] < target) {
        low = mid + 1;
      } else {
        high = mid;
      }
    }
    return low;
  }
  function nowMs() {
    return typeof performance !== "undefined" && typeof performance.now === "function" ? performance.now() : 0;
  }
  function rafYield() {
    return new Promise((resolve) => {
      let resolved = false;
      let timeout;
      const finish = () => {
        if (resolved) return;
        resolved = true;
        if (timeout !== void 0) {
          window.clearTimeout(timeout);
        }
        resolve();
      };
      if (typeof window.requestAnimationFrame === "function") {
        timeout = window.setTimeout(finish, MATH_RENDER_FRAME_FALLBACK_MS);
        window.requestAnimationFrame(finish);
        return;
      }
      timeout = window.setTimeout(finish, 0);
    });
  }
  function renderMath(deps) {
    const mathNodes = Array.from(deps.documentRoot.querySelectorAll("[data-tex]"));
    const katex = deps.katex;
    if (!katex || mathNodes.length === 0) {
      return {
        initialVisibleReady: Promise.resolve(),
        allMathRendered: Promise.resolve(),
        cancel: () => {
        },
        initialVisibleNodes: /* @__PURE__ */ new Set(),
        totalMathCount: mathNodes.length,
        isCancelled: () => false
      };
    }
    mathNodes.filter((node) => !isTerminalMathState(node.dataset["mmMathRendered"])).forEach(reserveMathPlaceholder);
    const queue = new MathRenderQueue({
      katex,
      timeBudgetMs: 7,
      now: () => performance.now(),
      yield: rafYield
    });
    const viewportHeight = window.innerHeight;
    const initialVisibleNodes = /* @__PURE__ */ new Set();
    const rectCache = /* @__PURE__ */ new Map();
    let stopMeasuringInitialVisibility = false;
    let consecutivePastViewportElements = 0;
    let lastMeasuredVisibilityElement = null;
    const readRect = (element) => {
      const cached = rectCache.get(element);
      if (cached) return cached;
      const rect = element.getBoundingClientRect();
      rectCache.set(element, rect);
      return rect;
    };
    for (const node of mathNodes) {
      if (isTerminalMathState(node.dataset["mmMathRendered"])) {
        continue;
      }
      const visEl = getVisibilityElement(node);
      const tex = node.dataset["tex"] ?? "";
      const task = {
        node,
        tex,
        displayMode: node.classList.contains("math-display")
      };
      if (stopMeasuringInitialVisibility) {
        queue.enqueue(task, "low");
        continue;
      }
      const rect = readRect(visEl);
      if (rect.bottom >= -INITIAL_LOOKAHEAD_PX && rect.top <= viewportHeight + INITIAL_LOOKAHEAD_PX) {
        initialVisibleNodes.add(node);
        queue.enqueue(task, "high");
        consecutivePastViewportElements = 0;
      } else {
        queue.enqueue(task, "low");
        if (visEl !== lastMeasuredVisibilityElement) {
          lastMeasuredVisibilityElement = visEl;
          if (rect.top > viewportHeight + INITIAL_LOOKAHEAD_PX) {
            consecutivePastViewportElements++;
            if (consecutivePastViewportElements >= INITIAL_PAST_VIEWPORT_SCAN_LIMIT) {
              stopMeasuringInitialVisibility = true;
            }
          } else {
            consecutivePastViewportElements = 0;
          }
        }
      }
    }
    let initialPending = initialVisibleNodes.size;
    const initialVisibleReady = new Promise((resolve) => {
      if (initialPending === 0) {
        resolve();
        return;
      }
      const unsubscribe = queue.onTaskComplete((node) => {
        if (initialVisibleNodes.has(node)) {
          initialPending--;
          if (initialPending === 0) {
            unsubscribe();
            resolve();
          }
        }
      });
    });
    const allMathRendered = queue.start();
    const bucketByElement = /* @__PURE__ */ new Map();
    const buckets = [];
    for (const node of mathNodes) {
      const visEl = getVisibilityElement(node);
      let bucket = bucketByElement.get(visEl);
      if (!bucket) {
        bucket = {
          visEl,
          nodes: [],
          blockIndex: getMathBlockIndex(visEl),
          order: buckets.length,
          observed: false,
          terminal: false
        };
        buckets.push(bucket);
        bucketByElement.set(visEl, bucket);
      }
      bucket.nodes.push(node);
    }
    for (const bucket of buckets) {
      bucket.terminal = isBucketTerminal(bucket);
    }
    const bucketIndexesByBlock = /* @__PURE__ */ new Map();
    const unindexedBucketIndexes = [];
    for (const bucket of buckets) {
      if (bucket.blockIndex === null) {
        unindexedBucketIndexes.push(bucket.order);
        continue;
      }
      const indexes = bucketIndexesByBlock.get(bucket.blockIndex) ?? [];
      indexes.push(bucket.order);
      bucketIndexesByBlock.set(bucket.blockIndex, indexes);
    }
    const sortedBlockIndexes = Array.from(bucketIndexesByBlock.keys()).sort((left, right) => left - right);
    const activeObservedBuckets = /* @__PURE__ */ new Set();
    let lastTopBlockIndex = null;
    let lastBottomBlockIndex = null;
    let lastWindowStartBlockIndex = null;
    let lastWindowEndBlockIndex = null;
    let observerDisconnected = false;
    const observer = new IntersectionObserver((entries) => {
      const telemetryEnabled = isObservationTelemetryEnabled();
      const callbackStart = telemetryEnabled ? nowMs() : 0;
      for (const entry of entries) {
        const bucket = bucketByElement.get(entry.target);
        if (!bucket || bucket.terminal) continue;
        if (markBucketTerminal(bucket)) continue;
        for (const targetNode of bucket.nodes) {
          if (isTerminalMathState(targetNode.dataset["mmMathRendered"])) continue;
          const tex = targetNode.dataset["tex"] ?? "";
          const task = {
            node: targetNode,
            tex,
            displayMode: targetNode.classList.contains("math-display")
          };
          queue.enqueue(task, entry.isIntersecting ? "high" : "low");
        }
      }
      if (!telemetryEnabled) return;
      emitObservationMark({
        observedCount: activeObservedBuckets.size,
        candidateCount: entries.length,
        maxObservedCount: MATH_OBSERVER_WINDOW_CAP,
        topBlockIndex: lastTopBlockIndex,
        bottomBlockIndex: lastBottomBlockIndex,
        windowStartBlockIndex: lastWindowStartBlockIndex,
        windowEndBlockIndex: lastWindowEndBlockIndex,
        addedCount: 0,
        removedCount: 0,
        terminalRemovedCount: 0,
        updateDurationMs: 0,
        callbackDurationMs: nowMs() - callbackStart,
        reason: "callback"
      });
    }, { rootMargin: `${INITIAL_LOOKAHEAD_PX}px` });
    function markBucketTerminal(bucket) {
      if (bucket.terminal) return true;
      if (!isBucketTerminal(bucket)) return false;
      bucket.terminal = true;
      return true;
    }
    function pushCandidate(bucketIndex, candidates) {
      if (candidates.length >= MATH_OBSERVER_WINDOW_CAP) return;
      const bucket = buckets[bucketIndex];
      if (!bucket || markBucketTerminal(bucket)) return;
      candidates.push(bucket);
    }
    function collectDocumentOrderCandidates() {
      const candidates = [];
      let windowStartBlockIndex = null;
      let windowEndBlockIndex = null;
      for (let index = 0; index < buckets.length && candidates.length < MATH_OBSERVER_WINDOW_CAP; index++) {
        pushCandidate(index, candidates);
      }
      for (const bucket of candidates) {
        if (bucket.blockIndex === null) continue;
        windowStartBlockIndex = windowStartBlockIndex === null ? bucket.blockIndex : Math.min(windowStartBlockIndex, bucket.blockIndex);
        windowEndBlockIndex = windowEndBlockIndex === null ? bucket.blockIndex : Math.max(windowEndBlockIndex, bucket.blockIndex);
      }
      return { candidates, windowStartBlockIndex, windowEndBlockIndex };
    }
    function collectWindowCandidates(topBlockIndex, bottomBlockIndex) {
      if (sortedBlockIndexes.length === 0) {
        return collectDocumentOrderCandidates();
      }
      if (topBlockIndex === null) {
        return { candidates: [], windowStartBlockIndex: null, windowEndBlockIndex: null };
      }
      const candidates = [];
      const visibleStart = bottomBlockIndex === null ? topBlockIndex : Math.min(topBlockIndex, bottomBlockIndex);
      const visibleEnd = bottomBlockIndex === null ? topBlockIndex : Math.max(topBlockIndex, bottomBlockIndex);
      const visibleSpan = Math.max(0, visibleEnd - visibleStart);
      const padding = Math.max(MATH_OBSERVER_MIN_PADDING_BLOCKS, visibleSpan);
      const windowStartBlockIndex = Math.max(0, visibleStart - padding);
      const windowEndBlockIndex = visibleEnd + padding;
      const startIndex = lowerBound(sortedBlockIndexes, windowStartBlockIndex);
      for (let index = startIndex; index < sortedBlockIndexes.length && sortedBlockIndexes[index] <= windowEndBlockIndex; index++) {
        const blockIndex = sortedBlockIndexes[index];
        for (const bucketIndex of bucketIndexesByBlock.get(blockIndex) ?? []) {
          pushCandidate(bucketIndex, candidates);
          if (candidates.length >= MATH_OBSERVER_WINDOW_CAP) break;
        }
        if (candidates.length >= MATH_OBSERVER_WINDOW_CAP) break;
      }
      return { candidates, windowStartBlockIndex, windowEndBlockIndex };
    }
    function unobserveBucket(bucket) {
      if (!bucket.observed) return;
      observer.unobserve(bucket.visEl);
      bucket.observed = false;
      activeObservedBuckets.delete(bucket);
    }
    function emitObservationMark(detail) {
      deps.emitMathObserverWindowMark?.(detail);
    }
    function isObservationTelemetryEnabled() {
      if (!deps.emitMathObserverWindowMark) return false;
      return deps.isMathObserverWindowTelemetryEnabled?.() ?? true;
    }
    function updateMathObservationWindow(topBlockIndex, reason = "scroll", bottomBlockIndex = topBlockIndex, priorTerminalRemovedCount = 0) {
      if (observerDisconnected) {
        return null;
      }
      const telemetryEnabled = isObservationTelemetryEnabled();
      const updateStart = telemetryEnabled ? nowMs() : 0;
      lastTopBlockIndex = topBlockIndex;
      lastBottomBlockIndex = bottomBlockIndex;
      let terminalRemovedCount = priorTerminalRemovedCount;
      for (const bucket of Array.from(activeObservedBuckets)) {
        if (markBucketTerminal(bucket)) {
          unobserveBucket(bucket);
          terminalRemovedCount++;
        }
      }
      const selection = collectWindowCandidates(topBlockIndex, bottomBlockIndex);
      lastWindowStartBlockIndex = selection.windowStartBlockIndex;
      lastWindowEndBlockIndex = selection.windowEndBlockIndex;
      const desired = new Set(selection.candidates);
      let addedCount = 0;
      let removedCount = 0;
      for (const bucket of Array.from(activeObservedBuckets)) {
        if (!desired.has(bucket)) {
          unobserveBucket(bucket);
          removedCount++;
        }
      }
      for (const bucket of selection.candidates) {
        if (bucket.observed || markBucketTerminal(bucket)) continue;
        observer.observe(bucket.visEl);
        bucket.observed = true;
        activeObservedBuckets.add(bucket);
        addedCount++;
      }
      if (!telemetryEnabled) return null;
      const detail = {
        observedCount: activeObservedBuckets.size,
        candidateCount: selection.candidates.length,
        maxObservedCount: MATH_OBSERVER_WINDOW_CAP,
        topBlockIndex,
        bottomBlockIndex,
        windowStartBlockIndex: lastWindowStartBlockIndex,
        windowEndBlockIndex: lastWindowEndBlockIndex,
        addedCount,
        removedCount,
        terminalRemovedCount,
        updateDurationMs: nowMs() - updateStart,
        callbackDurationMs: 0,
        reason
      };
      emitObservationMark(detail);
      return detail;
    }
    function disconnectObserver(reason) {
      if (observerDisconnected) return;
      observerDisconnected = true;
      observer.disconnect();
      for (const bucket of activeObservedBuckets) {
        bucket.observed = false;
      }
      activeObservedBuckets.clear();
      if (!isObservationTelemetryEnabled()) return;
      emitObservationMark({
        observedCount: 0,
        candidateCount: 0,
        maxObservedCount: MATH_OBSERVER_WINDOW_CAP,
        topBlockIndex: lastTopBlockIndex,
        bottomBlockIndex: lastBottomBlockIndex,
        windowStartBlockIndex: lastWindowStartBlockIndex,
        windowEndBlockIndex: lastWindowEndBlockIndex,
        addedCount: 0,
        removedCount: 0,
        terminalRemovedCount: 0,
        updateDurationMs: 0,
        callbackDurationMs: 0,
        reason
      });
    }
    updateMathObservationWindow(
      deps.initialObservationTopBlockIndex ?? null,
      "initial",
      deps.initialObservationBottomBlockIndex ?? deps.initialObservationTopBlockIndex ?? null
    );
    const unobserveCompletedMath = queue.onTaskComplete((node) => {
      const bucket = bucketByElement.get(getVisibilityElement(node));
      if (!bucket || !markBucketTerminal(bucket)) return;
      const wasObserved = bucket.observed;
      unobserveBucket(bucket);
      if (wasObserved) {
        updateMathObservationWindow(lastTopBlockIndex, "complete-backfill", lastBottomBlockIndex, 1);
      }
    });
    let cancelled = false;
    void allMathRendered.then(() => {
      if (!cancelled) {
        disconnectObserver("drain");
      }
    });
    return {
      initialVisibleReady,
      allMathRendered,
      cancel: () => {
        cancelled = true;
        unobserveCompletedMath();
        disconnectObserver("cancel");
        queue.cancel();
      },
      initialVisibleNodes,
      totalMathCount: mathNodes.length,
      isCancelled: () => cancelled,
      updateMathObservationWindow
    };
  }

  // RendererWeb/src/schematicMinimap.ts
  function schedulePhaseBGeometryRefresh(deps) {
    return deps.allMathRendered.then(() => {
      deps.refresh("B");
    });
  }

  // RendererWeb/src/scrollCoalescer.ts
  function createScrollCoalescer(deps) {
    let pending = false;
    let pendingRenderId = null;
    return function queuePostScroll2(renderId) {
      pendingRenderId = renderId;
      if (pending) return;
      pending = true;
      deps.schedule(() => {
        pending = false;
        deps.postScroll(pendingRenderId);
      });
    };
  }

  // RendererWeb/src/widthHandleLayout.ts
  function clampWidthHandleLeft(input) {
    const hitArea = Math.max(0, input.hitArea);
    const minimapReservedWidth = Math.max(0, input.minimapReservedWidth);
    const viewportWidth = Math.max(0, input.viewportWidth);
    const minimapLeftEdge = viewportWidth - minimapReservedWidth;
    const maxLeftBeforeMinimap = Math.max(0, minimapLeftEdge - hitArea);
    return Math.max(0, Math.min(maxLeftBeforeMinimap, input.candidateLeft));
  }
  function calculateWidthHandleLeft(input) {
    const hitArea = Math.max(0, input.hitArea);
    const visibleTextRight = input.documentRight - Math.max(0, input.documentPaddingRight);
    const candidateLeft = visibleTextRight + hitArea;
    return clampWidthHandleLeft({
      candidateLeft,
      hitArea,
      minimapReservedWidth: input.minimapReservedWidth,
      viewportWidth: input.viewportWidth
    });
  }

  // RendererWeb/src/findBar.ts
  var FIND_BAR_CLASS = "mm-find-bar";
  var FIND_INPUT_CLASS = "mm-find-input";
  var FIND_COUNT_CLASS = "mm-find-count";
  var FIND_BTN_CLASS = "mm-find-btn";
  var FIND_DEBOUNCE_MS = 150;
  var HIGHLIGHT_ALL = "mm-find-all";
  var HIGHLIGHT_CURRENT = "mm-find-current";
  var SKIP_TAGS = /* @__PURE__ */ new Set(["SCRIPT", "STYLE", "NOSCRIPT", "ASIDE"]);
  var SKIP_CLASSES = /* @__PURE__ */ new Set([
    "mm-minimap",
    "mm-minimap-viewport",
    "mm-width-handle",
    "mm-drop-overlay",
    "katex-mathml",
    FIND_BAR_CLASS
  ]);
  var SKIP_SELECTOR = "pre.mm-mermaid.is-rendered";
  function getHighlightRegistry() {
    const css = window.CSS;
    return css?.highlights ?? null;
  }
  function makeHighlight(ranges) {
    const ctor = window.Highlight;
    if (ctor === void 0 || ranges.length === 0) {
      return null;
    }
    return new ctor(...ranges);
  }
  function findCaseInsensitiveMatchOffsets(haystack, needle) {
    const out = [];
    if (needle.length === 0) {
      return out;
    }
    const lowered = needle.toLowerCase();
    const text = haystack.toLowerCase();
    if (text.length !== haystack.length || text.length < lowered.length) {
      return out;
    }
    let idx = text.indexOf(lowered);
    while (idx !== -1) {
      out.push([idx, idx + lowered.length]);
      idx = text.indexOf(lowered, idx + lowered.length);
    }
    return out;
  }
  function buildMatches(root, needle) {
    const out = [];
    if (needle.length === 0) {
      return out;
    }
    const walker = document.createTreeWalker(
      root,
      NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT,
      {
        acceptNode(node) {
          if (node.nodeType === Node.ELEMENT_NODE) {
            const el = node;
            if (SKIP_TAGS.has(el.tagName)) {
              return NodeFilter.FILTER_REJECT;
            }
            for (const cls of SKIP_CLASSES) {
              if (el.classList.contains(cls)) {
                return NodeFilter.FILTER_REJECT;
              }
            }
            if (el.matches?.(SKIP_SELECTOR)) {
              return NodeFilter.FILTER_REJECT;
            }
            return NodeFilter.FILTER_SKIP;
          }
          return NodeFilter.FILTER_ACCEPT;
        }
      }
    );
    for (let cur = walker.nextNode(); cur !== null; cur = walker.nextNode()) {
      for (const [start, end] of findCaseInsensitiveMatchOffsets(cur.nodeValue ?? "", needle)) {
        const range = document.createRange();
        range.setStart(cur, start);
        range.setEnd(cur, end);
        out.push(range);
      }
    }
    return out;
  }
  function applyHighlights(s) {
    const reg = getHighlightRegistry();
    if (reg === null) {
      return;
    }
    if (s.matches.length === 0) {
      reg.delete(HIGHLIGHT_ALL);
      reg.delete(HIGHLIGHT_CURRENT);
      return;
    }
    const all = makeHighlight(s.matches);
    if (all !== null) {
      reg.set(HIGHLIGHT_ALL, all);
    }
    const currentRange = s.matches[s.currentIndex];
    if (currentRange !== void 0) {
      const current = makeHighlight([currentRange]);
      if (current !== null) {
        reg.set(HIGHLIGHT_CURRENT, current);
      }
    } else {
      reg.delete(HIGHLIGHT_CURRENT);
    }
  }
  function clearHighlights() {
    const reg = getHighlightRegistry();
    if (reg !== null) {
      reg.delete(HIGHLIGHT_ALL);
      reg.delete(HIGHLIGHT_CURRENT);
    }
  }
  function rebuildMatches(s) {
    s.matches = buildMatches(document.body, s.lastSearched);
    s.matchesDirty = false;
    if (s.matches.length === 0) {
      s.currentIndex = -1;
    } else {
      s.currentIndex = Math.min(Math.max(s.currentIndex, 0), s.matches.length - 1);
    }
  }
  function ensureFresh(s) {
    if (s.matchesDirty) {
      rebuildMatches(s);
    }
  }
  function scrollToCurrent(s) {
    const range = s.matches[s.currentIndex];
    if (range === void 0) {
      return;
    }
    const host = range.startContainer.parentElement;
    const block = host?.closest("main.mm-document > *") ?? host;
    block?.scrollIntoView({ block: "center" });
    let attempts = 0;
    const reaim = () => {
      if (++attempts > 3) {
        return;
      }
      const rect = range.getBoundingClientRect();
      if (rect.height === 0 && rect.width === 0) {
        window.requestAnimationFrame(reaim);
        return;
      }
      const viewport = window.innerHeight || document.documentElement.clientHeight;
      if (rect.top < 0 || rect.bottom > viewport) {
        const target = window.scrollY + rect.top - viewport / 2 + rect.height / 2;
        window.scrollTo({ top: Math.max(0, target), behavior: "instant" });
        window.requestAnimationFrame(reaim);
      }
    };
    window.requestAnimationFrame(reaim);
  }
  function updateCountDisplay(s) {
    if (s.input.value.length === 0) {
      s.count.textContent = "";
      s.bar.classList.remove("mm-find-no-match");
      return;
    }
    if (s.matches.length === 0) {
      s.count.textContent = "0 of 0";
      s.bar.classList.add("mm-find-no-match");
      return;
    }
    s.bar.classList.remove("mm-find-no-match");
    s.count.textContent = `${s.currentIndex + 1} of ${s.matches.length}`;
  }
  function runSearch(s, query) {
    s.lastSearched = query;
    if (query.length === 0) {
      s.matches = [];
      s.currentIndex = -1;
      s.matchesDirty = false;
      applyHighlights(s);
      updateCountDisplay(s);
      return;
    }
    s.matches = buildMatches(document.body, query);
    s.matchesDirty = false;
    s.currentIndex = s.matches.length > 0 ? 0 : -1;
    applyHighlights(s);
    if (s.currentIndex >= 0) {
      scrollToCurrent(s);
    }
    updateCountDisplay(s);
  }
  function navigate(s, direction) {
    ensureFresh(s);
    const n = s.matches.length;
    if (n === 0) {
      applyHighlights(s);
      updateCountDisplay(s);
      return;
    }
    if (s.currentIndex < 0) {
      s.currentIndex = direction === "next" ? 0 : n - 1;
    } else {
      s.currentIndex = (s.currentIndex + (direction === "next" ? 1 : -1) + n) % n;
    }
    applyHighlights(s);
    scrollToCurrent(s);
    updateCountDisplay(s);
  }
  function createFindBar() {
    let state2 = null;
    function buildDom() {
      const bar = document.createElement("div");
      bar.className = FIND_BAR_CLASS;
      bar.setAttribute("role", "search");
      bar.setAttribute("aria-label", "Find in document");
      const input = document.createElement("input");
      input.type = "search";
      input.className = FIND_INPUT_CLASS;
      input.setAttribute("aria-label", "Find in document");
      input.placeholder = "Find in document";
      input.spellcheck = false;
      input.autocomplete = "off";
      const count = document.createElement("span");
      count.className = FIND_COUNT_CLASS;
      count.setAttribute("aria-live", "polite");
      count.textContent = "";
      const prevBtn = document.createElement("button");
      prevBtn.type = "button";
      prevBtn.className = `${FIND_BTN_CLASS} ${FIND_BTN_CLASS}-prev`;
      prevBtn.setAttribute("aria-label", "Previous match");
      prevBtn.title = "Previous match (Shift+Enter)";
      prevBtn.textContent = "\u2191";
      const nextBtn = document.createElement("button");
      nextBtn.type = "button";
      nextBtn.className = `${FIND_BTN_CLASS} ${FIND_BTN_CLASS}-next`;
      nextBtn.setAttribute("aria-label", "Next match");
      nextBtn.title = "Next match (Enter)";
      nextBtn.textContent = "\u2193";
      const closeBtn = document.createElement("button");
      closeBtn.type = "button";
      closeBtn.className = `${FIND_BTN_CLASS} ${FIND_BTN_CLASS}-close`;
      closeBtn.setAttribute("aria-label", "Close find bar");
      closeBtn.title = "Close (Esc)";
      closeBtn.textContent = "\xD7";
      bar.appendChild(input);
      bar.appendChild(count);
      bar.appendChild(prevBtn);
      bar.appendChild(nextBtn);
      bar.appendChild(closeBtn);
      return {
        bar,
        input,
        count,
        prevBtn,
        nextBtn,
        closeBtn,
        debounceTimer: null,
        lastSearched: "",
        matches: [],
        currentIndex: -1,
        matchesDirty: false,
        observer: null
      };
    }
    function connectObserver(s) {
      if (s.observer !== null) {
        return;
      }
      const main = document.querySelector("main.mm-document");
      if (main === null) {
        return;
      }
      s.observer = new MutationObserver(() => {
        s.matchesDirty = true;
      });
      s.observer.observe(main, { childList: true, subtree: true });
    }
    function attachListeners(s) {
      s.input.addEventListener("input", () => {
        const query = s.input.value;
        if (s.debounceTimer !== null) {
          window.clearTimeout(s.debounceTimer);
        }
        s.debounceTimer = window.setTimeout(() => {
          s.debounceTimer = null;
          runSearch(s, query);
        }, FIND_DEBOUNCE_MS);
      });
      s.input.addEventListener("keydown", (event) => {
        if (event.key === "Enter") {
          event.preventDefault();
          if (s.debounceTimer !== null) {
            window.clearTimeout(s.debounceTimer);
            s.debounceTimer = null;
            runSearch(s, s.input.value);
            return;
          }
          navigate(s, event.shiftKey ? "prev" : "next");
        } else if (event.key === "Escape") {
          event.preventDefault();
          event.stopPropagation();
          close();
        }
      });
      s.prevBtn.addEventListener("click", () => {
        navigate(s, "prev");
        s.input.focus();
      });
      s.nextBtn.addEventListener("click", () => {
        navigate(s, "next");
        s.input.focus();
      });
      s.closeBtn.addEventListener("click", () => {
        close();
      });
    }
    function open() {
      if (state2 === null) {
        state2 = buildDom();
        attachListeners(state2);
        document.body.appendChild(state2.bar);
      } else if (state2.bar.parentNode === null) {
        document.body.appendChild(state2.bar);
      }
      state2.bar.classList.add("mm-find-bar-open");
      connectObserver(state2);
      state2.input.focus();
      state2.input.select();
    }
    function close() {
      if (state2 === null) {
        return;
      }
      if (state2.debounceTimer !== null) {
        window.clearTimeout(state2.debounceTimer);
        state2.debounceTimer = null;
      }
      if (state2.observer !== null) {
        state2.observer.disconnect();
        state2.observer = null;
      }
      state2.bar.classList.remove("mm-find-bar-open");
      state2.input.value = "";
      state2.lastSearched = "";
      state2.matches = [];
      state2.currentIndex = -1;
      state2.matchesDirty = false;
      state2.count.textContent = "";
      state2.bar.classList.remove("mm-find-no-match");
      clearHighlights();
    }
    function toggle() {
      if (state2 !== null && state2.bar.classList.contains("mm-find-bar-open")) {
        close();
      } else {
        open();
      }
    }
    return {
      open,
      close,
      toggle,
      get isOpen() {
        return state2 !== null && state2.bar.classList.contains("mm-find-bar-open");
      }
    };
  }

  // RendererWeb/src/sourceLineSync.ts
  var SOURCE_LINE_ANCHOR_SELECTOR = "[data-mm-source-line]";
  function shouldQueuePreviewSourceLinePost(viewerChromeEnabled2) {
    return !viewerChromeEnabled2;
  }
  function readSourceLineAnchors(root = document, scrollY = window.scrollY) {
    const anchors = [];
    for (const element of Array.from(root.querySelectorAll(SOURCE_LINE_ANCHOR_SELECTOR))) {
      const sourceLine = parseNonNegativeInt2(element.dataset["mmSourceLine"]);
      if (sourceLine === null) {
        continue;
      }
      const endLine = parseNonNegativeInt2(element.dataset["mmSourceEndLine"]) ?? sourceLine;
      anchors.push({
        sourceLine,
        endLine: Math.max(sourceLine, endLine),
        top: Math.max(0, element.getBoundingClientRect().top + scrollY)
      });
    }
    anchors.sort((left, right) => {
      const sourceComparison = left.sourceLine - right.sourceLine;
      return sourceComparison !== 0 ? sourceComparison : left.top - right.top;
    });
    return anchors;
  }
  function findScrollTopForSourceLine(anchors, sourceLine) {
    if (anchors.length === 0 || !Number.isFinite(sourceLine)) {
      return null;
    }
    const normalizedLine = Math.max(0, Math.floor(sourceLine));
    const selectedIndex = findLastAnchorIndexAtOrBeforeLine(anchors, normalizedLine);
    const selected = anchors[selectedIndex];
    const next = anchors[selectedIndex + 1] ?? null;
    if (next && normalizedLine > selected.endLine) {
      const lineSpan = Math.max(1, next.sourceLine - selected.sourceLine);
      const visualSpan = Math.max(0, next.top - selected.top);
      const ratio = clamp01((normalizedLine - selected.sourceLine) / lineSpan);
      return Math.max(0, selected.top + visualSpan * ratio);
    }
    if (next && normalizedLine > selected.sourceLine && normalizedLine <= selected.endLine) {
      const lineSpan = Math.max(1, selected.endLine - selected.sourceLine);
      const visualSpan = Math.max(0, next.top - selected.top);
      const ratio = clamp01((normalizedLine - selected.sourceLine) / lineSpan);
      return Math.max(0, selected.top + visualSpan * ratio);
    }
    return Math.max(0, selected.top);
  }
  function findSourceLineAtDocumentY(anchors, documentY) {
    if (anchors.length === 0 || !Number.isFinite(documentY)) {
      return null;
    }
    const normalizedY = Math.max(0, documentY);
    const selectedIndex = findLastAnchorIndexAtOrBeforeTop(anchors, normalizedY);
    const selected = anchors[selectedIndex];
    const next = anchors[selectedIndex + 1] ?? null;
    if (!next) {
      return selected.sourceLine;
    }
    const visualSpan = next.top - selected.top;
    if (visualSpan <= 1) {
      return selected.sourceLine;
    }
    const targetLine = selected.endLine > selected.sourceLine ? selected.endLine : next.sourceLine;
    const lineSpan = Math.max(0, targetLine - selected.sourceLine);
    if (lineSpan <= 0) {
      return selected.sourceLine;
    }
    const ratio = clamp01((normalizedY - selected.top) / visualSpan);
    return selected.sourceLine + Math.round(lineSpan * ratio);
  }
  function findLastAnchorIndexAtOrBeforeLine(anchors, sourceLine) {
    let low = 0;
    let high = anchors.length - 1;
    let result = 0;
    while (low <= high) {
      const mid = low + Math.floor((high - low) / 2);
      if (anchors[mid].sourceLine <= sourceLine) {
        result = mid;
        low = mid + 1;
      } else {
        high = mid - 1;
      }
    }
    return result;
  }
  function findLastAnchorIndexAtOrBeforeTop(anchors, documentY) {
    let low = 0;
    let high = anchors.length - 1;
    let result = 0;
    while (low <= high) {
      const mid = low + Math.floor((high - low) / 2);
      if (anchors[mid].top <= documentY) {
        result = mid;
        low = mid + 1;
      } else {
        high = mid - 1;
      }
    }
    return result;
  }
  function parseNonNegativeInt2(value) {
    if (value === void 0 || value.trim() === "") {
      return null;
    }
    const parsed = Number.parseInt(value, 10);
    return Number.isFinite(parsed) && parsed >= 0 ? parsed : null;
  }
  function clamp01(value) {
    return Math.max(0, Math.min(1, value));
  }

  // RendererWeb/src/minimapCache.ts
  function extractMinimapSnapshot(input) {
    if (!input.minimapContent || input.minimapContent.childNodes.length === 0) {
      return null;
    }
    const nodes = Array.from(input.minimapContent.childNodes);
    const content = input.ownerDocument.createDocumentFragment();
    content.append(...nodes);
    return {
      content,
      consumed: false,
      documentHeight: input.documentHeight,
      lastPostedState: { ...input.lastPostedState },
      contentStyle: {
        width: input.minimapContent.style.width,
        transform: input.minimapContent.style.transform
      },
      viewportStyle: {
        height: input.minimapViewport?.style.height ?? "",
        transform: input.minimapViewport?.style.transform ?? ""
      }
    };
  }
  function restoreMinimapSnapshot(snapshot, input) {
    if (snapshot.consumed) {
      throw new Error("restoreMinimapSnapshot: snapshot already adopted \u2014 its content fragment is empty.");
    }
    if (!input.minimapContent) {
      return null;
    }
    const contentNodeCount = snapshot.content.childNodes.length;
    snapshot.consumed = true;
    input.minimapContent.replaceChildren(snapshot.content);
    input.minimapContent.style.width = snapshot.contentStyle.width;
    input.minimapContent.style.transform = snapshot.contentStyle.transform;
    if (input.minimapViewport) {
      input.minimapViewport.style.height = snapshot.viewportStyle.height;
      input.minimapViewport.style.transform = snapshot.viewportStyle.transform;
    }
    return {
      contentNodeCount,
      documentHeight: snapshot.documentHeight,
      lastPostedState: { ...snapshot.lastPostedState }
    };
  }

  // RendererWeb/src/printFit.ts
  var PRINT_FIT_ATTR = "data-mm-print-fit";
  var PRINT_FIT_SCALE_VAR = "--mm-print-fit-scale";
  var PRINT_FIT_MARGIN_VAR = "--mm-print-fit-margin-bottom";
  var PRINT_DOC_SCALE_VAR = "--mm-print-doc-scale";
  function computeGlobalPrintScale(printableWidthPx, readingColumnWidthPx) {
    if (!Number.isFinite(printableWidthPx) || !Number.isFinite(readingColumnWidthPx)) {
      return 1;
    }
    if (printableWidthPx <= 0 || readingColumnWidthPx <= 0) {
      return 1;
    }
    return Math.min(1, printableWidthPx / readingColumnWidthPx);
  }
  var CANDIDATE_SELECTOR = ".math-display, .mm-table-scroll, pre";
  var A4_PORTRAIT_WIDTH_IN = 8.27;
  var PRINT_MARGIN_IN_PER_SIDE = 0.4;
  var CSS_PX_PER_IN = 96;
  var DEFAULT_PRINT_PAGE_CONTENT_WIDTH_PX = Math.floor(
    (A4_PORTRAIT_WIDTH_IN - 2 * PRINT_MARGIN_IN_PER_SIDE) * CSS_PX_PER_IN
  );
  function computePrintFit(input) {
    const { contentWidth, availableWidth, contentHeight, marginBottom } = input;
    if (!Number.isFinite(contentWidth) || !Number.isFinite(availableWidth)) {
      return null;
    }
    if (contentWidth <= 0 || availableWidth <= 0) {
      return null;
    }
    if (contentWidth <= availableWidth) {
      return null;
    }
    const scale = availableWidth / contentWidth;
    const reservedShift = Number.isFinite(contentHeight) && contentHeight > 0 ? contentHeight * (1 - scale) : 0;
    const correctedMargin = Number.isFinite(marginBottom) ? marginBottom - reservedShift : -reservedShift;
    return { scale, marginBottom: correctedMargin };
  }
  function parsePx(value) {
    const parsed = Number.parseFloat(value);
    return Number.isFinite(parsed) ? parsed : 0;
  }
  function measureNaturalSize(el) {
    const previous = {
      width: el.style.width,
      maxWidth: el.style.maxWidth,
      contentVisibility: el.style.contentVisibility
    };
    const table = el.querySelector(":scope > table");
    const previousTable = table ? { width: table.style.width, maxWidth: table.style.maxWidth } : null;
    try {
      el.style.width = "max-content";
      el.style.maxWidth = "none";
      el.style.contentVisibility = "visible";
      if (table) {
        table.style.width = "max-content";
        table.style.maxWidth = "none";
      }
      const rect = el.getBoundingClientRect();
      return { width: rect.width, height: rect.height };
    } finally {
      el.style.width = previous.width;
      el.style.maxWidth = previous.maxWidth;
      el.style.contentVisibility = previous.contentVisibility;
      if (table && previousTable) {
        table.style.width = previousTable.width;
        table.style.maxWidth = previousTable.maxWidth;
      }
    }
  }
  function clearPrintFitOne(el) {
    if (el.hasAttribute(PRINT_FIT_ATTR)) {
      el.removeAttribute(PRINT_FIT_ATTR);
    }
    el.style.removeProperty(PRINT_FIT_SCALE_VAR);
    el.style.removeProperty(PRINT_FIT_MARGIN_VAR);
  }
  function applyPrintFit(root, availableWidthPx) {
    if (!Number.isFinite(availableWidthPx) || availableWidthPx <= 0) {
      return;
    }
    const candidates = root.querySelectorAll(CANDIDATE_SELECTOR);
    candidates.forEach((el) => {
      const { width, height } = measureNaturalSize(el);
      if (!Number.isFinite(width) || width <= 0) {
        clearPrintFitOne(el);
        return;
      }
      const marginBottom = parsePx(getComputedStyle(el).marginBottom);
      const fit = computePrintFit({
        contentWidth: width,
        availableWidth: availableWidthPx,
        contentHeight: height,
        marginBottom
      });
      if (fit === null) {
        clearPrintFitOne(el);
        return;
      }
      el.style.setProperty(PRINT_FIT_SCALE_VAR, `${fit.scale}`);
      el.style.setProperty(PRINT_FIT_MARGIN_VAR, `${fit.marginBottom}px`);
      el.setAttribute(PRINT_FIT_ATTR, "");
    });
  }
  function clearPrintFit(root) {
    root.querySelectorAll(`[${PRINT_FIT_ATTR}]`).forEach((el) => {
      clearPrintFitOne(el);
    });
  }

  // RendererWeb/src/renderer.ts
  var hostWindow = window;
  var MINIMAP_CLASS = "mm-minimap";
  var MINIMAP_VIEWPORT_CLASS = "mm-minimap-viewport";
  var MINIMAP_VISIBLE_CLASS = "mm-has-minimap";
  var MINIMAP_REFRESH_DEBOUNCE_MS = 100;
  var WIDTH_HANDLE_CLASS = "mm-width-handle";
  var WIDTH_HANDLE_DRAGGING_CLASS = "mm-dragging";
  var WIDTH_RESIZER_ALWAYS_CLASS = "mm-width-resizer-always";
  var MODE_REVEAL_EASING = "cubic-bezier(0.215, 0.61, 0.355, 1)";
  var MODE_SETTLE_VIEWPORT_TOLERANCE = 2;
  var MODE_SETTLE_VIEWPORT_MAX_FRAMES = 18;
  var minimapMode = "off";
  var hasReceivedHostPreferences = false;
  var hasInitialLayoutSettled = false;
  var minimapViewportFrameRequested = false;
  var minimapViewportFrameHandle;
  var pendingMinimapViewportLayoutState = null;
  var minimapRefreshTimer;
  var minimapContentRefreshTimer;
  var minimapDeferredContentRefreshHandle = null;
  var progressiveMinimapRefreshGeneration = 0;
  var cachedGeometryRefreshTimer;
  var mermaidCacheResumeTimer;
  var resizeReactFrameRequested = false;
  var modeToggleProbeFrameRequested = false;
  var modeToggleSettleSequence = 0;
  var modeToggleProbeTransactionGeneration;
  var modeRevealPrepared = false;
  var modeRevealShield = null;
  var documentRevealShield = null;
  var minimapRoot = null;
  var minimapContent = null;
  var minimapViewport = null;
  var minimapCloneBlockElementIndex = createBlockElementIndex([]);
  var minimapCloneDirectBlockElements = [];
  var minimapCloneGeometryGeneration = 0;
  var minimapCloneSpaceLayout = null;
  var minimapContentHeight = null;
  var currentMinimapLayout = null;
  var minimapDragging = false;
  var minimapDragStartClientY = null;
  var minimapDragStartScrollTop = 0;
  var minimapDragMode = "tentative";
  var minimapDragSuppressedScrollFrames = 0;
  var minimapDragFinalFlushPending = false;
  var minimapDragGrabOffset = 0;
  var MINIMAP_DRAG_THRESHOLD_PX = 4;
  var minimapSourceReady = false;
  var documentIdentity = 0;
  var mermaidLifecycleState = { owner: "normal", identity: documentIdentity };
  var activeMermaidRenderCalls = /* @__PURE__ */ new Set();
  var mermaidRenderGeneration = 0;
  var mermaidLazyObserver = null;
  var mermaidLazyRenderQueue = Promise.resolve();
  var themeMermaidRefreshGeneration = 0;
  var themeMermaidRefreshTimer;
  var themeAppliedAckGeneration = 0;
  var initialRenderPipelineGeneration = 0;
  var initialRenderPipelineCompleted = false;
  var firstPrefsBootstrapSuppressedByLoadGeneration = null;
  var postReadyEnhancementsCompleted = false;
  var currentController = null;
  var MERMAID_EAGER_VIEWPORT_MARGIN_PX = 700;
  var MERMAID_LAZY_ROOT_MARGIN_PX = 1400;
  var THEME_MERMAID_REFRESH_DELAY_MS = 160;
  var THEME_APPLIED_ACK_FALLBACK_MS = 120;
  var POST_LAYOUT_READY_EDIT_PREVIEW_DELAY_MS = 120;
  var widthResizerVisibility = "on-hover";
  var viewerChromeEnabled = false;
  var documentScrollEnabled = true;
  var wheelProxyEnabled = false;
  var findBarController = null;
  var widthHandleRoot = null;
  var widthHandleDragging = false;
  var widthHandleStartClientX = 0;
  var widthHandleStartMaxWidth = 0;
  var pendingWidthDragDeltaX = 0;
  var widthHandleDragStartLeft = 0;
  var widthHandleDragHitArea = 24;
  var widthHandleDragMinimapReservedWidth = 0;
  var widthDragFrameRequested = false;
  var widthDragApplyFrameRequested = false;
  var widthDragPerfStartTime;
  var widthDragPerfMoveEvents = 0;
  var widthDragPerfMovePosts = 0;
  var widthDragPerfApplyFrames = 0;
  var widthDragPerfMaxApplyMs = 0;
  var widthDragPerfStartMaxWidth = 0;
  var widthDragPerfLastMaxWidth = 0;
  var layoutReadyGeneration = 0;
  var documentLoadGeneration = 0;
  var layoutReadyTimer;
  var postLayoutReadyWorkQueue = [];
  var lastPostedMinimapState = { hasPosted: false, visible: false, reservedWidth: 0 };
  var minimapPolicy = null;
  var sourceLineAnchors = [];
  var pendingSourceLineTarget = null;
  var previewSourceLineFrameRequested = false;
  var suppressPreviewSourceLineEmit = false;
  var suppressPreviewSourceLineSequence = 0;
  var lastPostedPreviewSourceLine = null;
  var liveDocumentBlockElements = [];
  var liveDocumentBlockElementIndex = createBlockElementIndex([]);
  var liveDocumentBlockElementsStale = true;
  var PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET = 97e4;
  var PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES = 12;
  function cloneHeadingPayload(heading) {
    return {
      ...heading,
      segments: heading.segments.map((segment) => ({ ...segment }))
    };
  }
  var processedDocumentCache = /* @__PURE__ */ new Map();
  var currentDocumentCacheKey = null;
  var currentDocumentRenderId = null;
  var restoredCachedLayoutState = null;
  var restoredCachedHeadings = null;
  var restoredCachedMinimapSnapshot = null;
  var lastExtractedHeadings = [];
  var lastKnownLayoutState = {
    scrollTop: 0,
    scrollHeight: 0,
    clientHeight: 0,
    topBlockIndex: null,
    topBlockOffsetPx: null
  };
  function hashDocumentHtml(html) {
    let hash = 2166136261;
    for (let index = 0; index < html.length; index++) {
      hash ^= html.charCodeAt(index);
      hash = Math.imul(hash, 16777619);
    }
    return (hash >>> 0).toString(16).padStart(8, "0");
  }
  function createProcessedDocumentCacheKey(html, theme) {
    return `${theme}|${html.length}|${hashDocumentHtml(html)}`;
  }
  function readProcessedDocumentCacheKeyTheme(cacheKey) {
    const separatorIndex = cacheKey.indexOf("|");
    return separatorIndex > 0 ? cacheKey.slice(0, separatorIndex) : "";
  }
  function getCachedProcessedDocumentFragment(cacheKey) {
    const cached = processedDocumentCache.get(cacheKey);
    if (cached === void 0) {
      return void 0;
    }
    processedDocumentCache.delete(cacheKey);
    restoredCachedLayoutState = { ...cached.layoutState };
    restoredCachedHeadings = cached.headings.map(cloneHeadingPayload);
    restoredCachedMinimapSnapshot = cached.minimapSnapshot;
    return cached.fragment;
  }
  function setCurrentProcessedDocumentCacheKey(cacheKey) {
    currentDocumentCacheKey = cacheKey;
  }
  function preserveCurrentProcessedDocument(pinnedIncomingKey) {
    if (!currentDocumentCacheKey || !initialRenderPipelineCompleted || !postReadyEnhancementsCompleted) {
      return;
    }
    const cacheKey = currentDocumentCacheKey;
    const main = document.querySelector("main.mm-document");
    if (!main || main.childNodes.length === 0) {
      return;
    }
    const fragment = document.createDocumentFragment();
    const nodes = Array.from(main.childNodes);
    fragment.append(...nodes);
    const elementWalkStartMs = performance.now();
    const elementCount = fragment.querySelectorAll("*").length;
    const elementWalkMs = performance.now() - elementWalkStartMs;
    for (const node of nodes) {
      if (node instanceof Element) {
        node.classList.remove("mm-warmed");
      }
    }
    const minimapSnapshot = extractMinimapSnapshot({
      ownerDocument: document,
      minimapContent,
      minimapViewport,
      documentHeight: minimapDocumentHeight,
      lastPostedState: lastPostedMinimapState
    });
    const weight = elementCount * (minimapSnapshot ? 2 : 1);
    processedDocumentCache.delete(cacheKey);
    processedDocumentCache.set(cacheKey, {
      fragment,
      nodeCount: nodes.length,
      elementCount,
      weight,
      layoutState: { ...lastKnownLayoutState },
      headings: lastExtractedHeadings.map(cloneHeadingPayload),
      minimapSnapshot
    });
    const { totalWeight, evicted, overBudget, staleEntries } = evictProcessedDocumentCacheEntries(
      processedDocumentCache,
      cacheKey,
      pinnedIncomingKey,
      getCurrentTheme()
    );
    currentDocumentCacheKey = null;
    postPerfMark("mm-document-cache-store", {
      entries: processedDocumentCache.size,
      nodeCount: nodes.length,
      elementCount,
      weight,
      totalWeight,
      elementWalkMs,
      evicted,
      overBudget,
      staleEntries
    });
  }
  function evictProcessedDocumentCacheEntries(cache, justStoredKey, pinnedIncomingKey, currentTheme) {
    let totalWeight = 0;
    let staleEntries = 0;
    for (const [key, entry] of cache) {
      totalWeight += entry.weight;
      if (readProcessedDocumentCacheKeyTheme(key) !== currentTheme) {
        staleEntries++;
      }
    }
    let evicted = 0;
    for (; ; ) {
      const overBudgetNow = totalWeight > PROCESSED_DOCUMENT_CACHE_WEIGHT_BUDGET;
      const overStaleCeilingNow = staleEntries > PROCESSED_DOCUMENT_CACHE_MAX_STALE_ENTRIES;
      if (!overBudgetNow && !overStaleCeilingNow) {
        break;
      }
      let victimKey;
      let victimWeight = 0;
      let victimIsStale = false;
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
      if (victimKey === void 0 && overBudgetNow) {
        for (const [key, entry] of cache) {
          if (key === justStoredKey || key === pinnedIncomingKey) {
            continue;
          }
          victimKey = key;
          victimWeight = entry.weight;
          break;
        }
      }
      if (victimKey === void 0) {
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
      staleEntries
    };
  }
  function applyViewerChromeState() {
    document.documentElement.dataset.mmChrome = viewerChromeEnabled ? "on" : "off";
  }
  function applyDocumentScrollState() {
    document.documentElement.dataset.mmDocumentScroll = documentScrollEnabled ? "on" : "off";
    if (!documentScrollEnabled) {
      window.scrollTo({ left: 0, top: 0, behavior: "instant" });
    }
  }
  function clampModeRevealDuration(durationMs) {
    return typeof durationMs === "number" && Number.isFinite(durationMs) ? Math.max(0, Math.min(600, Math.round(durationMs))) : 0;
  }
  function getModeRevealTarget() {
    return document.querySelector("main.mm-document");
  }
  function getRevealShieldBackground(theme = getCurrentTheme()) {
    const bodyBackground = window.getComputedStyle(document.body).backgroundColor;
    if (bodyBackground && bodyBackground !== "rgba(0, 0, 0, 0)" && bodyBackground !== "transparent") {
      return bodyBackground;
    }
    return theme === "dark" ? "#11100d" : "#ffffff";
  }
  function getModeRevealShieldBackground() {
    return getRevealShieldBackground();
  }
  function getThemeRevealShieldBackground(theme) {
    if (theme === "dark") {
      return "#11100d";
    }
    if (theme === "classic-white") {
      return "#ffffff";
    }
    return "#fcfaf6";
  }
  function ensureModeRevealShield() {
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
      viewportHeight: window.innerHeight
    });
    return modeRevealShield;
  }
  function clearModeRevealShield() {
    if (modeRevealShield) {
      postPerfMark("mm-mode-reveal-shield-cleared", {
        connected: modeRevealShield.isConnected,
        opacity: modeRevealShield.style.opacity
      });
    }
    modeRevealShield?.remove();
    modeRevealShield = null;
  }
  function ensureDocumentRevealShield() {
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
      viewportHeight: window.innerHeight
    });
    return documentRevealShield;
  }
  function clearDocumentRevealShield() {
    if (documentRevealShield) {
      postPerfMark("mm-document-reveal-shield-cleared", {
        connected: documentRevealShield.isConnected,
        opacity: documentRevealShield.style.opacity
      });
    }
    documentRevealShield?.remove();
    documentRevealShield = null;
  }
  function prepareDocumentReveal(durationMs, theme) {
    const shield = ensureDocumentRevealShield();
    shield.style.background = theme ? getThemeRevealShieldBackground(theme) : getRevealShieldBackground();
    shield.style.opacity = "1";
    shield.style.transition = "none";
    postPerfMark("mm-document-reveal-shield-prepared", {
      durationMs: clampModeRevealDuration(durationMs),
      viewportWidth: window.innerWidth,
      viewportHeight: window.innerHeight,
      connected: shield.isConnected
    });
  }
  function startDocumentReveal(durationMs) {
    postPerfMark("mm-document-reveal-start", {
      durationMs: clampModeRevealDuration(durationMs),
      hasShield: documentRevealShield !== null,
      shieldConnected: documentRevealShield?.isConnected ?? false
    });
    clearDocumentRevealShield();
  }
  function prepareModeReveal(durationMs) {
    modeRevealPrepared = true;
    const shield = ensureModeRevealShield();
    shield.style.background = getModeRevealShieldBackground();
    shield.style.opacity = "1";
    shield.style.transition = "none";
    postPerfMark("mm-mode-reveal-shield-prepared", {
      durationMs: clampModeRevealDuration(durationMs),
      viewportWidth: window.innerWidth,
      viewportHeight: window.innerHeight,
      connected: shield.isConnected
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
  function startModeReveal(durationMs) {
    modeRevealPrepared = false;
    const target = getModeRevealTarget();
    postPerfMark("mm-mode-reveal-start", {
      durationMs: clampModeRevealDuration(durationMs),
      hasShield: modeRevealShield !== null,
      shieldConnected: modeRevealShield?.isConnected ?? false,
      hasTarget: target !== null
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
  function postHostMessage(message) {
    const serialized = JSON.stringify(message);
    if (hostWindow.chrome?.webview) {
      hostWindow.chrome.webview.postMessage(message);
      return;
    }
    hostWindow.invokeCSharpAction?.(serialized);
  }
  function getShellInitFailureMessage(reason) {
    if (typeof reason === "string") {
      return reason.substring(0, 200) || void 0;
    }
    if (reason instanceof Error) {
      return reason.message.substring(0, 200) || void 0;
    }
    if (reason !== null && typeof reason === "object" && "message" in reason) {
      const message = reason.message;
      if (typeof message === "string") {
        return message.substring(0, 200) || void 0;
      }
    }
    return void 0;
  }
  function postDebugLog(text) {
    postHostMessage({ type: "debug-log", text });
  }
  function postPerfMark(name, detail) {
    const message = { type: "perf-mark", name };
    if (detail !== void 0) {
      try {
        message.detail = JSON.stringify(detail);
      } catch {
      }
    }
    postHostMessage(message);
  }
  function perfMarkTime() {
    return Math.round(performance.now() * 10) / 10;
  }
  function emitMinimapDragSuppressPerfMark(name, detail) {
    if (hostWindow.__mmMathObserverPerfEnabled !== true) {
      return;
    }
    emitMark(name, detail);
    postPerfMark(name, detail);
  }
  function countFailedInSet(nodes) {
    let count = 0;
    for (const node of nodes) {
      if (node.dataset["mmMathRendered"] === "failed") count++;
    }
    return count;
  }
  function hasUnrenderedDocumentMath() {
    return document.querySelector(".mm-document [data-tex]:not([data-mm-math-rendered])") !== null;
  }
  function renderMath2() {
    emitMark("mm-render-math-start", { mathCount: document.querySelectorAll("[data-tex]").length });
    const katex = hostWindow.katex ?? void 0;
    const controller = renderMath({
      katex,
      documentRoot: document,
      initialObservationTopBlockIndex: findTopVisibleBlockIndex(),
      initialObservationBottomBlockIndex: findBottomVisibleBlockIndex(),
      isMathObserverWindowTelemetryEnabled: () => hostWindow.__mmMathObserverPerfEnabled === true,
      emitMathObserverWindowMark: (detail) => emitMark("mm-math-observer-window", detail)
    });
    const phaseBDocumentCacheKey = currentDocumentCacheKey;
    const initialVisualSettleReady = schedulePhaseBGeometryRefresh({
      allMathRendered: controller.allMathRendered,
      refresh: (phase) => {
        if (phaseBDocumentCacheKey !== currentDocumentCacheKey || controller.isCancelled()) {
          return;
        }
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
      }
    });
    const readinessController = {
      ...controller,
      initialVisualSettleReady
    };
    currentController = readinessController;
    controller.initialVisibleReady.then(() => {
      emitMark("mm-initial-visible-ready", {
        visibleCount: controller.initialVisibleNodes.size,
        failedCount: countFailedInSet(controller.initialVisibleNodes)
      });
      postPerfMark("mm-initial-visible-ready", {
        visibleCount: controller.initialVisibleNodes.size,
        failedCount: countFailedInSet(controller.initialVisibleNodes)
      });
      refreshInitialVisibleMinimapContent();
      hasInitialLayoutSettled = true;
      updateWidthHandlePositionForCurrentLayout();
      invalidateSourceLineAnchors();
    });
    controller.allMathRendered.then(() => {
      invalidateSourceLineAnchors();
      const allMathNodes = Array.from(document.querySelectorAll("[data-tex]"));
      emitMark("mm-all-math-rendered", {
        totalCount: controller.totalMathCount,
        failedCount: countFailedInSet(allMathNodes),
        cancelled: controller.isCancelled()
      });
    });
    return readinessController;
  }
  function getCurrentTheme() {
    const theme = document.documentElement.dataset.theme;
    return theme === "dark" || theme === "classic-white" ? theme : "light";
  }
  function applyTheme(theme) {
    document.documentElement.dataset.theme = theme;
  }
  function isNormalMermaidOwner(identity = documentIdentity) {
    return mermaidLifecycleState.owner === "normal" && mermaidLifecycleState.identity === identity && documentIdentity === identity;
  }
  function resolveMermaidMirrorsForNode(node) {
    const followerRoot = minimapContent;
    if (followerRoot === null) return [];
    const liveRoot = resolveLiveDocumentRoot(document);
    if (classifyMermaidSurface(node, { liveRoot, followerRoot }) !== "live") return [];
    const mirrors = resolveMermaidMirrors(node, followerRoot);
    postPerfMark("mm-mermaid-mirrored", {
      blockIndex: node.dataset["mmBlockIndex"] ?? null,
      mirrors: mirrors.length
    });
    return mirrors;
  }
  function trackMermaidRenderCall(node, generation, mermaid) {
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
    }).catch(() => void 0);
    return renderCall;
  }
  async function drainActiveMermaidRenderCalls() {
    while (activeMermaidRenderCalls.size > 0) {
      await Promise.allSettled(Array.from(activeMermaidRenderCalls));
    }
  }
  function releaseAbandonedMermaidRenderCalls() {
    activeMermaidRenderCalls.clear();
    mermaidLazyRenderQueue = Promise.resolve();
  }
  function establishNormalMermaidOwnerAfterBodyMutation() {
    const identity = ++documentIdentity;
    mermaidLifecycleState = { owner: "normal", identity };
  }
  function initMermaidWithTheme(theme) {
    if (!isNormalMermaidOwner()) return;
    hostWindow.mermaid?.initialize({
      startOnLoad: false,
      theme: theme === "dark" ? "dark" : "default",
      securityLevel: "strict",
      maxTextSize: 1e5
    });
  }
  async function renderMermaidNodes(allNodes, mermaid, perfMarkName = "mm-mermaid-visible-first") {
    const identity = documentIdentity;
    if (!isNormalMermaidOwner(identity)) return;
    if (allNodes.length === 0) return;
    const generation = ++mermaidRenderGeneration;
    mermaidLazyRenderQueue = Promise.resolve();
    const viewportHeight = getViewportHeightForMermaid();
    const surfaces = partitionMermaidNodesBySurface(allNodes, {
      liveRoot: resolveLiveDocumentRoot(document),
      followerRoot: minimapContent
    });
    const decidingNodes = surfaces.deciding;
    const eagerNodes = decidingNodes.filter((node) => isMermaidNodeNearViewport(node, viewportHeight, MERMAID_EAGER_VIEWPORT_MARGIN_PX));
    const eagerSet = new Set(eagerNodes);
    const lazyNodes = decidingNodes.filter((node) => !eagerSet.has(node));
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
    for (const node of eagerNodes) {
      await trackMermaidRenderCall(node, generation, mermaid);
      if (generation !== mermaidRenderGeneration) return;
    }
  }
  async function renderMermaid() {
    if (!isNormalMermaidOwner()) return;
    disconnectMermaidLazyObserver();
    const mermaid = hostWindow.mermaid;
    if (!mermaid) return;
    const allNodes = Array.from(document.querySelectorAll("pre.mm-mermaid"));
    await renderMermaidNodes(allNodes, mermaid);
  }
  function scheduleCachedMermaidResume(hasMermaid) {
    const identity = documentIdentity;
    if (!isNormalMermaidOwner(identity)) return;
    if (hasMermaid === false) {
      return;
    }
    const cacheKey = currentDocumentCacheKey;
    window.clearTimeout(mermaidCacheResumeTimer);
    mermaidCacheResumeTimer = window.setTimeout(() => {
      if (!isNormalMermaidOwner(identity)) return;
      mermaidCacheResumeTimer = void 0;
      if (cacheKey !== currentDocumentCacheKey) {
        return;
      }
      disconnectMermaidLazyObserver();
      const mermaid = hostWindow.mermaid;
      if (!mermaid) {
        postPerfMark("mm-mermaid-cache-resume-skipped", { reason: "no-mermaid-api" });
        return;
      }
      const missingNodes = Array.from(document.querySelectorAll("pre.mm-mermaid:not(.is-rendered)"));
      if (missingNodes.length === 0) {
        postPerfMark("mm-mermaid-cache-resume-skipped", { reason: "all-rendered" });
        return;
      }
      void renderMermaidNodes(missingNodes, mermaid, "mm-mermaid-cache-resume");
    }, 0);
  }
  function scheduleProgressiveDeferredEnhancements(message) {
    const renderId = message.renderId;
    const run = () => {
      if (renderId !== void 0 && currentDocumentRenderId !== null && renderId !== currentDocumentRenderId) {
        postPerfMark("mm-progressive-enhancements-stale", {
          renderId,
          currentRenderId: currentDocumentRenderId
        });
        return;
      }
      postPerfMark("mm-progressive-enhancements-start", {
        renderId: renderId ?? null
      });
      renderMath2();
      scheduleCachedMermaidResume(message.hasMermaid);
      postPerfMark("mm-progressive-enhancements-end", {
        renderId: renderId ?? null
      });
    };
    const requestIdle = window.requestIdleCallback;
    if (requestIdle) {
      requestIdle(run, { timeout: 4e3 });
      return;
    }
    window.setTimeout(run, 800);
  }
  function getViewportHeightForMermaid() {
    const root = document.scrollingElement ?? document.documentElement;
    return root.clientHeight || window.innerHeight || 0;
  }
  function disconnectMermaidLazyObserver() {
    mermaidLazyObserver?.disconnect();
    mermaidLazyObserver = null;
  }
  function installLazyMermaidObserver(nodes, generation, mermaid, identity = documentIdentity) {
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
        const node = entry.target;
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
  function enqueueLazyMermaidRender(node, generation, mermaid, identity = documentIdentity) {
    if (!isNormalMermaidOwner(identity)) return;
    if (generation !== mermaidRenderGeneration) return;
    const marker = String(generation);
    if (node.dataset.mmMermaidRenderQueued === marker) return;
    node.dataset.mmMermaidRenderQueued = marker;
    mermaidLazyRenderQueue = mermaidLazyRenderQueue.catch(() => void 0).then(async () => {
      if (!isNormalMermaidOwner(identity)) return;
      if (generation !== mermaidRenderGeneration) return;
      postPerfMark("mm-mermaid-lazy-render-start");
      await trackMermaidRenderCall(node, generation, mermaid);
      if (generation === mermaidRenderGeneration) {
        postPerfMark("mm-mermaid-lazy-render-end");
      }
    });
  }
  function renderCodeBlocks(root = document) {
    const hljs = hostWindow.hljs;
    if (!hljs) return;
    const nodes = Array.from(root.querySelectorAll("code[data-mm-code], code[data-mm-mermaid]"));
    for (const node of nodes) {
      if (node.dataset["mmHighlighted"] === "true") {
        continue;
      }
      const langClass = Array.from(node.classList).find((c) => c.startsWith("language-"));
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
      try {
        hljs.highlightElement(node);
      } catch {
      }
      node.dataset["mmHighlighted"] = "true";
    }
  }
  function deferPostReadyEnhancements(work) {
    postLayoutReadyWorkQueue.push({ generation: layoutReadyGeneration, work });
  }
  var warmupAllowed = false;
  var warmupRunning = false;
  var warmupWaiters = [];
  var progressiveAppendFinalPromise = Promise.resolve();
  var resolveProgressiveAppendFinal = null;
  var activeFullRenderBarrier = null;
  var WARMUP_BLOCKS_PER_SLICE = 60;
  function setProgressiveAppendPending(pending) {
    resolveProgressiveAppendFinal?.();
    resolveProgressiveAppendFinal = null;
    if (!pending) {
      progressiveAppendFinalPromise = Promise.resolve();
      return;
    }
    progressiveAppendFinalPromise = new Promise((resolve) => {
      resolveProgressiveAppendFinal = resolve;
    });
  }
  function completeProgressiveAppend() {
    resolveProgressiveAppendFinal?.();
    resolveProgressiveAppendFinal = null;
    progressiveAppendFinalPromise = Promise.resolve();
  }
  function waitForProgressiveAppendFinal() {
    return progressiveAppendFinalPromise;
  }
  function settleDocumentWarmupWaiters(reason) {
    const waiters = warmupWaiters;
    warmupWaiters = [];
    for (const waiter of waiters) {
      if (reason === void 0) waiter.resolve();
      else waiter.reject(reason);
    }
  }
  function waitForDocumentWarmup() {
    warmupAllowed = true;
    if (document.querySelector("body > main.mm-document > *:not(.mm-warmed)") === null) {
      return Promise.resolve();
    }
    const completion = new Promise((resolve, reject) => {
      warmupWaiters.push({ resolve, reject });
    });
    ensureDocumentWarmup();
    return completion;
  }
  function ensureDocumentWarmup() {
    if (!warmupAllowed || warmupRunning) return;
    warmupRunning = true;
    window.requestAnimationFrame(warmupSlice);
  }
  function allowDocumentWarmup() {
    warmupAllowed = true;
    ensureDocumentWarmup();
  }
  var pendingWarmupArm = null;
  function armDocumentWarmupAfterFirstPaint(renderId) {
    pendingWarmupArm = { generation: initialRenderPipelineGeneration, renderId };
  }
  function consumePendingWarmupArm(renderId) {
    const pending = pendingWarmupArm;
    if (pending === null || pending.generation !== initialRenderPipelineGeneration || pending.renderId !== renderId) {
      return;
    }
    pendingWarmupArm = null;
    allowDocumentWarmup();
  }
  function warmupSlice() {
    let scheduleNext = false;
    try {
      if (!warmupAllowed) return;
      const unwarmed = document.querySelectorAll(
        "body > main.mm-document > *:not(.mm-warmed)"
      );
      if (unwarmed.length === 0) return;
      const topIndex = findTopVisibleBlockIndex();
      const anchorEl = topIndex === null ? null : getLiveDocumentBlockElementIndex().elementsByBlockIndex.get(topIndex) ?? null;
      const beforeTop = anchorEl !== null ? anchorEl.getBoundingClientRect().top : 0;
      const count = Math.min(WARMUP_BLOCKS_PER_SLICE, unwarmed.length);
      for (let i = 0; i < count; i++) {
        unwarmed[i].classList.add("mm-warmed");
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
      if (scheduleNext) {
        window.requestAnimationFrame(warmupSlice);
      } else {
        warmupRunning = false;
        settleDocumentWarmupWaiters();
        reconcileMinimapWithDocumentHeight();
      }
    }
  }
  function assertFullRenderIdentity(identity) {
    if (documentIdentity !== identity || mermaidLifecycleState.owner !== "barrier" || mermaidLifecycleState.identity !== identity) {
      throw new Error("full render document changed before completion");
    }
  }
  function acquireMermaidBarrierOwner(identity) {
    mermaidLifecycleState = { owner: "barrier", identity };
    disconnectMermaidLazyObserver();
    ++mermaidRenderGeneration;
    if (mermaidCacheResumeTimer !== void 0) {
      window.clearTimeout(mermaidCacheResumeTimer);
      mermaidCacheResumeTimer = void 0;
    }
    if (themeMermaidRefreshTimer !== void 0) {
      window.clearTimeout(themeMermaidRefreshTimer);
      themeMermaidRefreshTimer = void 0;
    }
    ++themeMermaidRefreshGeneration;
  }
  async function settleMermaidBarrierWork(identity) {
    await mermaidLazyRenderQueue.catch(() => void 0);
    await drainActiveMermaidRenderCalls();
    assertFullRenderIdentity(identity);
  }
  function classifyMermaidSweepSurfaces(nodes) {
    return partitionMermaidNodesBySurface(nodes, {
      liveRoot: resolveLiveDocumentRoot(document),
      followerRoot: minimapContent
    });
  }
  async function recoverMermaidBarrierFailure(identity) {
    await mermaidLazyRenderQueue.catch(() => void 0);
    await drainActiveMermaidRenderCalls();
    if (documentIdentity !== identity || mermaidLifecycleState.owner !== "barrier" || mermaidLifecycleState.identity !== identity) {
      return;
    }
    mermaidLifecycleState = { owner: "normal", identity };
    const mermaid = hostWindow.mermaid;
    if (!mermaid) return;
    const pendingNodes = Array.from(
      document.querySelectorAll("pre.mm-mermaid:not(.is-rendered)")
    );
    const surfaces = classifyMermaidSweepSurfaces(pendingNodes);
    postPerfMark("mm-mermaid-recovery-sweep", {
      swept: pendingNodes.length,
      deciding: surfaces.deciding.length,
      follower: surfaces.follower,
      unscoped: surfaces.unscoped
    });
    installLazyMermaidObserver(pendingNodes, mermaidRenderGeneration, mermaid, identity);
  }
  function postMermaidBarrierSweepMark(surfaces, swept, errors, followerErrors) {
    postPerfMark("mm-mermaid-barrier-sweep", {
      swept,
      deciding: surfaces.deciding.length,
      follower: surfaces.follower,
      unscoped: surfaces.unscoped,
      errors,
      followerErrors
    });
  }
  async function driveFullRenderBarrier(identity) {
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
      const exportMathController = renderMath2();
      await exportMathController.allMathRendered;
      assertFullRenderIdentity(identity);
    }
    const mermaidGeneration = mermaidRenderGeneration;
    const pendingMermaidNodes = Array.from(
      document.querySelectorAll("pre.mm-mermaid:not(.is-rendered)")
    );
    const barrierSurfaces = classifyMermaidSweepSurfaces(pendingMermaidNodes);
    const decidingPendingNodes = new Set(barrierSurfaces.deciding);
    const mermaid = hostWindow.mermaid;
    if (!mermaid) {
      const mermaidErrorCount2 = pendingMermaidNodes.length;
      postMermaidBarrierSweepMark(
        barrierSurfaces,
        pendingMermaidNodes.length,
        mermaidErrorCount2,
        barrierSurfaces.follower
      );
      mermaidLifecycleState = { owner: "terminal", identity, mermaidErrorCount: mermaidErrorCount2 };
      return mermaidErrorCount2;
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
  async function handlePrepareForExport(message) {
    if (typeof message.requestId !== "string" || message.requestId.length === 0) {
      return;
    }
    const identity = documentIdentity;
    if (mermaidLifecycleState.owner === "terminal" && mermaidLifecycleState.identity === identity) {
      postHostMessage({
        type: "full-render-complete",
        requestId: message.requestId,
        mermaidErrorCount: mermaidLifecycleState.mermaidErrorCount
      });
      return;
    }
    if (!activeFullRenderBarrier || activeFullRenderBarrier.identity !== identity || mermaidLifecycleState.owner !== "barrier") {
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
        mermaidErrorCount
      });
    } catch (reason) {
      await recoverMermaidBarrierFailure(barrier.identity);
      postHostMessage({
        type: "full-render-failed",
        requestId: message.requestId,
        reason: reason instanceof Error ? reason.message : String(reason)
      });
    } finally {
      barrier.requestIds.delete(message.requestId);
      if (activeFullRenderBarrier === barrier) {
        activeFullRenderBarrier = null;
      }
    }
  }
  var FULL_RENDER_CANCELLED_REASON = "export cancelled";
  function createFullRenderBarrier(identity) {
    let cancel;
    const cancelled = new Promise((_resolve, reject) => {
      cancel = reject;
    });
    return {
      identity,
      promise: Promise.race([driveFullRenderBarrier(identity), cancelled]),
      requestIds: /* @__PURE__ */ new Set(),
      cancel
    };
  }
  function cancelFullRenderBarrier(message) {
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
  var HTML_SNAPSHOT_DOCTYPE = "<!DOCTYPE html>\n";
  var HTML_SNAPSHOT_CHROME_SELECTORS = [
    ".mm-minimap",
    ".mm-width-handle",
    "#mm-drop-overlay",
    ".mm-drop-overlay",
    ".mm-find-bar",
    ".mm-mode-reveal-shield",
    ".mm-document-reveal-shield"
  ];
  var HTML_SNAPSHOT_CHROME_CLASSES = [
    "mm-has-minimap",
    "mm-minimap-visible",
    "mm-width-resizer-always",
    "mm-saving",
    "mm-find-bar-open"
  ];
  var HTML_SNAPSHOT_ACTIVE_SELECTOR = "script, iframe, object, embed, meta[http-equiv='refresh' i]";
  var HTML_SNAPSHOT_CSS_URL = /url\(\s*(?:(["'])(.*?)\1|([^"')]*))\s*\)/giu;
  var HTML_SNAPSHOT_FONT_FACE = /@font-face\s*\{([\s\S]*?)\}/giu;
  var HtmlSnapshotError = class extends Error {
    constructor(discriminator, detail) {
      super(`${discriminator}: ${detail}`);
      this.discriminator = discriminator;
      this.name = "HtmlSnapshotError";
    }
  };
  function htmlSnapshotError(discriminator, detail) {
    return new HtmlSnapshotError(discriminator, detail);
  }
  function describeHtmlSnapshotFailure(reason) {
    if (reason instanceof HtmlSnapshotError) {
      return reason.message;
    }
    if (reason instanceof Error && reason.message.trim().length > 0) {
      return `HTMLX-CLEANUP-CONTRACT: ${reason.message}`;
    }
    const detail = String(reason).trim();
    return `HTMLX-CLEANUP-CONTRACT: ${detail || "rendered HTML capture failed"}`;
  }
  function copySnapshotFontPreference(liveRoot, cloneRoot) {
    const fontFamily = liveRoot.getAttribute("data-mm-font-family");
    if (fontFamily === "serif" || fontFamily === "sans" || fontFamily === "mono") {
      cloneRoot.style.setProperty(
        "--mm-document-font-family",
        `var(--mm-document-font-family-${fontFamily})`
      );
    }
  }
  function removeSnapshotChrome(cloneRoot) {
    for (const selector of HTML_SNAPSHOT_CHROME_SELECTORS) {
      cloneRoot.querySelectorAll(selector).forEach((node) => node.remove());
    }
    cloneRoot.querySelectorAll(HTML_SNAPSHOT_ACTIVE_SELECTOR).forEach((node) => node.remove());
    for (const element of [cloneRoot, ...Array.from(cloneRoot.querySelectorAll("*"))]) {
      for (const attribute of Array.from(element.attributes)) {
        const name = attribute.name.toLowerCase();
        if (name.startsWith("on") || name.startsWith("data-mm-") || name === "contenteditable" || name === "data-task-line" || name === "data-task-key" || name === "data-tex") {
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
      cloneRoot.querySelectorAll(`.${className}`).forEach((element) => element.classList.remove(className));
    }
    cloneRoot.querySelectorAll("input.mm-task-checkbox").forEach((checkbox) => {
      checkbox.disabled = true;
    });
  }
  function isValidSnapshotDataUri(value) {
    const trimmed = value.trim();
    if (!trimmed.toLowerCase().startsWith("data:") || /[\r\n]/u.test(trimmed)) {
      return false;
    }
    const comma = trimmed.indexOf(",", 5);
    return comma >= 5 && comma < trimmed.length - 1;
  }
  function requireSnapshotResourceUrl(value, label) {
    const trimmed = value?.trim() ?? "";
    if (trimmed.startsWith("#")) {
      return;
    }
    if (!isValidSnapshotDataUri(trimmed)) {
      throw htmlSnapshotError(
        "HTMLX-RESOURCE-NOT-DATA-URI",
        `${label} must be a non-empty data URI or fragment`
      );
    }
  }
  function collectSnapshotSrcsetUrls(value) {
    const urls = [];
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
  function validateSnapshotCssResources(css, label) {
    if (/@import\b/iu.test(css)) {
      throw htmlSnapshotError(
        "HTMLX-RESOURCE-NOT-DATA-URI",
        `${label} contains an external CSS import`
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
          `${label} @font-face src must contain only data URI URLs`
        );
      }
    }
  }
  function validateSnapshotResources(cloneRoot) {
    cloneRoot.querySelectorAll("img").forEach((image, index) => {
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
    cloneRoot.querySelectorAll("source[srcset]").forEach((source, index) => {
      const candidates = collectSnapshotSrcsetUrls(source.getAttribute("srcset") ?? "");
      if (candidates.length === 0) {
        requireSnapshotResourceUrl("", `source[${index}].srcset`);
      }
      candidates.forEach((url, candidate) => {
        requireSnapshotResourceUrl(url, `source[${index}].srcset[${candidate}]`);
      });
    });
    cloneRoot.querySelectorAll("input[type='image']").forEach((input, index) => {
      requireSnapshotResourceUrl(input.getAttribute("src"), `input[type=image][${index}].src`);
    });
    cloneRoot.querySelectorAll("svg image").forEach((image, index) => {
      requireSnapshotResourceUrl(
        image.getAttribute("href") ?? image.getAttribute("xlink:href"),
        `svg image[${index}].href`
      );
    });
    cloneRoot.querySelectorAll("style").forEach((style, index) => {
      validateSnapshotCssResources(style.textContent ?? "", `style[${index}]`);
    });
    cloneRoot.querySelectorAll("[style]").forEach((element, index) => {
      validateSnapshotCssResources(element.getAttribute("style") ?? "", `inline style[${index}]`);
    });
  }
  function assertSnapshotCleanup(cloneRoot) {
    const forbidden = [
      HTML_SNAPSHOT_ACTIVE_SELECTOR,
      ...HTML_SNAPSHOT_CHROME_SELECTORS,
      "[contenteditable]",
      ".mm-editable-cell",
      "[data-task-line]",
      "[data-task-key]",
      "[onabort], [onblur], [onchange], [onclick], [onerror], [onfocus], [oninput], [onload], [onmouseover], [onsubmit]"
    ].join(", ");
    if (cloneRoot.matches(forbidden) || cloneRoot.querySelector(forbidden) !== null) {
      throw htmlSnapshotError("HTMLX-CLEANUP-CONTRACT", "active, chrome, or edit hooks remain");
    }
    const attributes = [cloneRoot, ...Array.from(cloneRoot.querySelectorAll("*"))].flatMap((element) => Array.from(element.attributes));
    if (attributes.some((attribute) => attribute.name.toLowerCase().startsWith("data-mm-"))) {
      throw htmlSnapshotError("HTMLX-CLEANUP-CONTRACT", "data-mm hook remains");
    }
    if (attributes.some((attribute) => attribute.value.trimStart().toLowerCase().startsWith("javascript:"))) {
      throw htmlSnapshotError("HTMLX-CLEANUP-CONTRACT", "javascript URL remains");
    }
  }
  function enableStandaloneScrollbar(cloneRoot) {
    const head = cloneRoot.querySelector("head");
    if (!head) {
      return;
    }
    const style = cloneRoot.ownerDocument.createElement("style");
    style.textContent = "html{overflow-y:auto!important;scrollbar-width:auto!important}html::-webkit-scrollbar{display:block!important;width:14px;height:14px}html::-webkit-scrollbar-thumb{background:rgba(128,128,128,.45);border-radius:7px}html::-webkit-scrollbar-track{background:transparent}";
    head.appendChild(style);
  }
  function captureRenderedHtmlSnapshot(source) {
    const liveRoot = source.documentElement;
    if (!liveRoot) {
      throw htmlSnapshotError("HTMLX-CLEANUP-CONTRACT", "document element is unavailable");
    }
    let cloneRoot;
    try {
      cloneRoot = liveRoot.cloneNode(true);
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
    let serialized;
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
  function handleCaptureRenderedHtml(message) {
    if (typeof message.requestId !== "string" || message.requestId.trim().length === 0) {
      return;
    }
    if (!viewerChromeEnabled) {
      postHostMessage({
        type: "rendered-html-failed",
        requestId: message.requestId,
        reason: "HTMLX-NOT-READ-MODE: rendered HTML capture requires ViewerHost read mode"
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
        reason: describeHtmlSnapshotFailure(reason)
      });
    }
  }
  function postPostReadyEnhancementsComplete(renderId, hasMermaid, hasHljs, armWarmup = true) {
    postReadyEnhancementsCompleted = true;
    if (armWarmup) {
      allowDocumentWarmup();
    }
    const message = {
      type: "post-ready-enhancements-complete",
      hasMermaid: hasMermaid === true,
      hasHljs: hasHljs === true
    };
    if (renderId !== void 0) {
      message.renderId = renderId;
    }
    postHostMessage(message);
  }
  function hasMermaidNodes() {
    return document.querySelector("pre.mm-mermaid") !== null;
  }
  function scheduleThemeMermaidRefresh(theme) {
    const identity = documentIdentity;
    if (!isNormalMermaidOwner(identity)) return;
    const generation = ++themeMermaidRefreshGeneration;
    ++mermaidRenderGeneration;
    if (themeMermaidRefreshTimer !== void 0) {
      window.clearTimeout(themeMermaidRefreshTimer);
      themeMermaidRefreshTimer = void 0;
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
      themeMermaidRefreshTimer = void 0;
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
  function appendProgressiveDocumentHtml(message) {
    if (message.renderId !== void 0 && currentDocumentRenderId !== null && message.renderId !== currentDocumentRenderId) {
      postPerfMark("mm-progressive-append-stale", {
        renderId: message.renderId,
        currentRenderId: currentDocumentRenderId
      });
      return;
    }
    const isFinal = message.isFinal !== false;
    const main = document.querySelector("main.mm-document");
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
  function postThemeAppliedAfterPaint(theme, requestId) {
    if (requestId === void 0 || !Number.isFinite(requestId) || requestId <= 0) {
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
  function handleThemeChange(theme, requestId) {
    postPerfMark("mm-theme-change-start", { theme });
    applyTheme(theme);
    initMermaidWithTheme(theme);
    postPerfMark("mm-theme-change-applied", { theme });
    postThemeAppliedAfterPaint(theme, requestId);
    scheduleThemeMermaidRefresh(theme);
  }
  function getScrollState() {
    const root = document.scrollingElement ?? document.documentElement;
    return {
      scrollTop: root.scrollTop,
      scrollHeight: root.scrollHeight,
      clientHeight: root.clientHeight
    };
  }
  function invalidateTopVisibleBlockIndexCache() {
    liveDocumentBlockElements = [];
    liveDocumentBlockElementIndex = createBlockElementIndex([]);
    liveDocumentBlockElementsStale = true;
    ensureDocumentWarmup();
  }
  function refreshTopVisibleBlockIndexCache() {
    liveDocumentBlockElements = collectLiveDocumentBlockElements(document);
    liveDocumentBlockElementIndex = createBlockElementIndex(liveDocumentBlockElements);
    liveDocumentBlockElementsStale = false;
  }
  function getLiveDocumentBlockElements() {
    if (liveDocumentBlockElementsStale) {
      refreshTopVisibleBlockIndexCache();
    }
    return liveDocumentBlockElements;
  }
  function getLiveDocumentBlockElementIndex() {
    if (liveDocumentBlockElementsStale) {
      refreshTopVisibleBlockIndexCache();
    }
    return liveDocumentBlockElementIndex;
  }
  function findTopVisibleBlockIndex() {
    const root = document.scrollingElement ?? document.documentElement;
    return findTopVisibleBlockIndexFromBlocks(getLiveDocumentBlockElements(), root.scrollTop);
  }
  function findBottomVisibleBlockIndex() {
    const root = document.scrollingElement ?? document.documentElement;
    return findTopVisibleBlockIndexFromBlocks(
      getLiveDocumentBlockElements(),
      root.scrollTop + root.clientHeight
    );
  }
  function postScrollMessage(renderId, scrollTop, scrollHeight, clientHeight, topBlockIndex) {
    const stampedRenderId = renderId ?? 0;
    if (!Number.isFinite(stampedRenderId)) {
      return;
    }
    postHostMessage({ type: "scroll", scrollTop, scrollHeight, clientHeight, topBlockIndex, renderId: stampedRenderId });
  }
  function postScroll(renderId = currentDocumentRenderId, suppressed = false) {
    if (suppressed) {
      minimapDragSuppressedScrollFrames++;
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
    postScrollMessage(renderId, layoutState.scrollTop, layoutState.scrollHeight, layoutState.clientHeight, layoutState.topBlockIndex);
    if (minimapDragFinalFlushPending) {
      minimapDragFinalFlushPending = false;
      emitMinimapDragSuppressPerfMark("mm-minimap-drag-suppress-end", {
        suppressedScrollFrames: minimapDragSuppressedScrollFrames,
        intermediateHeavyUpdates: 0,
        finalHeavyUpdates: 1,
        finalScrollTop: layoutState.scrollTop
      });
    }
    return layoutState;
  }
  function refreshSourceLineAnchors() {
    sourceLineAnchors = readSourceLineAnchors(document);
  }
  function scrollToSourceLine(sourceLine) {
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
    window.scrollTo({
      left: 0,
      top: Math.max(0, scrollTop - getViewportAnchorY()),
      behavior: "instant"
    });
  }
  function invalidateSourceLineAnchors() {
    sourceLineAnchors = [];
    if (pendingSourceLineTarget !== null) {
      const target = pendingSourceLineTarget;
      window.requestAnimationFrame(() => {
        if (pendingSourceLineTarget === target) {
          scrollToSourceLine(target);
        }
      });
    }
  }
  function suppressPreviewSourceLinePost() {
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
  function queuePreviewSourceLinePost() {
    if (isMinimapPanningDrag() || suppressPreviewSourceLineEmit || !documentScrollEnabled || previewSourceLineFrameRequested) {
      return;
    }
    previewSourceLineFrameRequested = true;
    window.requestAnimationFrame(() => {
      previewSourceLineFrameRequested = false;
      if (isMinimapPanningDrag() || suppressPreviewSourceLineEmit || !documentScrollEnabled) {
        return;
      }
      pendingSourceLineTarget = null;
      if (sourceLineAnchors.length === 0) {
        refreshSourceLineAnchors();
      }
      const sourceLine = findSourceLineAtDocumentY(
        sourceLineAnchors,
        window.scrollY + getViewportAnchorY()
      );
      if (sourceLine === null || sourceLine === lastPostedPreviewSourceLine) {
        return;
      }
      lastPostedPreviewSourceLine = sourceLine;
      postHostMessage({ type: "preview-source-line", sourceLine });
    });
  }
  function getViewportAnchorY() {
    const viewportHeight = Math.max(0, window.innerHeight);
    if (viewportHeight <= 0) {
      return 24;
    }
    if (viewportHeight <= 48) {
      return viewportHeight * 0.5;
    }
    return Math.max(24, Math.min(viewportHeight * 0.38, viewportHeight - 24));
  }
  function topBlockOffsetForIndex(index, scrollTop) {
    if (index === null) {
      return null;
    }
    const el = getLiveDocumentBlockElementIndex().elementsByBlockIndex.get(index);
    return el ? Math.round(blockDocumentTop(el) - scrollTop) : null;
  }
  function postLayoutReady(renderId) {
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
      rebuildPendingCachedActiveHeadingObserver();
      postPerfMark("mm-layout-ready");
      flushPostLayoutReadyWork();
    } catch (error) {
      postPerfMark("mm-layout-ready-post-error", {
        message: error instanceof Error ? error.message : String(error)
      });
      throw error;
    }
  }
  function postCachedLayoutReady(renderId) {
    const capturedRenderId = renderId ?? 0;
    const cachedLayoutState = restoredCachedLayoutState;
    restoredCachedLayoutState = null;
    let layoutState;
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
    postPerfMark("mm-restore-layout-ready-pre-post", {
      renderId: capturedRenderId,
      cachedState: cachedLayoutState !== null,
      t: perfMarkTime()
    });
    postHostMessage({
      type: "layout-ready",
      scrollTop: layoutState.scrollTop,
      scrollHeight: layoutState.scrollHeight,
      clientHeight: layoutState.clientHeight,
      cached: true,
      renderId: capturedRenderId
    });
    rebuildPendingCachedActiveHeadingObserver();
    postPerfMark("mm-layout-ready", { cached: true });
    flushPostLayoutReadyWork();
    if (cachedLayoutState !== null) {
      queueCachedGeometryRefresh(cachedLayoutState.topBlockIndex, renderId);
    }
  }
  function queueCachedGeometryRefresh(_previousTopBlockIndex, renderId) {
    const cacheKey = currentDocumentCacheKey;
    window.clearTimeout(cachedGeometryRefreshTimer);
    cachedGeometryRefreshTimer = window.setTimeout(() => {
      cachedGeometryRefreshTimer = void 0;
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
  function flushPostLayoutReadyWork() {
    if (postLayoutReadyWorkQueue.length === 0) {
      return;
    }
    const flushGeneration = layoutReadyGeneration;
    const workItems = postLayoutReadyWorkQueue.filter((item) => item.generation === flushGeneration);
    postLayoutReadyWorkQueue = postLayoutReadyWorkQueue.filter((item) => item.generation !== flushGeneration);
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
  function restoreCachedScrollPosition() {
    const layoutState = restoredCachedLayoutState ?? lastKnownLayoutState;
    if (layoutState.topBlockIndex !== null) {
      const target = getLiveDocumentBlockElementIndex().elementsByBlockIndex.get(layoutState.topBlockIndex) ?? document.querySelector(liveBlockSelectorForIndex(layoutState.topBlockIndex));
      if (target && target.isConnected) {
        target.scrollIntoView({ block: "start", behavior: "instant" });
        const offset = layoutState.topBlockOffsetPx ?? 0;
        window.scrollTo({ left: 0, top: blockDocumentTop(target) - offset, behavior: "instant" });
        return;
      }
    }
    window.scrollTo({
      left: 0,
      top: layoutState.scrollTop,
      behavior: "instant"
    });
  }
  function scheduleLayoutReady(skipFrameWait, renderId) {
    const generation = ++layoutReadyGeneration;
    const scheduledRenderId = renderId;
    let completed = false;
    let posted = false;
    let frameFallbackTimer;
    if (layoutReadyTimer !== void 0) {
      window.clearTimeout(layoutReadyTimer);
    }
    const post = (path) => {
      if (posted || generation !== layoutReadyGeneration) {
        return;
      }
      posted = true;
      if (frameFallbackTimer !== void 0) {
        window.clearTimeout(frameFallbackTimer);
        frameFallbackTimer = void 0;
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
      if (layoutReadyTimer !== void 0) {
        window.clearTimeout(layoutReadyTimer);
        layoutReadyTimer = void 0;
      }
      if (skipFrameWait) {
        postPerfMark("mm-layout-ready-frame-wait-skipped");
        post("skip-frame-wait");
        return;
      }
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
  function readRootPixelVariable(name, fallback) {
    const raw = getComputedStyle(document.documentElement).getPropertyValue(name);
    const parsed = Number.parseFloat(raw);
    return Number.isFinite(parsed) && parsed > 0 ? parsed : fallback;
  }
  function readPixelValue(value) {
    const parsed = Number.parseFloat(value ?? "");
    return Number.isFinite(parsed) && parsed > 0 ? parsed : 0;
  }
  function readDocumentMaxWidthDeclaration() {
    return resolveLiveDocumentRoot(document)?.style.getPropertyValue("--mm-document-max-width") ?? "";
  }
  function writeDocumentMaxWidthDeclaration(maxWidthPx) {
    resolveLiveDocumentRoot(document)?.style.setProperty("--mm-document-max-width", `${maxWidthPx}px`);
  }
  function ensureWidthHandle() {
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
  function updateWidthHandlePosition() {
    ensureWidthHandle();
    if (!widthHandleRoot) {
      return;
    }
    widthHandleRoot.hidden = !hasReceivedHostPreferences || !viewerChromeEnabled || !hasInitialLayoutSettled;
    if (widthHandleRoot.hidden) {
      return;
    }
    const documentElement = document.querySelector(".mm-document");
    if (!documentElement) {
      widthHandleRoot.hidden = true;
      return;
    }
    const hitArea = readRootPixelVariable("--mm-width-handle-hit-area", 24);
    const minimapReservedWidth = getCurrentMinimapReservedWidth();
    const documentRect = documentElement.getBoundingClientRect();
    const documentStyle = getComputedStyle(documentElement);
    const documentPaddingRight = Number.parseFloat(documentStyle.paddingRight) || 0;
    const clampedLeft = calculateWidthHandleLeft({
      documentRight: documentRect.right,
      documentPaddingRight,
      hitArea,
      minimapReservedWidth,
      viewportWidth: window.innerWidth
    });
    widthHandleRoot.style.left = `${Math.round(clampedLeft)}px`;
  }
  function updateWidthHandlePositionFromCssModel(minimapVisible) {
    ensureWidthHandle();
    if (!widthHandleRoot) {
      return;
    }
    widthHandleRoot.hidden = !hasReceivedHostPreferences || !viewerChromeEnabled || !hasInitialLayoutSettled;
    if (widthHandleRoot.hidden) {
      return;
    }
    const documentElement = document.querySelector(".mm-document");
    if (!documentElement) {
      widthHandleRoot.hidden = true;
      return;
    }
    const hitArea = readRootPixelVariable("--mm-width-handle-hit-area", 24);
    const basePadding = readRootPixelVariable("--mm-document-base-padding-x", 72);
    const minimapReservedWidth = minimapVisible ? readConfiguredMinimapReservedWidth() : 0;
    const inlineMaxWidth = Number.parseFloat(readDocumentMaxWidthDeclaration());
    const documentMaxWidth = Number.isFinite(inlineMaxWidth) && inlineMaxWidth > 0 ? inlineMaxWidth : lastAppliedReadingPreferences?.maxWidth ?? readRootPixelVariable("--mm-document-max-width", 820);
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
      viewportWidth: window.innerWidth
    });
    widthHandleRoot.style.left = `${Math.round(clampedLeft)}px`;
  }
  function readDocumentMaxWidthFromCssModel() {
    const inlineMaxWidth = Number.parseFloat(readDocumentMaxWidthDeclaration());
    return Number.isFinite(inlineMaxWidth) && inlineMaxWidth > 0 ? inlineMaxWidth : lastAppliedReadingPreferences?.maxWidth ?? readRootPixelVariable("--mm-document-max-width", 820);
  }
  function calculateDocumentContentWidthFromCssModel(minimapVisible) {
    const basePadding = readRootPixelVariable("--mm-document-base-padding-x", 72);
    const minimapReservedWidth = minimapVisible ? readConfiguredMinimapReservedWidth() : 0;
    const borderBoxWidth = Math.min(
      Math.max(0, window.innerWidth),
      Math.max(0, readDocumentMaxWidthFromCssModel() + minimapReservedWidth)
    );
    return Math.max(1, borderBoxWidth - basePadding * 2 - minimapReservedWidth);
  }
  function isPolicyHeavyMinimapDocument() {
    return isPolicyHeavyMinimapHeight(minimapDocumentHeight);
  }
  function updateWidthHandlePositionForCurrentLayout() {
    if (isPolicyHeavyMinimapDocument()) {
      updateWidthHandlePositionFromCssModel(minimapRoot ? !minimapRoot.hidden : false);
      return;
    }
    updateWidthHandlePosition();
  }
  function captureWidthHandleDragGeometry() {
    if (!widthHandleRoot) {
      widthHandleDragStartLeft = 0;
      widthHandleDragHitArea = 24;
      widthHandleDragMinimapReservedWidth = 0;
      return;
    }
    const inlineLeft = Number.parseFloat(widthHandleRoot.style.left);
    widthHandleDragStartLeft = Number.isFinite(inlineLeft) ? inlineLeft : widthHandleRoot.getBoundingClientRect().left;
    widthHandleDragHitArea = readRootPixelVariable("--mm-width-handle-hit-area", 24);
    widthHandleDragMinimapReservedWidth = getCurrentMinimapReservedWidth();
  }
  function updateWidthHandleDragPreviewPosition(previewMaxWidth) {
    if (!widthHandleRoot) {
      return;
    }
    const widthDelta = previewMaxWidth - widthHandleStartMaxWidth;
    const targetLeft = clampWidthHandleLeft({
      candidateLeft: widthHandleDragStartLeft + widthDelta / 2,
      hitArea: widthHandleDragHitArea,
      minimapReservedWidth: widthHandleDragMinimapReservedWidth,
      viewportWidth: window.innerWidth
    });
    widthHandleRoot.style.transform = `translateX(${Math.round(targetLeft - widthHandleDragStartLeft)}px)`;
  }
  function postWidthDragMove() {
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
  function resetWidthDragPerf(startMaxWidth) {
    widthDragPerfStartTime = typeof performance !== "undefined" ? performance.now() : void 0;
    widthDragPerfMoveEvents = 0;
    widthDragPerfMovePosts = 0;
    widthDragPerfApplyFrames = 0;
    widthDragPerfMaxApplyMs = 0;
    widthDragPerfStartMaxWidth = startMaxWidth;
    widthDragPerfLastMaxWidth = startMaxWidth;
  }
  function completeWidthDragPerf(reason, deltaX) {
    const now = typeof performance !== "undefined" ? performance.now() : void 0;
    const durationMs = widthDragPerfStartTime !== void 0 && now !== void 0 ? Math.max(0, now - widthDragPerfStartTime) : 0;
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
      minimapMode
    });
    widthDragPerfStartTime = void 0;
  }
  function handleWidthHandlePointerDown(event) {
    if (event.button !== 0 || !widthHandleRoot) {
      return;
    }
    widthHandleDragging = true;
    widthHandleStartClientX = event.clientX;
    pendingWidthDragDeltaX = 0;
    const inlineMaxWidth = parseFloat(readDocumentMaxWidthDeclaration());
    widthHandleStartMaxWidth = Number.isFinite(inlineMaxWidth) && inlineMaxWidth > 0 ? inlineMaxWidth : lastAppliedReadingPreferences?.maxWidth ?? 720;
    captureWidthHandleDragGeometry();
    resetWidthDragPerf(widthHandleStartMaxWidth);
    postPerfMark("mm-width-drag-start", {
      startMaxWidth: Number(widthHandleStartMaxWidth.toFixed(1)),
      minimapVisible: minimapRoot ? !minimapRoot.hidden : false,
      minimapMode
    });
    widthHandleRoot.classList.add(WIDTH_HANDLE_DRAGGING_CLASS);
    widthHandleRoot.setPointerCapture(event.pointerId);
    postHostMessage({ type: "width-drag", phase: "start", deltaX: 0 });
    event.preventDefault();
  }
  function handleWidthHandlePointerMove(event) {
    if (!widthHandleDragging) {
      return;
    }
    widthDragPerfMoveEvents++;
    pendingWidthDragDeltaX = event.clientX - widthHandleStartClientX;
    scheduleWidthDragApply();
    postWidthDragMove();
    event.preventDefault();
  }
  function scheduleWidthDragApply() {
    if (widthDragApplyFrameRequested) {
      return;
    }
    widthDragApplyFrameRequested = true;
    window.requestAnimationFrame(() => {
      widthDragApplyFrameRequested = false;
      if (!widthHandleDragging) {
        return;
      }
      const applyStart = typeof performance !== "undefined" ? performance.now() : void 0;
      const previewMaxWidth = Math.max(hostMinMaxWidth, widthHandleStartMaxWidth + 2 * pendingWidthDragDeltaX);
      widthDragPerfLastMaxWidth = previewMaxWidth;
      writeDocumentMaxWidthDeclaration(previewMaxWidth);
      updateWidthHandleDragPreviewPosition(previewMaxWidth);
      if (applyStart !== void 0 && typeof performance !== "undefined") {
        const duration = Math.max(0, performance.now() - applyStart);
        widthDragPerfMaxApplyMs = Math.max(widthDragPerfMaxApplyMs, duration);
      }
      widthDragPerfApplyFrames++;
    });
  }
  function handleWidthHandlePointerUp(event) {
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
    }
    if (lastAppliedReadingPreferences !== null) {
      const inlineMaxWidth = parseFloat(readDocumentMaxWidthDeclaration());
      if (Number.isFinite(inlineMaxWidth) && inlineMaxWidth > 0) {
        lastAppliedReadingPreferences = {
          ...lastAppliedReadingPreferences,
          maxWidth: inlineMaxWidth
        };
      }
    }
    updateWidthHandlePosition();
    queueMinimapViewportUpdate();
    completeWidthDragPerf("end", deltaX);
    postHostMessage({ type: "width-drag", phase: "end", deltaX });
    event.preventDefault();
  }
  function handleWidthHandlePointerCaptureLost() {
    cancelWidthHandleDrag();
  }
  function cancelWidthHandleDrag() {
    if (!widthHandleDragging) {
      return;
    }
    widthHandleDragging = false;
    widthHandleRoot?.classList.remove(WIDTH_HANDLE_DRAGGING_CLASS);
    if (widthHandleRoot) {
      widthHandleRoot.style.transform = "";
    }
    if (lastAppliedReadingPreferences !== null) {
      const inlineMaxWidth = parseFloat(readDocumentMaxWidthDeclaration());
      if (Number.isFinite(inlineMaxWidth) && inlineMaxWidth > 0) {
        lastAppliedReadingPreferences = {
          ...lastAppliedReadingPreferences,
          maxWidth: inlineMaxWidth
        };
      }
    }
    updateWidthHandlePosition();
    queueMinimapViewportUpdate();
    completeWidthDragPerf("cancel", pendingWidthDragDeltaX);
    postHostMessage({ type: "width-drag", phase: "end", deltaX: pendingWidthDragDeltaX });
  }
  function ensureMinimap() {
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
    window.addEventListener("pointerup", handleMinimapPointerUp, true);
    window.addEventListener("pointercancel", handleMinimapPointerUp, true);
  }
  var minimapDocumentHeight = 0;
  function clearMinimapCloneReadCache() {
    minimapCloneBlockElementIndex = createBlockElementIndex([]);
    minimapCloneDirectBlockElements = [];
    invalidateMinimapCloneMeasuredGeometry();
  }
  function rebuildMinimapCloneBlockElementIndex(root) {
    const blocks = Array.from(root.querySelectorAll("[data-mm-block-index]"));
    minimapCloneBlockElementIndex = createBlockElementIndex(blocks);
    const cloneRoot = resolveMinimapCloneRoot(root);
    minimapCloneDirectBlockElements = cloneRoot === null ? [] : blocks.filter((block) => block.parentElement === cloneRoot);
    invalidateMinimapCloneMeasuredGeometry();
  }
  function resolveMinimapCloneRoot(root) {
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
  function invalidateMinimapCloneGeometry() {
    minimapCloneGeometryGeneration++;
    minimapCloneSpaceLayout = null;
  }
  function invalidateMinimapCloneMeasuredGeometry() {
    minimapContentHeight = null;
    invalidateMinimapCloneGeometry();
  }
  function getDocumentScrollMetrics() {
    const root = document.scrollingElement ?? document.documentElement;
    return {
      documentHeight: root.scrollHeight,
      viewportHeight: root.clientHeight
    };
  }
  var UNREALIZED_BLOCK_SELECTOR = "body > main.mm-document > *:not(.mm-warmed)";
  function isDocumentExtentUnrealized() {
    const documentRoot = document.querySelector(LIVE_DOCUMENT_ROOT_SELECTOR);
    if (documentRoot === null || documentRoot.firstElementChild === null) {
      return true;
    }
    return document.querySelector(UNREALIZED_BLOCK_SELECTOR) !== null;
  }
  function isMinimapRefusalProvisional() {
    return !minimapSourceReady && isDocumentExtentUnrealized();
  }
  function shouldBuildDetailedMinimapContent() {
    const source = document.querySelector(".mm-document");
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
  function isPolicyHeavyMinimapHeight(documentHeight) {
    return minimapPolicy !== null && documentHeight > minimapPolicy.maxDetailedDocumentHeight;
  }
  function sanitizeMinimapCloneTree(root) {
    root.querySelectorAll("*").forEach((node) => {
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
  function cloneDocumentForMinimap() {
    const source = document.querySelector(".mm-document");
    if (!source) {
      minimapSourceReady = false;
      return null;
    }
    const sourceStyle = getComputedStyle(source);
    const clone = source.cloneNode(true);
    minimapSourceReady = true;
    clone.removeAttribute("id");
    clone.setAttribute("aria-hidden", "true");
    clone.inert = true;
    clone.style.paddingTop = sourceStyle.paddingTop;
    clone.style.paddingRight = "0";
    clone.style.paddingBottom = sourceStyle.paddingBottom;
    clone.style.paddingLeft = "0";
    clone.style.maxWidth = "none";
    sanitizeMinimapCloneTree(clone);
    return clone;
  }
  function mirrorRenderedMermaidIntoMinimapClone() {
    const followerRoot = minimapContent;
    if (followerRoot === null) return;
    const liveRoot = resolveLiveDocumentRoot(document);
    if (liveRoot === null) return;
    const renderedLiveNodes = liveRoot.querySelectorAll("pre.mm-mermaid.is-rendered");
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
  function refreshMinimapContent(phase = "A") {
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
    mirrorRenderedMermaidIntoMinimapClone();
    rebuildMinimapCloneBlockElementIndex(clone);
    updateMinimapVisibility(true);
    updateMinimapViewport({ skipVisibilityUpdate: true });
    emitMark("mm-minimap-refresh-end", { phase, documentHeight: minimapDocumentHeight });
    postPerfMark("mm-minimap-refresh-end", { phase, documentHeight: minimapDocumentHeight });
  }
  function ensureDetailedMinimapContentForVisiblePath(phase = "A") {
    if (minimapSourceReady || !shouldBuildDetailedMinimapContent().allowed) {
      return;
    }
    if (minimapContentRefreshTimer !== void 0) {
      window.clearTimeout(minimapContentRefreshTimer);
      minimapContentRefreshTimer = void 0;
    }
    refreshMinimapContent(phase);
  }
  function reconcileMinimapWithDocumentHeight() {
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
  function refreshInitialVisibleMinimapContent() {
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
  function postCachedMinimapState(state2) {
    ensureMinimap();
    if (!minimapRoot) {
      return;
    }
    const visible = state2.hasPosted && state2.visible;
    const reservedWidth = visible ? Math.max(0, state2.reservedWidth) : 0;
    minimapRoot.hidden = !visible;
    document.body.classList.toggle(MINIMAP_VISIBLE_CLASS, visible);
    lastPostedMinimapState = { hasPosted: true, visible, reservedWidth };
    postHostMessage({ type: "minimap-state", visible, reservedWidth });
  }
  function restoreCachedMinimapContent() {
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
    rebuildMinimapCloneBlockElementIndex(minimapContent);
    postCachedMinimapState(restored.lastPostedState);
    emitMark("mm-minimap-cache-hit", {
      documentHeight: restored.documentHeight,
      nodeCount: restored.contentNodeCount
    });
    postPerfMark("mm-minimap-cache-hit", {
      documentHeight: restored.documentHeight,
      nodeCount: restored.contentNodeCount
    });
    const restoreDocumentGeneration = documentLoadGeneration;
    window.requestAnimationFrame(() => {
      if (restoreDocumentGeneration !== documentLoadGeneration) {
        return;
      }
      updateMinimapVisibility(true);
      updateMinimapViewport({ skipVisibilityUpdate: true });
      updateWidthHandlePositionForCurrentLayout();
      postPerfMark("mm-restore-minimap-frame-end", {
        renderId: currentDocumentRenderId,
        t: perfMarkTime()
      });
    });
    return true;
  }
  var activeHeadingObserver = null;
  var pendingCachedActiveHeadingObserverRebuild = false;
  var lastPostedActiveHeadingId = null;
  function addHeadingSegment(segments, kind, text) {
    if (!text) {
      return;
    }
    const previous = segments.length > 0 ? segments[segments.length - 1] : void 0;
    if (previous?.kind === kind) {
      previous.text += text;
      return;
    }
    segments.push({ kind, text });
  }
  function extractHeadingSegments(root) {
    const segments = [];
    const visit = (node) => {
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
  function extractAndPostHeadings() {
    const main = document.querySelector("main.mm-document");
    if (!main) {
      postHostMessage({ type: "headings-updated", headings: [] });
      lastExtractedHeadings = [];
      lastPostedActiveHeadingId = null;
      return;
    }
    const nodes = Array.from(
      main.querySelectorAll("h1, h2, h3, h4, h5, h6")
    );
    const headings = nodes.map((node) => {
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
      const text = segments.length > 0 ? segments.map((segment) => segment.text).join("").trim() : (node.textContent ?? "").trim();
      return { id, level, text, segments };
    }).filter((h) => h !== null);
    lastExtractedHeadings = headings.map(cloneHeadingPayload);
    postHostMessage({ type: "headings-updated", headings });
    rebuildActiveHeadingObserver(nodes.filter((n) => !!n.id));
  }
  function postCachedHeadings() {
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
    pendingCachedActiveHeadingObserverRebuild = true;
  }
  function rebuildPendingCachedActiveHeadingObserver() {
    if (!pendingCachedActiveHeadingObserverRebuild) {
      return;
    }
    pendingCachedActiveHeadingObserverRebuild = false;
    const main = document.querySelector("main.mm-document");
    if (!main) {
      return;
    }
    const nodes = Array.from(
      main.querySelectorAll("h1, h2, h3, h4, h5, h6")
    );
    rebuildActiveHeadingObserver(nodes.filter((node) => !!node.id));
  }
  function rebuildActiveHeadingObserver(headingNodes) {
    if (activeHeadingObserver) {
      activeHeadingObserver.disconnect();
      activeHeadingObserver = null;
    }
    lastPostedActiveHeadingId = null;
    if (headingNodes.length === 0) {
      return;
    }
    let observer = null;
    const isCurrent = () => observer !== null && activeHeadingObserver === observer;
    const inViewport = /* @__PURE__ */ new Set();
    const callback = (entries) => {
      if (!isCurrent()) {
        return;
      }
      for (const entry of entries) {
        const target = entry.target;
        if (entry.isIntersecting) {
          inViewport.add(target);
        } else {
          inViewport.delete(target);
        }
      }
      let active = null;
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
    observer = new IntersectionObserver(callback, {
      rootMargin: "0px 0px -85% 0px",
      threshold: [0, 1]
    });
    activeHeadingObserver = observer;
    for (const node of headingNodes) {
      observer.observe(node);
    }
    window.requestAnimationFrame(() => {
      if (!isCurrent()) {
        return;
      }
      let active = null;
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
  function shouldShowMinimap(layoutState) {
    const root = document.scrollingElement ?? document.documentElement;
    const documentHeight = layoutState?.scrollHeight ?? root.scrollHeight;
    const viewportHeight = layoutState?.clientHeight ?? root.clientHeight;
    if (!hasReceivedHostPreferences || !minimapPolicy || !viewerChromeEnabled || !minimapSourceReady || minimapMode === "off" || viewportHeight <= 0 || documentHeight <= viewportHeight) {
      return false;
    }
    if (minimapMode === "on") {
      return true;
    }
    if (documentHeight > minimapPolicy.maxDetailedDocumentHeight) {
      return false;
    }
    return window.innerWidth >= minimapPolicy.minHostWidth && documentHeight >= viewportHeight * minimapPolicy.minScrollableViewportRatio;
  }
  function updateMinimapVisibility(forcePostState = false, layoutState) {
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
    const changed = wasVisible !== visible || hadClass !== visible;
    if (changed) {
      updateWidthHandlePositionForCurrentLayout();
    }
    return changed;
  }
  function readConfiguredMinimapReservedWidth() {
    const minimapGap = readRootPixelVariable("--mm-minimap-gap", 0);
    const configuredMinimapWidth = readRootPixelVariable("--mm-minimap-width", 0);
    if (configuredMinimapWidth > 0) {
      return Math.max(0, configuredMinimapWidth + minimapGap * 2);
    }
    return 0;
  }
  function getCurrentMinimapReservedWidth() {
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
  function postMinimapState(visible, force = false) {
    const reservedWidth = visible ? getCurrentMinimapReservedWidth() : 0;
    const nextState = { visible, reservedWidth };
    if (!shouldPostMinimapState(lastPostedMinimapState, nextState, force)) {
      return;
    }
    lastPostedMinimapState = { ...nextState, hasPosted: true };
    postHostMessage({ type: "minimap-state", visible, reservedWidth });
  }
  function postTransactionMinimapSettled(transactionGeneration) {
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
      reservedWidth
    });
  }
  function getDocumentViewportTopCloneY(clone, topBlockIndex) {
    return getDocumentViewportTopCloneYFromIndex({
      topBlockIndex,
      documentBlocks: getLiveDocumentBlockElementIndex(),
      cloneBlocks: minimapCloneBlockElementIndex,
      cloneContainer: clone,
      clientY: 0
    });
  }
  function getCloneSpaceLayout() {
    if (!minimapContent) return null;
    const builtAtWidth = minimapContent.style.width;
    const builtAtGeneration = minimapCloneGeometryGeneration;
    const forElements = minimapCloneDirectBlockElements;
    if (minimapCloneSpaceLayout && minimapCloneSpaceLayout.builtAtWidth === builtAtWidth && minimapCloneSpaceLayout.builtAtGeneration === builtAtGeneration && minimapCloneSpaceLayout.forElements === forElements) {
      return minimapCloneSpaceLayout;
    }
    const blocks = [];
    const tops = [];
    const bottoms = [];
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
  function cloneBlockAtCloneY(clone, y) {
    const layout = getCloneSpaceLayout();
    if (!layout || layout.blocks.length === 0) return null;
    let lo = 0;
    let hi = layout.bottoms.length - 1;
    let firstBottomAfterY = layout.bottoms.length;
    while (lo <= hi) {
      const mid = lo + (hi - lo >> 1);
      if (layout.bottoms[mid] > y) {
        firstBottomAfterY = mid;
        hi = mid - 1;
      } else {
        lo = mid + 1;
      }
    }
    if (firstBottomAfterY === layout.blocks.length) {
      const last = layout.blocks.length - 1;
      return { block: layout.blocks[last], mode: "tail", value: y - layout.bottoms[last] };
    }
    const block = layout.blocks[firstBottomAfterY];
    const top = layout.tops[firstBottomAfterY];
    if (y < top) return { block, mode: "gap", value: y - top };
    const bottom = layout.bottoms[firstBottomAfterY];
    const height = bottom - top;
    return { block, mode: "frac", value: height > 0 ? (y - top) / height : 0 };
  }
  function docScrollTopForCloneY(root, y) {
    if (!minimapContent) return null;
    const hit = cloneBlockAtCloneY(minimapContent, y);
    if (!hit) return null;
    const idx = hit.block.dataset["mmBlockIndex"];
    if (idx === void 0) return null;
    const mapHit = getLiveDocumentBlockElementIndex().elementsByBlockIndex.get(Number(idx)) ?? null;
    const docBlock = mapHit ?? document.querySelector(`body > main.mm-document [data-mm-block-index="${idx}"]`);
    if (!docBlock) return null;
    const r = docBlock.getBoundingClientRect();
    if (mapHit !== null && r.height <= 0) return null;
    const contribution = hit.mode === "gap" ? hit.value : hit.mode === "tail" ? r.height + hit.value : hit.value * r.height;
    const maxScrollTop = Math.max(0, root.scrollHeight - root.clientHeight);
    return Math.max(0, Math.min(maxScrollTop, root.scrollTop + r.top + contribution));
  }
  function __testSetMinimapCloneBlockElementsForTesting(clone, elements) {
    minimapContent = clone;
    minimapCloneBlockElementIndex = createBlockElementIndex(elements);
    minimapCloneDirectBlockElements = elements.filter((block) => block.parentElement === clone);
    invalidateMinimapCloneGeometry();
  }
  function __testCloneBlockAtCloneYForTesting(clone, y) {
    return cloneBlockAtCloneY(clone, y);
  }
  function __testInvalidateMinimapCloneGeometryForTesting() {
    invalidateMinimapCloneGeometry();
  }
  function __testDocScrollTopForCloneYForTesting(root, y) {
    refreshTopVisibleBlockIndexCache();
    return docScrollTopForCloneY(root, y);
  }
  function __testCloneDocumentForMinimapForTesting() {
    return cloneDocumentForMinimap();
  }
  function __testMirrorRenderedMermaidIntoMinimapCloneForTesting() {
    mirrorRenderedMermaidIntoMinimapClone();
  }
  function __testEmitScrollForTesting(renderId = currentDocumentRenderId) {
    postScroll(renderId, false);
  }
  function __testSetDocumentRenderIdForTesting(renderId) {
    currentDocumentRenderId = renderId;
  }
  function __testQueueScrollForTesting(renderId) {
    queuePostScroll(renderId);
  }
  function __testEmitCachedLayoutReadyForTesting(renderId) {
    postCachedLayoutReady(renderId);
  }
  function __testEmitLayoutReadyForTesting(renderId = null) {
    postLayoutReady(renderId);
  }
  function __testEmitHeadingsUpdatedForTesting() {
    extractAndPostHeadings();
  }
  function __testEmitPerfMarkForTesting(name, detail) {
    postPerfMark(name, detail);
  }
  function updateMinimapViewport(options = {}) {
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
  function updateMinimapViewportCore(options) {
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
    const knownPolicyHeavyDocument = isPolicyHeavyMinimapDocument();
    const documentScrollHeight = options.layoutState?.scrollHeight ?? root.scrollHeight;
    const policyHeavyDocument = knownPolicyHeavyDocument || minimapPolicy !== null && documentScrollHeight > minimapPolicy.maxDetailedDocumentHeight;
    const source = policyHeavyDocument ? null : document.querySelector(".mm-document");
    if (!policyHeavyDocument && !source) {
      return;
    }
    const minimapWidth = policyHeavyDocument ? readRootPixelVariable("--mm-minimap-width", 136) : minimapRoot.clientWidth;
    const minimapHeight = policyHeavyDocument ? Math.max(0, window.innerHeight - 128) : minimapRoot.clientHeight;
    const documentWidth = policyHeavyDocument ? calculateDocumentContentWidthFromCssModel(!minimapRoot.hidden) : (() => {
      const sourceElement = source;
      const sourceStyle = getComputedStyle(sourceElement);
      return calculateMinimapDocumentWidth({
        borderBoxWidth: sourceElement.clientWidth || sourceElement.getBoundingClientRect().width,
        paddingLeft: readPixelValue(sourceStyle.paddingLeft),
        paddingRight: readPixelValue(sourceStyle.paddingRight)
      });
    })();
    const viewportHeight = policyHeavyDocument ? Math.max(0, window.innerHeight) : options.layoutState?.clientHeight ?? root.clientHeight;
    if (minimapHeight <= 0 || minimapWidth <= 0 || documentScrollHeight <= 0 || viewportHeight <= 0) {
      return;
    }
    const nextContentWidth = `${documentWidth}px`;
    if (minimapContent.style.width !== nextContentWidth) {
      minimapContent.style.width = nextContentWidth;
      invalidateMinimapCloneMeasuredGeometry();
    }
    if (options.layoutState === void 0) {
      invalidateMinimapCloneMeasuredGeometry();
    }
    if (minimapContentHeight === null) {
      minimapContentHeight = minimapContent.scrollHeight;
    }
    const contentHeight = minimapContentHeight > 0 ? minimapContentHeight : documentScrollHeight;
    let layout;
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
      const scrollProgress = realMaxScrollTop > 0 ? Math.min(1, Math.max(0, (options.layoutState?.scrollTop ?? root.scrollTop) / realMaxScrollTop)) : 0;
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
    minimapViewport.style.transform = `translateY(${layout.thumbTop}px)`;
    minimapViewport.style.height = `${layout.thumbHeight}px`;
  }
  function getCurrentMinimapThumbTravel() {
    if (currentMinimapLayout) {
      return Math.max(1, currentMinimapLayout.thumbTravel);
    }
    const minimapHeight = minimapRoot?.clientHeight ?? 0;
    return Math.max(1, minimapHeight - 22);
  }
  function scrollFromMinimapClientY(clientY) {
    if (!minimapRoot) {
      return;
    }
    const root = document.scrollingElement ?? document.documentElement;
    const rect = minimapRoot.getBoundingClientRect();
    const minimapY = Math.max(0, Math.min(rect.height, clientY - rect.top));
    if (currentMinimapLayout && minimapContent) {
      const cloneYTarget = (minimapY - currentMinimapLayout.contentTranslateY) / currentMinimapLayout.scale;
      const firstTarget = docScrollTopForCloneY(root, cloneYTarget);
      if (firstTarget !== null) {
        window.scrollTo({ top: firstTarget, behavior: "instant" });
        let attempts = 0;
        const refine = () => {
          if (++attempts > 3) return;
          const next = docScrollTopForCloneY(root, cloneYTarget);
          if (next !== null && Math.abs(next - root.scrollTop) > 2) {
            window.scrollTo({ top: next, behavior: "instant" });
            window.requestAnimationFrame(refine);
          }
        };
        window.requestAnimationFrame(refine);
        return;
      }
    }
    const thumbTravel = getCurrentMinimapThumbTravel();
    const maxScrollTop = Math.max(0, root.scrollHeight - root.clientHeight);
    const targetScrollTop = Math.min(minimapY, thumbTravel) / thumbTravel * maxScrollTop;
    const clamped = Math.max(0, Math.min(maxScrollTop, targetScrollTop));
    window.scrollTo({ top: clamped, behavior: "instant" });
  }
  function scrollToProgress(progressPercent) {
    const root = document.scrollingElement ?? document.documentElement;
    const maximum = Math.max(0, root.scrollHeight - root.clientHeight);
    const progress = Number.isFinite(progressPercent) ? Math.max(0, Math.min(100, progressPercent)) : 0;
    window.scrollTo({ top: maximum * (progress / 100), behavior: "instant" });
  }
  function handleMinimapPointerDown(event) {
    minimapDragging = true;
    minimapDragStartClientY = event.clientY;
    const root = document.scrollingElement ?? document.documentElement;
    minimapDragStartScrollTop = root.scrollTop;
    minimapDragMode = "tentative";
    minimapDragGrabOffset = 0;
    if (minimapRoot && minimapViewport) {
      const rootTop = minimapRoot.getBoundingClientRect().top;
      const thumbTop = minimapViewport.getBoundingClientRect().top - rootTop;
      minimapDragGrabOffset = event.clientY - rootTop - thumbTop;
    }
    minimapRoot?.setPointerCapture(event.pointerId);
    event.preventDefault();
  }
  function isMinimapPanningDrag() {
    return minimapDragging && minimapDragMode === "panning";
  }
  function handleMinimapPointerMove(event) {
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
        startScrollTop: minimapDragStartScrollTop
      });
    }
    const root = document.scrollingElement ?? document.documentElement;
    const maxScrollTop = Math.max(0, root.scrollHeight - root.clientHeight);
    if (minimapRoot && minimapViewport && currentMinimapLayout && minimapContent && currentMinimapLayout.thumbSlope > 0) {
      const rootTop = minimapRoot.getBoundingClientRect().top;
      const desiredThumbTop = event.clientY - rootTop - minimapDragGrabOffset;
      const cloneY = desiredThumbTop / currentMinimapLayout.thumbSlope;
      const target = docScrollTopForCloneY(root, cloneY);
      if (target !== null) {
        window.scrollTo({ top: Math.max(0, Math.min(maxScrollTop, target)), behavior: "instant" });
        const pinnedContentTranslateY = Math.max(
          -currentMinimapLayout.overflowHeight,
          Math.min(0, desiredThumbTop - cloneY * currentMinimapLayout.scale)
        );
        minimapContent.style.transform = `translateY(${pinnedContentTranslateY}px) scale(${currentMinimapLayout.scale})`;
        const pinnedTop = Math.max(0, Math.min(currentMinimapLayout.thumbTravel, desiredThumbTop));
        minimapViewport.style.transform = `translateY(${pinnedTop}px)`;
        event.preventDefault();
        return;
      }
    }
    const thumbTravel = getCurrentMinimapThumbTravel();
    const scrollDelta = delta * (maxScrollTop / thumbTravel);
    const clampedScrollTop = Math.max(0, Math.min(maxScrollTop, minimapDragStartScrollTop + scrollDelta));
    window.scrollTo({ top: clampedScrollTop, behavior: "instant" });
    event.preventDefault();
  }
  function handleMinimapPointerUp(event) {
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
    }
    if (wasTap) {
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
  function queueMinimapViewportUpdate(layoutState, perfMarkName) {
    if (layoutState !== void 0) {
      pendingMinimapViewportLayoutState = { ...layoutState };
    } else {
      invalidateMinimapCloneMeasuredGeometry();
    }
    if (minimapViewportFrameRequested) {
      return;
    }
    minimapViewportFrameRequested = true;
    minimapViewportFrameHandle = window.requestAnimationFrame(() => {
      minimapViewportFrameHandle = void 0;
      minimapViewportFrameRequested = false;
      const queuedLayoutState = pendingMinimapViewportLayoutState;
      pendingMinimapViewportLayoutState = null;
      updateMinimapViewport(queuedLayoutState === null ? {} : { layoutState: queuedLayoutState });
      if (perfMarkName) {
        postPerfMark(perfMarkName);
      }
    });
  }
  function queueMinimapRefreshAfterLayoutSettles() {
    window.clearTimeout(minimapRefreshTimer);
    minimapRefreshTimer = window.setTimeout(() => {
      if (isMinimapPanningDrag()) {
        return;
      }
      queueMinimapViewportUpdate();
    }, MINIMAP_REFRESH_DEBOUNCE_MS);
  }
  function cancelDeferredMinimapContentRefresh(invalidate = true) {
    if (invalidate) {
      ++progressiveMinimapRefreshGeneration;
    }
    const handle = minimapDeferredContentRefreshHandle;
    minimapDeferredContentRefreshHandle = null;
    if (!handle) {
      return;
    }
    if (handle.kind === "idle") {
      window.cancelIdleCallback?.(handle.id);
    } else {
      window.clearTimeout(handle.id);
    }
  }
  function queueMinimapContentRefreshAfterLayoutSettles(phase = "A") {
    cancelDeferredMinimapContentRefresh();
    window.clearTimeout(minimapContentRefreshTimer);
    minimapContentRefreshTimer = window.setTimeout(() => {
      minimapContentRefreshTimer = void 0;
      refreshMinimapContent(phase);
    }, MINIMAP_REFRESH_DEBOUNCE_MS);
  }
  function queueProgressiveMinimapAppendRefresh(message) {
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
      if (renderId !== void 0 && currentDocumentRenderId !== null && renderId !== currentDocumentRenderId) {
        postPerfMark("mm-minimap-progressive-append-stale", {
          renderId,
          currentRenderId: currentDocumentRenderId
        });
        return;
      }
      emitMark("mm-minimap-progressive-append-start", { renderId: renderId ?? null });
      postPerfMark("mm-minimap-progressive-append-start", { renderId: renderId ?? null });
      refreshMinimapContent("A");
      emitMark("mm-minimap-progressive-append-end", {
        renderId: renderId ?? null,
        documentHeight: minimapDocumentHeight
      });
      postPerfMark("mm-minimap-progressive-append-end", {
        renderId: renderId ?? null,
        documentHeight: minimapDocumentHeight
      });
    };
    const requestIdle = window.requestIdleCallback;
    if (requestIdle) {
      minimapDeferredContentRefreshHandle = {
        kind: "idle",
        id: requestIdle(run, { timeout: 1200 })
      };
      return;
    }
    minimapDeferredContentRefreshHandle = {
      kind: "timeout",
      id: window.setTimeout(run, 160)
    };
  }
  function scheduleResizeReactions() {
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
        return;
      }
      updateWidthHandlePositionForCurrentLayout();
      if (isMinimapPanningDrag()) {
        return;
      }
      queueMinimapViewportUpdate();
    });
  }
  var lastAppliedReadingPreferences = null;
  var pendingReadingPreferences = null;
  var pendingReadingPreferenceChanges = null;
  var pendingFirstHostPreferencesArrival = false;
  var pendingReadingPreferencesSkipFrameWait = false;
  var applyPrefsFrameRequested = false;
  var RENDERER_FALLBACK_MIN_MAX_WIDTH = 320;
  var hostMinMaxWidth = RENDERER_FALLBACK_MIN_MAX_WIDTH;
  var heavyLiveUpdateTimer;
  var HEAVY_LIVE_UPDATE_DEBOUNCE_MS = 80;
  function normalizeFontFamilyMode(value) {
    if (value === "sans" || value === "mono") return value;
    return "serif";
  }
  function applyReadingPreferences(message) {
    if (typeof message.minMaxWidth === "number" && Number.isFinite(message.minMaxWidth) && message.minMaxWidth > 0) {
      hostMinMaxWidth = message.minMaxWidth;
    }
    const next = {
      fontFamily: normalizeFontFamilyMode(message.fontFamily),
      fontSize: message.fontSize,
      lineHeight: message.lineHeight,
      maxWidth: message.maxWidth,
      minimapMode: message.minimapMode,
      viewerChromeEnabled: message.viewerChromeEnabled ?? true,
      documentScrollEnabled: message.documentScrollEnabled ?? true,
      wheelProxyEnabled: message.wheelProxyEnabled ?? false,
      widthResizerVisibility: normalizeWidthResizerVisibility(message.widthResizerVisibility)
    };
    pendingReadingPreferences = next;
    pendingReadingPreferencesSkipFrameWait = pendingReadingPreferencesSkipFrameWait || message.skipFrameWait === true;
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
  function publishReadingPreferences(next) {
    const prev = lastAppliedReadingPreferences;
    const changes = {
      fontFamily: !prev || prev.fontFamily !== next.fontFamily,
      fontSize: !prev || prev.fontSize !== next.fontSize,
      lineHeight: !prev || prev.lineHeight !== next.lineHeight,
      maxWidth: !prev || prev.maxWidth !== next.maxWidth,
      minimapMode: !prev || prev.minimapMode !== next.minimapMode,
      viewerChrome: !prev || prev.viewerChromeEnabled !== next.viewerChromeEnabled,
      documentScroll: !prev || prev.documentScrollEnabled !== next.documentScrollEnabled,
      wheelProxy: !prev || prev.wheelProxyEnabled !== next.wheelProxyEnabled,
      widthResizerVisibility: !prev || prev.widthResizerVisibility !== next.widthResizerVisibility
    };
    const owed = pendingReadingPreferenceChanges;
    pendingReadingPreferenceChanges = owed === null ? changes : {
      fontFamily: owed.fontFamily || changes.fontFamily,
      fontSize: owed.fontSize || changes.fontSize,
      lineHeight: owed.lineHeight || changes.lineHeight,
      maxWidth: owed.maxWidth || changes.maxWidth,
      minimapMode: owed.minimapMode || changes.minimapMode,
      viewerChrome: owed.viewerChrome || changes.viewerChrome,
      documentScroll: owed.documentScroll || changes.documentScroll,
      wheelProxy: owed.wheelProxy || changes.wheelProxy,
      widthResizerVisibility: owed.widthResizerVisibility || changes.widthResizerVisibility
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
    if (!hasReceivedHostPreferences) {
      pendingFirstHostPreferencesArrival = true;
      hasReceivedHostPreferences = true;
    }
    const root = document.documentElement;
    if (fontFamilyChanged) root.dataset.mmFontFamily = next.fontFamily;
    if (fontSizeChanged) root.style.setProperty("--mm-document-font-size", `${next.fontSize}px`);
    if (lineHeightChanged) root.style.setProperty("--mm-document-line-height", `${next.lineHeight}`);
    if (maxWidthChanged && !widthHandleDragging) {
      writeDocumentMaxWidthDeclaration(next.maxWidth);
    }
    if (minimapModeChanged) minimapMode = next.minimapMode;
    if (viewerChromeChanged) {
      viewerChromeEnabled = next.viewerChromeEnabled;
      applyViewerChromeState();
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
  }
  function flushPendingReadingPreferences() {
    applyPrefsFrameRequested = false;
    const next = pendingReadingPreferences;
    pendingReadingPreferences = null;
    if (next) {
      publishReadingPreferences(next);
    }
    const changes = pendingReadingPreferenceChanges;
    const skipFrameWait = pendingReadingPreferencesSkipFrameWait;
    const hadHostPreferences = !pendingFirstHostPreferencesArrival;
    pendingReadingPreferenceChanges = null;
    pendingReadingPreferencesSkipFrameWait = false;
    pendingFirstHostPreferencesArrival = false;
    if (!changes) return;
    const fontFamilyChanged = changes.fontFamily;
    const fontSizeChanged = changes.fontSize;
    const lineHeightChanged = changes.lineHeight;
    const maxWidthChanged = changes.maxWidth;
    const minimapModeChanged = changes.minimapMode;
    const viewerChromeChanged = changes.viewerChrome;
    const layoutAffectingChange = fontFamilyChanged || fontSizeChanged || lineHeightChanged || maxWidthChanged || minimapModeChanged || viewerChromeChanged;
    if (layoutAffectingChange) {
      invalidateMinimapCloneMeasuredGeometry();
      if (!minimapSourceReady && shouldBuildDetailedMinimapContent().allowed) {
        queueMinimapContentRefreshAfterLayoutSettles();
      } else {
        scheduleHeavyLiveUpdate();
      }
    }
    const suppressFirstPrefsBootstrap = !hadHostPreferences && firstPrefsBootstrapSuppressedByLoadGeneration === initialRenderPipelineGeneration;
    if (!hadHostPreferences) {
      firstPrefsBootstrapSuppressedByLoadGeneration = null;
    }
    if (!hadHostPreferences && !suppressFirstPrefsBootstrap) {
      const pipelineGeneration = ++initialRenderPipelineGeneration;
      const bootstrapRenderId = currentDocumentRenderId;
      void runInitialRenderPipeline({
        getCurrentTheme,
        applyTheme,
        initMermaidWithTheme,
        renderMath: renderMath2,
        renderMermaid,
        renderCodeBlocks,
        deferPostReadyWork: deferPostReadyEnhancements,
        scheduleLayoutReady: () => {
          initialRenderPipelineCompleted = true;
          scheduleLayoutReady(skipFrameWait, bootstrapRenderId);
        },
        postPerfMark,
        notifyPostReadyEnhancementsComplete: () => {
          postPostReadyEnhancementsComplete(currentDocumentRenderId ?? void 0, void 0, void 0);
        },
        isCurrent: () => pipelineGeneration === initialRenderPipelineGeneration
      });
    }
  }
  function scheduleHeavyLiveUpdate() {
    if (heavyLiveUpdateTimer !== void 0) {
      window.clearTimeout(heavyLiveUpdateTimer);
    }
    heavyLiveUpdateTimer = window.setTimeout(() => {
      heavyLiveUpdateTimer = void 0;
      queueMinimapViewportUpdate();
    }, HEAVY_LIVE_UPDATE_DEBOUNCE_MS);
  }
  function cancelDeferredMinimapViewportWork() {
    if (minimapViewportFrameHandle !== void 0) {
      window.cancelAnimationFrame(minimapViewportFrameHandle);
      minimapViewportFrameHandle = void 0;
    }
    minimapViewportFrameRequested = false;
    pendingMinimapViewportLayoutState = null;
    if (minimapRefreshTimer !== void 0) {
      window.clearTimeout(minimapRefreshTimer);
      minimapRefreshTimer = void 0;
    }
    if (heavyLiveUpdateTimer !== void 0) {
      window.clearTimeout(heavyLiveUpdateTimer);
      heavyLiveUpdateTimer = void 0;
    }
  }
  function handleHostMessage(raw) {
    const message = raw;
    if (message.type === "host-shortcuts-reset") {
      resetHostShortcutsForModeSwitch?.();
      return;
    }
    if (message.type === "theme") {
      if (initialRenderPipelineCompleted) {
        void handleThemeChange(message.theme, message.requestId);
      } else {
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
      const target = document.getElementById(message.id);
      if (target) {
        if (message.id === lastPostedActiveHeadingId) {
          postHostMessage({ type: "active-heading-changed", id: message.id });
        }
        const reduceMotion = window.matchMedia("(prefers-reduced-motion: reduce)").matches;
        target.scrollIntoView({ behavior: reduceMotion ? "instant" : "smooth", block: "start" });
      }
      return;
    }
    if (message.type === "scroll-to-source-line") {
      scrollToSourceLine(message.sourceLine);
      return;
    }
    if (message.type === "open-find-bar") {
      findBarController?.toggle();
      return;
    }
    if (message.type === "host-scrollbar") {
      document.documentElement.dataset.mmHostScrollbar = message.active ? "on" : "off";
      return;
    }
    if (message.type === "scroll-to-progress") {
      scrollToProgress(message.progressPercent);
      return;
    }
    if (message.type === "scroll-by") {
      window.scrollBy({ top: message.deltaY, behavior: "instant" });
      return;
    }
    if (message.type === "scroll-to-block") {
      const target = document.querySelector(
        `[data-mm-block-index="${message.blockIndex}"]`
      );
      if (target) {
        target.scrollIntoView({ block: "start", behavior: "instant" });
      }
      return;
    }
    if (message.type === "load-document") {
      currentDocumentRenderId = message.renderId ?? null;
      const loadMessage = { html: message.html };
      if (message.documentName !== void 0) {
        loadMessage.documentName = message.documentName;
      }
      if (message.theme !== void 0) {
        loadMessage.theme = message.theme;
      }
      if (message.renderId !== void 0) {
        loadMessage.renderId = message.renderId;
      }
      if (message.skipFrameWait !== void 0) {
        loadMessage.skipFrameWait = message.skipFrameWait;
      }
      if (message.hasMermaid !== void 0) {
        loadMessage.hasMermaid = message.hasMermaid;
      }
      if (message.hasHljs !== void 0) {
        loadMessage.hasHljs = message.hasHljs;
      }
      if (message.cacheKey === null) {
        loadMessage.cacheKey = null;
      } else if (typeof message.cacheKey === "string" && message.cacheKey.length > 0) {
        loadMessage.cacheKey = message.cacheKey;
      } else {
        loadMessage.cacheKey = createProcessedDocumentCacheKey(
          message.html,
          message.theme ?? getCurrentTheme()
        );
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
      const loadMessage = {
        cacheKey: message.cacheKey
      };
      if (message.documentName !== void 0) {
        loadMessage.documentName = message.documentName;
      }
      if (message.theme !== void 0) {
        loadMessage.theme = message.theme;
      }
      if (message.renderId !== void 0) {
        loadMessage.renderId = message.renderId;
      }
      if (message.skipFrameWait !== void 0) {
        loadMessage.skipFrameWait = message.skipFrameWait;
      }
      if (message.hasMermaid !== void 0) {
        loadMessage.hasMermaid = message.hasMermaid;
      }
      if (message.hasHljs !== void 0) {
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
      currentDocumentCacheKey = null;
      return;
    }
    if (message.type === "set-task-checkbox") {
      if (!isHostPatchForCurrentRender(message)) {
        return;
      }
      const box = document.querySelector(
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
        if (transactionGeneration === void 0 || modeToggleProbeTransactionGeneration !== void 0 && transactionGeneration <= modeToggleProbeTransactionGeneration) {
          postPerfMark("mm-mode-settle-probe-duplicate");
          return;
        }
        postPerfMark("mm-mode-settle-probe-superseded", {
          previousGeneration: modeToggleProbeTransactionGeneration,
          transactionGeneration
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
        modeToggleProbeTransactionGeneration = void 0;
        if (transactionGeneration === void 0) {
          postHostMessage({ type: "mode-toggle-settled" });
        } else {
          postHostMessage({ type: "mode-toggle-settled", transactionGeneration });
        }
      };
      flushPendingReadingPreferences();
      ensureDetailedMinimapContentForVisiblePath();
      if (message.skipFrameWait === true) {
        postPerfMark("mm-mode-settle-frame-wait-skipped", {
          transactionGeneration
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
      const settleAfterViewportReady = (attempt) => {
        if (!isCurrentProbe()) {
          return;
        }
        if (!isModeSettleViewportReady(message) && attempt < MODE_SETTLE_VIEWPORT_MAX_FRAMES) {
          postPerfMark("mm-mode-settle-viewport-wait", {
            attempt,
            width: window.innerWidth,
            height: window.innerHeight,
            expectedWidth: message.viewportWidth,
            expectedHeight: message.viewportHeight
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
    const _exhaustiveHostMessage = message;
    void _exhaustiveHostMessage;
  }
  function isHostPatchForCurrentRender(message) {
    return !(typeof message.renderId === "number" && currentDocumentRenderId !== null && message.renderId !== currentDocumentRenderId);
  }
  function isModeSettleViewportReady(message) {
    const widthReady = typeof message.viewportWidth !== "number" || !Number.isFinite(message.viewportWidth) || message.viewportWidth <= 0 || Math.abs(window.innerWidth - message.viewportWidth) <= MODE_SETTLE_VIEWPORT_TOLERANCE;
    const heightReady = typeof message.viewportHeight !== "number" || !Number.isFinite(message.viewportHeight) || message.viewportHeight <= 0 || Math.abs(window.innerHeight - message.viewportHeight) <= MODE_SETTLE_VIEWPORT_TOLERANCE;
    return widthReady && heightReady;
  }
  function readModeSettleTransactionGeneration(message) {
    if (typeof message.transactionGeneration !== "number" || !Number.isFinite(message.transactionGeneration) || message.transactionGeneration <= 0) {
      return void 0;
    }
    return message.transactionGeneration;
  }
  function applyModeSettleProbePreferences(message) {
    if (typeof message.fontSize !== "number" || typeof message.lineHeight !== "number" || typeof message.maxWidth !== "number" || message.minimapMode === void 0) {
      return;
    }
    const preferences = {
      type: "reading-preferences",
      fontSize: message.fontSize,
      lineHeight: message.lineHeight,
      maxWidth: message.maxWidth,
      minimapMode: message.minimapMode
    };
    if (message.minMaxWidth !== void 0) {
      preferences.minMaxWidth = message.minMaxWidth;
    }
    if (message.fontFamily !== void 0) {
      preferences.fontFamily = message.fontFamily;
    }
    if (message.viewerChromeEnabled !== void 0) {
      preferences.viewerChromeEnabled = message.viewerChromeEnabled;
    }
    if (message.documentScrollEnabled !== void 0) {
      preferences.documentScrollEnabled = message.documentScrollEnabled;
    }
    if (message.wheelProxyEnabled !== void 0) {
      preferences.wheelProxyEnabled = message.wheelProxyEnabled;
    }
    if (message.widthResizerVisibility !== void 0) {
      preferences.widthResizerVisibility = message.widthResizerVisibility;
    }
    if (message.skipFrameWait !== void 0) {
      preferences.skipFrameWait = message.skipFrameWait;
    }
    applyReadingPreferences(preferences);
  }
  function resetModuleGlobalsForLoadDocument() {
    setProgressiveAppendPending(false);
    settleDocumentWarmupWaiters();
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
    pendingWarmupArm = null;
    currentController?.cancel();
    currentController = null;
    pendingCachedActiveHeadingObserverRebuild = false;
    ++layoutReadyGeneration;
    if (layoutReadyTimer !== void 0) {
      window.clearTimeout(layoutReadyTimer);
      layoutReadyTimer = void 0;
    }
    if (minimapContentRefreshTimer !== void 0) {
      window.clearTimeout(minimapContentRefreshTimer);
      minimapContentRefreshTimer = void 0;
    }
    if (cachedGeometryRefreshTimer !== void 0) {
      window.clearTimeout(cachedGeometryRefreshTimer);
      cachedGeometryRefreshTimer = void 0;
    }
    if (mermaidCacheResumeTimer !== void 0) {
      window.clearTimeout(mermaidCacheResumeTimer);
      mermaidCacheResumeTimer = void 0;
    }
    postLayoutReadyWorkQueue = [];
    if (themeMermaidRefreshTimer !== void 0) {
      window.clearTimeout(themeMermaidRefreshTimer);
      themeMermaidRefreshTimer = void 0;
    }
    ++themeMermaidRefreshGeneration;
    disconnectMermaidLazyObserver();
    mermaidLazyRenderQueue = Promise.resolve();
    ++mermaidRenderGeneration;
    minimapDocumentHeight = 0;
    clearMinimapCloneReadCache();
    lastPostedMinimapState = { hasPosted: false, visible: false, reservedWidth: 0 };
    minimapSourceReady = false;
    hasInitialLayoutSettled = false;
    findBarController?.close();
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
  function ensureChromeNodes(useCachedDocumentState = false, options = {}) {
    ensureMinimap();
    ensureWidthHandle();
    ensureDropOverlay();
    refreshTopVisibleBlockIndexCache();
    updateWidthHandlePositionForCurrentLayout();
    if (options.refreshMinimap === false) {
      updateMinimapVisibility(true);
      updateMinimapViewport({ skipVisibilityUpdate: true });
    } else if (!useCachedDocumentState || !restoreCachedMinimapContent()) {
      refreshMinimapContent("A");
    }
    if (useCachedDocumentState) {
      postCachedHeadings();
    } else {
      extractAndPostHeadings();
    }
  }
  async function runLoadDocumentInitialRenderPipeline(hasMermaid, skipFrameWait, renderId, hasHljs, suppressFirstPrefsBootstrap = false) {
    const pipelineGeneration = ++initialRenderPipelineGeneration;
    firstPrefsBootstrapSuppressedByLoadGeneration = suppressFirstPrefsBootstrap ? pipelineGeneration : null;
    await runInitialRenderPipeline({
      getCurrentTheme,
      applyTheme,
      initMermaidWithTheme,
      renderMath: renderMath2,
      renderMermaid,
      renderCodeBlocks,
      deferPostReadyWork: deferPostReadyEnhancements,
      scheduleLayoutReady: () => {
        initialRenderPipelineCompleted = true;
        scheduleLayoutReady(skipFrameWait === true, renderId ?? null);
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
      isCurrent: () => pipelineGeneration === initialRenderPipelineGeneration
    });
  }
  function buildLoadDocumentDeps() {
    return {
      // PE r2 item G — accept the per-document `hasMermaid` so the pipeline
      // skips mermaid init+render for docs without mermaid blocks. Undefined
      // passes through to the pipeline's `!== false` default, preserving the
      // pre-G behavior for any caller that doesn't carry the flag.
      runInitialRenderPipeline: (hasMermaid, skipFrameWait, renderId, hasHljs, ownsCompleteFreshBody) => runLoadDocumentInitialRenderPipeline(
        hasMermaid,
        skipFrameWait,
        renderId,
        hasHljs,
        ownsCompleteFreshBody === true
      ),
      cancelCurrentMathController: () => {
        currentController?.cancel();
      },
      resetModuleGlobals: resetModuleGlobalsForLoadDocument,
      scrollWindowToTop: () => {
        suppressPreviewSourceLinePost();
        window.scrollTo({ left: 0, top: 0, behavior: "instant" });
      },
      // Mirror selected renderer-side perf marks into the host's
      // [renderer-perf] stream. Only `mm-load-document` is bridged from this
      // path per round-2 plan item C; other marks are bridged at their own
      // emission sites in renderer.ts so the bridging is colocated with the
      // semantic anchor rather than centralized here.
      emitMark: (name, detail) => {
        emitMark(name, detail);
        if (name === "mm-load-document" || name === "mm-load-document-cache-hit" || name === "mm-load-document-cache-miss" || name === "mm-load-frame-1" || name === "mm-load-frame-2") {
          postPerfMark(name, detail ?? void 0);
        }
      },
      ensureChromeNodes: (useCachedDocumentState) => {
        ensureChromeNodes(useCachedDocumentState);
        postPerfMark("mm-chrome-nodes-end", {
          renderId: currentDocumentRenderId,
          cached: useCachedDocumentState === true,
          t: perfMarkTime()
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
        postPerfMark("mm-restore-scroll-end", {
          renderId: currentDocumentRenderId,
          t: perfMarkTime()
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
        updateWidthHandlePositionForCurrentLayout();
        postHostMessage({
          type: "document-ready",
          mathCount: document.querySelectorAll("[data-tex]").length
        });
        postPerfMark("mm-restore-math-scan-end", {
          renderId: renderId ?? currentDocumentRenderId,
          t: perfMarkTime()
        });
        postCachedLayoutReady(renderId);
        postPostReadyEnhancementsComplete(renderId, hasMermaid, hasHljs, false);
        armDocumentWarmupAfterFirstPaint(renderId);
        scheduleCachedMermaidResume(hasMermaid);
        postPerfMark("mm-restore-sync-end", {
          renderId: renderId ?? currentDocumentRenderId,
          t: perfMarkTime()
        });
      },
      notifyDocumentCacheMiss: (renderId, cacheKey) => {
        const message = {
          type: "document-cache-miss"
        };
        if (renderId !== void 0) {
          message.renderId = renderId;
        }
        if (cacheKey !== void 0) {
          message.cacheKey = cacheKey;
        }
        postHostMessage(message);
      },
      notifyDocumentFirstPaint: (renderId) => {
        if (renderId !== void 0) {
          postHostMessage({ type: "document-first-paint", renderId });
        }
        consumePendingWarmupArm(renderId);
      }
    };
  }
  var tableCellEditStates = /* @__PURE__ */ new WeakMap();
  var composingTableCells = /* @__PURE__ */ new WeakSet();
  var tableCellDiscoveryObserver = new MutationObserver((records) => {
    for (const record of records) {
      for (const addedNode of record.addedNodes) {
        if (addedNode instanceof Element) {
          prepareEditableTableCells(addedNode);
        }
      }
    }
  });
  var tableCellEditingWired = false;
  function editableTableCellFromEventTarget(target) {
    if (!(target instanceof Element) || target.closest(".mm-minimap-content") !== null) {
      return null;
    }
    const cell = target.closest("th.mm-editable-cell, td.mm-editable-cell");
    if (!(cell instanceof HTMLTableCellElement)) {
      return null;
    }
    return cell;
  }
  function prepareEditableTableCell(cell) {
    if (cell.closest(".mm-minimap-content") !== null) {
      return;
    }
    if (cell.getAttribute("contenteditable") === "plaintext-only" && !cell.hasAttribute("data-mm-cell-plaintext-fallback")) {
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
  function prepareEditableTableCells(root = document) {
    if (root instanceof HTMLTableCellElement && root.matches("th.mm-editable-cell, td.mm-editable-cell")) {
      prepareEditableTableCell(root);
    }
    root.querySelectorAll("th.mm-editable-cell, td.mm-editable-cell").forEach(prepareEditableTableCell);
  }
  function readTableCellCoordinate(cell, attributeName) {
    const raw = cell.getAttribute(attributeName);
    if (raw === null || raw.trim().length === 0) {
      return null;
    }
    const value = Number(raw);
    return Number.isInteger(value) && value >= 0 ? value : null;
  }
  function readEditableTableCellText(cell) {
    return cell.dataset.mmCellPlaintextFallback === "true" ? cell.innerText : cell.textContent ?? "";
  }
  function rawTableCellSource(cell) {
    return cell.getAttribute("data-mm-cell-raw");
  }
  function showRawTableCellSource(cell) {
    const raw = rawTableCellSource(cell);
    if (raw === null) {
      return null;
    }
    cell.textContent = raw;
    placeCaretAtEndOfTableCell(cell);
    return raw;
  }
  function placeCaretAtEndOfTableCell(cell) {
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
  function restoreRenderedTableCellContent(cell, state2) {
    cell.innerHTML = state2.stashedInnerHtml;
    if (document.activeElement === cell) {
      showRawTableCellSource(cell);
    }
    state2.lastSubmittedText = readEditableTableCellText(cell);
  }
  function enhanceSettledTableCell(cell) {
    const katex = hostWindow.katex;
    if (katex) {
      cell.querySelectorAll("[data-tex]").forEach((node) => {
        if (isTerminalMathState(node.dataset["mmMathRendered"])) {
          return;
        }
        try {
          katex.render(node.dataset.tex ?? node.getAttribute("data-tex") ?? "", node, {
            throwOnError: false,
            displayMode: node.classList.contains("math-display"),
            strict: "warn",
            trust: false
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
  function getOrCreateTableCellEditState(cell) {
    const existing = tableCellEditStates.get(cell);
    if (existing) {
      return existing;
    }
    const state2 = {
      stashedInnerHtml: cell.innerHTML,
      lastSubmittedText: null
    };
    tableCellEditStates.set(cell, state2);
    return state2;
  }
  function postTableCellEdit(cell) {
    const line = readTableCellCoordinate(cell, "data-mm-cell-line");
    const cellIndex = readTableCellCoordinate(cell, "data-mm-cell-index");
    if (line === null || cellIndex === null) {
      return false;
    }
    const text = readEditableTableCellText(cell);
    const state2 = getOrCreateTableCellEditState(cell);
    if (state2.lastSubmittedText === text) {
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
      renderId: currentDocumentRenderId
    });
    state2.lastSubmittedText = text;
    return true;
  }
  function sanitizePastedTableCellText(text) {
    return text.replace(/(?:\r\n?|\n)+/g, " ");
  }
  function insertPlainTextAtTableCellSelection(cell, text) {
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
  function findLiveEditableTableCell(line, cellIndex) {
    const cells = document.querySelectorAll("th.mm-editable-cell, td.mm-editable-cell");
    for (const cell of cells) {
      if (cell.closest(".mm-minimap-content") === null && readTableCellCoordinate(cell, "data-mm-cell-line") === line && readTableCellCoordinate(cell, "data-mm-cell-index") === cellIndex) {
        return cell;
      }
    }
    return null;
  }
  function handleTableCellUpdatedMessage(raw) {
    if (typeof raw !== "object" || raw === null) {
      return;
    }
    const message = raw;
    const { line, cellIndex, ok } = message;
    if (!Number.isInteger(line) || line < 0 || !Number.isInteger(cellIndex) || cellIndex < 0 || typeof ok !== "boolean") {
      return;
    }
    const cell = findLiveEditableTableCell(line, cellIndex);
    if (!cell) {
      return;
    }
    const state2 = getOrCreateTableCellEditState(cell);
    if (ok) {
      if (typeof message.text !== "string" || typeof message.key !== "string") {
        return;
      }
      if (typeof message.html === "string") {
        cell.innerHTML = message.html;
        if (cell.querySelector("*") === null) {
          cell.removeAttribute("data-mm-cell-raw");
        } else {
          cell.setAttribute("data-mm-cell-raw", message.text);
        }
        enhanceSettledTableCell(cell);
        state2.stashedInnerHtml = cell.innerHTML;
        if (document.activeElement === cell) {
          showRawTableCellSource(cell);
        }
        state2.lastSubmittedText = readEditableTableCellText(cell);
        cell.dataset.mmCellKey = message.key;
        return;
      }
      cell.textContent = message.text;
      cell.dataset.mmCellKey = message.key;
      state2.stashedInnerHtml = cell.innerHTML;
      state2.lastSubmittedText = readEditableTableCellText(cell);
      return;
    }
    if (message.reason === "busy") {
      state2.lastSubmittedText = null;
      return;
    }
    restoreRenderedTableCellContent(cell, state2);
  }
  function wireTableCellEditing() {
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
      const stashedInnerHtml = cell.innerHTML;
      showRawTableCellSource(cell);
      tableCellEditStates.set(cell, {
        stashedInnerHtml,
        // Seed the submit latch with the cell's CURRENT text (post-swap for a rich
        // cell) so an unmodified blur posts nothing: a no-op write would rewrite
        // the file on read-only interaction and re-pad the source, destroying
        // hand-aligned cell padding.
        lastSubmittedText: readEditableTableCellText(cell)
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
      if (!postTableCellEdit(cell) && rawTableCellSource(cell) !== null) {
        restoreRenderedTableCellContent(cell, getOrCreateTableCellEditState(cell));
      }
    }, true);
    document.addEventListener("beforeinput", (event) => {
      const cell = editableTableCellFromEventTarget(event.target);
      if (!cell || cell.dataset.mmCellPlaintextFallback !== "true") {
        return;
      }
      const blockedInput = event.inputType.startsWith("format") || event.inputType === "insertParagraph" || event.inputType === "insertLineBreak" || event.inputType === "insertHTML" || event.inputType === "insertFromPaste" || event.inputType === "insertFromDrop" || event.inputType === "insertOrderedList" || event.inputType === "insertUnorderedList";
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
  function __testPrepareEditableTableCellsForTesting(root = document) {
    prepareEditableTableCells(root);
  }
  function __testWireTableCellEditingForTesting() {
    wireTableCellEditing();
  }
  function wireLinks() {
    document.addEventListener("click", (event) => {
      const target = event.target instanceof Element ? event.target.closest("a[href]") : null;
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
  function wireTaskCheckboxes() {
    document.addEventListener("change", (event) => {
      const target = event.target;
      if (!(target instanceof HTMLInputElement) || !target.classList.contains("mm-task-checkbox")) {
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
      const key = target.getAttribute("data-task-key");
      postHostMessage({
        type: "task-toggle",
        line,
        checked: target.checked,
        key,
        // Currency stamp: reject a delayed task write when this host has since
        // revealed a different document with a colliding line/key.
        renderId: currentDocumentRenderId
      });
    });
  }
  function wireViewerInteraction() {
    document.addEventListener("pointerdown", (event) => {
      if (event.button === 0) {
        postHostMessage({ type: "viewer-interaction" });
      }
    }, true);
  }
  function wireWheelProxy() {
    document.addEventListener("wheel", (event) => {
      if (!wheelProxyEnabled) {
        return;
      }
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
  var MARKDOWN_EXTENSIONS = [".md", ".markdown", ".mdown", ".markdn"];
  var DROP_OVERLAY_ID = "mm-drop-overlay";
  var DROP_OVERLAY_TEXT = "Drop your Markdown file to open";
  var dropDragCounter = 0;
  function isFileDrag(event) {
    const types = event.dataTransfer?.types;
    if (!types) return false;
    for (let i = 0; i < types.length; i++) {
      if (types[i] === "Files") return true;
    }
    return false;
  }
  function isMarkdownFileName(name) {
    const lower = name.toLowerCase();
    return MARKDOWN_EXTENSIONS.some((ext) => lower.endsWith(ext));
  }
  function ensureDropOverlay() {
    const existing = document.getElementById(DROP_OVERLAY_ID);
    if (existing) return existing;
    const node = document.createElement("div");
    node.id = DROP_OVERLAY_ID;
    node.className = "mm-drop-overlay";
    node.textContent = DROP_OVERLAY_TEXT;
    (document.body ?? document.documentElement).appendChild(node);
    return node;
  }
  function setDropOverlayVisible(visible) {
    const node = ensureDropOverlay();
    if (visible) {
      node.setAttribute("data-visible", "true");
    } else {
      node.removeAttribute("data-visible");
    }
  }
  var resetHostShortcutsForModeSwitch;
  function wireHostShortcuts() {
    let editModeShortcutDown = false;
    let editModeShortcutResetTimer;
    const resetEditModeShortcut = () => {
      editModeShortcutDown = false;
      window.clearTimeout(editModeShortcutResetTimer);
    };
    resetHostShortcutsForModeSwitch = resetEditModeShortcut;
    const keepEditModeShortcutHeld = () => {
      editModeShortcutDown = true;
      window.clearTimeout(editModeShortcutResetTimer);
      editModeShortcutResetTimer = window.setTimeout(resetEditModeShortcut, 1e3);
    };
    const hostShortcuts = /* @__PURE__ */ new Set([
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
        const combo = (event.ctrlKey || event.metaKey ? "ctrl+" : "") + (event.shiftKey ? "shift+" : "") + (event.altKey ? "alt+" : "") + key;
        if (editableTableCellFromEventTarget(event.target) && (key === "escape" || combo === "ctrl+z" || combo === "ctrl+y")) {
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
        if (key === "e" || !event.ctrlKey && !event.metaKey) {
          resetEditModeShortcut();
        }
      },
      { capture: true }
    );
    window.addEventListener("blur", resetEditModeShortcut);
  }
  function wireFileDrop() {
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
          }
          return;
        }
      }
    });
  }
  function wireFindBar() {
    findBarController = createFindBar();
    window.addEventListener(
      "keydown",
      (event) => {
        const isFindCombo = (event.ctrlKey || event.metaKey) && !event.shiftKey && !event.altKey && event.key.toLowerCase() === "f";
        if (isFindCombo) {
          event.preventDefault();
          event.stopPropagation();
          findBarController?.toggle();
          return;
        }
        if (event.key === "Escape" && findBarController?.isOpen === true) {
          event.preventDefault();
          event.stopPropagation();
          findBarController.close();
        }
      },
      { capture: true }
    );
  }
  var contextMenuPending = false;
  function wireSaveAsPageChromeSuppress() {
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
  function applyPrintScaleToFit(printableWidthCssPx) {
    const readingColumnWidth = readDocumentMaxWidthFromCssModel();
    const basePaddingX = readRootPixelVariable("--mm-document-base-padding-x", 72);
    const readingContentWidth = Math.max(1, readingColumnWidth - 2 * basePaddingX);
    const globalScale = computeGlobalPrintScale(printableWidthCssPx, readingColumnWidth);
    const main = document.querySelector(LIVE_DOCUMENT_ROOT_SELECTOR);
    if (main) {
      main.style.setProperty(PRINT_DOC_SCALE_VAR, `${globalScale}`);
    }
    applyPrintFit(document, readingContentWidth);
  }
  function clearPrintScaleToFit() {
    const main = document.querySelector(LIVE_DOCUMENT_ROOT_SELECTOR);
    if (main) {
      main.style.removeProperty(PRINT_DOC_SCALE_VAR);
    }
    clearPrintFit(document);
  }
  function wirePrintScaleToFit() {
    const rendererWindow = window;
    rendererWindow.__mmApplyPrintFit = (pageContentWidthCssPx) => {
      const width = typeof pageContentWidthCssPx === "number" && Number.isFinite(pageContentWidthCssPx) && pageContentWidthCssPx > 0 ? pageContentWidthCssPx : DEFAULT_PRINT_PAGE_CONTENT_WIDTH_PX;
      applyPrintScaleToFit(width);
    };
    rendererWindow.__mmClearPrintFit = () => {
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
    const reportShellInitFailure = (reason) => {
      if (shellReadyPosted) {
        return;
      }
      const message = getShellInitFailureMessage(reason);
      const failure = {
        type: "shell-init-failed"
      };
      if (message !== void 0) {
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
    wireLinks();
    wireTaskCheckboxes();
    wireTableCellEditing();
    wireViewerInteraction();
    wireWheelProxy();
    wireFileDrop();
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
    const documentElement = document.querySelector(".mm-document");
    if (documentElement) {
      const resizeObserver = new ResizeObserver(() => {
        if (widthHandleDragging) {
          return;
        }
        reconcileMinimapWithDocumentHeight();
        queueMinimapRefreshAfterLayoutSettles();
        scheduleResizeReactions();
        invalidateSourceLineAnchors();
        const renderId = currentDocumentRenderId;
        window.requestAnimationFrame(() => postScroll(renderId, isMinimapPanningDrag()));
      });
      resizeObserver.observe(documentElement);
      resizeObserver.observe(document.body);
    }
    document.fonts?.ready.then(() => {
      queueMinimapRefreshAfterLayoutSettles();
      invalidateSourceLineAnchors();
    }).catch(() => void 0);
  });
  var queuePostScroll = createScrollCoalescer({
    postScroll: (renderId) => {
      const layoutState = postScroll(renderId, isMinimapPanningDrag());
      if (layoutState !== null) {
        queueMinimapViewportUpdate(layoutState);
      }
    },
    schedule: (cb) => {
      window.requestAnimationFrame(cb);
    }
  });
  document.addEventListener("scroll", () => {
    queuePostScroll(currentDocumentRenderId);
    if (shouldQueuePreviewSourceLinePost(viewerChromeEnabled)) {
      queuePreviewSourceLinePost();
    }
  }, { passive: true });
  hostWindow.chrome?.webview?.addEventListener?.("message", (event) => handleHostMessage(event.data));
  window.addEventListener("message", (event) => handleHostMessage(event.data));
  window.addEventListener("resize", () => {
    scheduleResizeReactions();
  });
  window.__mmPerfReport = getReport;
  window.__mmFpsSampler = getFpsSampler();
  window.__mmRendererState = {
    get initialVisibleReady() {
      return currentController?.initialVisibleReady ?? Promise.resolve();
    },
    get allMathRendered() {
      return currentController?.allMathRendered ?? Promise.resolve();
    }
  };
  window.__mmRendererLoad = (msg) => handleHostMessage(msg);
  var fullRenderBarrierFailureForTesting = null;
  function getMermaidLifecycleSnapshotForTesting() {
    return {
      documentIdentity,
      owner: mermaidLifecycleState.owner,
      retainedErrorCount: mermaidLifecycleState.owner === "terminal" ? mermaidLifecycleState.mermaidErrorCount : null,
      activeRenderCount: activeMermaidRenderCalls.size,
      generation: mermaidRenderGeneration,
      observerPresent: mermaidLazyObserver !== null,
      cacheResumeScheduled: mermaidCacheResumeTimer !== void 0,
      themeRefreshScheduled: themeMermaidRefreshTimer !== void 0
    };
  }
  function setFullRenderBarrierFailureForTesting(reason) {
    fullRenderBarrierFailureForTesting = reason;
  }
})();
