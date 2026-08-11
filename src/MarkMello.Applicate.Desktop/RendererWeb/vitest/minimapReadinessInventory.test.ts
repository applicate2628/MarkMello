import { readFileSync } from "node:fs";
import { describe, expect, it } from "vitest";

// The readiness contract's two unstated premises, enforced instead of remembered.
// Same shape and intent as liveBlockSelectorInvariant.test.ts: inventory guards, not
// behaviour guards. They fail on ANY change to the populations below, including a
// legitimate one — that failure IS the review moment, and the fix for a legitimate
// addition is to record it here with its decision written down.
//
// PREMISE 1 — TOTALITY OF THE LAYOUT EDGE. The ResizeObserver on main.mm-document is
// the contract's layout owner, and it is total over producers only because
// main.mm-document is the ONLY in-flow child of <body>: every other body child is out
// of flow and so contributes nothing to root.scrollHeight. A seventh body child that
// is in flow would silently falsify that, and the minimap's height edge would start
// missing producers again.
//
// This inventory is taken from the APPEND SITES, not from the stylesheet. Two of the
// six children are positioned out of flow by INLINE style and carry no CSS rule at
// all, so a CSS-side grep — the natural way to look for this — structurally cannot
// find them and would "prove" totality over four of six. That is the exact shape of
// negative conclusion the repository's rule #0 forbids treating as proof.
//
// PREMISE 2 — ONE SPELLING PER PRODUCER. The unrealized-block predicate is DERIVED
// from the warm-up's own marker rather than reported by it, which is what stops a
// producer from forgetting to report. The price is that the producer must not be able
// to change its marker without the derivation noticing.
//
// Ambient inputs: none. Pure synchronous reads of committed source text — no clock,
// locale, timezone, randomness, network, filesystem ordering or parallel scheduling
// participates, so no pinning is applicable.

const RENDERER_TS = "RendererWeb/src/renderer.ts";
const FIND_BAR_TS = "RendererWeb/src/findBar.ts";
const RENDERER_CSS = "RendererWeb/assets/renderer.css";
const SHELL_TEMPLATE = "Rendering/ApplicateHtmlDocumentTemplate.cs";

function read(file: string): string {
  return readFileSync(file, "utf8");
}

function codeOnly(source: string): string {
  return source
    .split("\n")
    .filter((line) => {
      const trimmed = line.trim();
      return !(trimmed.startsWith("//") || trimmed.startsWith("*") || trimmed.startsWith("/*"));
    })
    .join("\n");
}

// Keyed on the RECEIVER mentioning document.body, not on a literal `document.body.`
// prefix. That distinction is not cosmetic: the drop overlay mounts through
// `(document.body ?? document.documentElement).appendChild(...)`, which a
// prefix-anchored search structurally cannot find — the same shape of blind spot that
// made a stylesheet-side search "prove" a totality it could not see. Each entry is
// `<receiver> -> <argument>` so a new receiver shape is itself a review moment.
function bodyMountsIn(file: string): string[] {
  const source = codeOnly(read(file));
  return Array.from(
    source.matchAll(
      /([^\n;]*document\.body[^\n;]*?)\.(?:append|appendChild|prepend|insertBefore|replaceChildren)\(([^),]*)/g,
    ),
    (match) => `${(match[1] ?? "").trim()} -> ${(match[2] ?? "").trim()}`,
  );
}

describe("minimap readiness contract inventory", () => {
  // Every way a node can become a child of <body> at runtime, with the out-of-flow
  // decision for each. A new entry here is a new candidate contributor to
  // root.scrollHeight and must be shown out of flow before the layout edge can still
  // be called total.
  it("pins every runtime <body> child and how each is taken out of flow", () => {
    expect(bodyMountsIn(RENDERER_TS)).toEqual([
      // .mm-mode-reveal-shield — out of flow by INLINE style, no CSS rule exists.
      "document.body -> modeRevealShield",
      // .mm-document-reveal-shield — out of flow by INLINE style, no CSS rule exists.
      "document.body -> documentRevealShield",
      // .mm-width-handle — out of flow by the CSS rule asserted below.
      "document.body -> widthHandleRoot",
      // aside.mm-minimap — out of flow by the CSS rule asserted below. Its clone of
      // main.mm-document lives INSIDE it, which is why the c-v rule is body-scoped.
      "document.body -> minimapRoot",
      // #mm-drop-overlay — out of flow by the CSS rule asserted below. Note the
      // receiver: this is the site a `document.body.`-prefixed search cannot see.
      "(document.body ?? document.documentElement) -> node",
    ]);

    expect(bodyMountsIn(FIND_BAR_TS)).toEqual([
      // .mm-find-bar, first open — out of flow by the CSS rule asserted below.
      "document.body -> state.bar",
      // .mm-find-bar, re-open after close detached it. Same node, same rule.
      "document.body -> state.bar",
    ]);
  });

  // The two shields the CSS grep cannot see. Their position is set in TypeScript, and
  // the stylesheet must stay silent about them — if a rule ever appears, the inline
  // assignment stops being the whole story and this inventory's evidence is stale.
  it("pins the two reveal shields as inline-positioned with no stylesheet rule", () => {
    const renderer = codeOnly(read(RENDERER_TS));
    expect(renderer).toContain('modeRevealShield.style.position = "fixed";');
    expect(renderer).toContain('documentRevealShield.style.position = "fixed";');
    expect(read(RENDERER_CSS)).not.toMatch(/reveal-shield/);
  });

  // The four chrome children whose out-of-flow decision does live in CSS.
  it("pins the stylesheet rule that takes each remaining <body> child out of flow", () => {
    const css = read(RENDERER_CSS);
    for (const selector of [".mm-width-handle", ".mm-minimap", ".mm-find-bar", ".mm-drop-overlay"]) {
      const rule = new RegExp(`\\n\\${selector} \\{\\n  position: fixed;`);
      expect(css, `${selector} must be position:fixed`).toMatch(rule);
    }
  });

  // The static side of the same inventory: the shell emits exactly one <body> child,
  // and it is the in-flow one the observer watches.
  it("pins the shell template's only <body> child as main.mm-document", () => {
    const template = read(SHELL_TEMPLATE);
    const bodyChildren = Array.from(
      template.matchAll(/<body>\s*\n\s*<([a-z]+)([^>]*)>/g),
      (match) => `${match[1]}${/class="mm-document"/.test(match[2] ?? "") ? ".mm-document" : ""}`,
    );
    // Two shells — the full-body template and the empty per-document one.
    expect(bodyChildren).toEqual(["main.mm-document", "main.mm-document"]);
  });

  // One spelling per producer. The derivation reads the warm-up's own marker; a
  // producer that changes its marker must not be able to leave the derivation reading
  // a class nobody sets.
  it("pins the unrealized-block predicate to a single spelling across producer and consumer", () => {
    const renderer = codeOnly(read(RENDERER_TS));
    const spellings = Array.from(
      renderer.matchAll(/"body > main\.mm-document > \*:not\(\.mm-warmed\)"/g),
      (match) => match[0],
    );
    // waitForDocumentWarmup (the promise seam), warmupSlice (the producer's own
    // sweep), and UNREALIZED_BLOCK_SELECTOR (the readiness derivation). Three, all
    // identical.
    expect(spellings).toHaveLength(3);
    expect(renderer).toContain(
      'const UNREALIZED_BLOCK_SELECTOR = "body > main.mm-document > *:not(.mm-warmed)";',
    );
  });

  // POINT 2 OF THE CONTRACT, held where no runtime test can hold it. On the deferred
  // path minimapSourceReady is already false (isMinimapRefusalProvisional requires it),
  // so reinstating that assignment is behaviourally invisible — which is exactly why
  // the guard has to be structural. Both state writes must stay inside the branch.
  it("pins the deferred-refusal guard around both state writes in refreshMinimapContent", () => {
    const renderer = codeOnly(read(RENDERER_TS));
    const guarded = renderer.match(
      /if \(!buildDecision\.deferred\) \{\n(?<body>(?:.*\n)*?)\s*\}\n\s*minimapContent\.replaceChildren\(\);/,
    );
    expect(guarded, "the deferred guard must precede the content clear").not.toBeNull();
    const body = guarded!.groups?.["body"] ?? "";
    expect(body).toContain("minimapSourceReady = false;");
    expect(body).toContain("minimapDocumentHeight = buildDecision.documentHeight;");
    // The clear itself is deliberately OUTSIDE the guard: after
    // resetModuleGlobalsForLoadDocument, minimapContent can still hold the previous
    // document's clone while minimapSourceReady is already false.
    expect(body).not.toContain("replaceChildren");
  });

  // The readiness read must stay on the refusal side. If it ever migrates above the
  // two height comparisons, a document whose placeholder estimate already clears the
  // viewport stops building until the warm-up finishes — the only-forward regression
  // this design exists to avoid.
  it("pins the readiness read to the refusal side of both height comparisons", () => {
    const renderer = codeOnly(read(RENDERER_TS));
    const decider = renderer.slice(
      renderer.indexOf("function shouldBuildDetailedMinimapContent("),
      renderer.indexOf("function isPolicyHeavyMinimapHeight("),
    );
    expect(decider).not.toBe("");
    const notScrollable = decider.indexOf("viewportHeight <= 0 || documentHeight <= viewportHeight");
    const autoHeavy = decider.indexOf("documentHeight > minimapPolicy.maxDetailedDocumentHeight");
    const provisionalCalls = Array.from(
      decider.matchAll(/isMinimapRefusalProvisional\(\)/g),
      (match) => match.index ?? -1,
    );
    expect(notScrollable).toBeGreaterThan(0);
    expect(autoHeavy).toBeGreaterThan(notScrollable);
    // Exactly two calls, one inside each refusal branch, both AFTER their comparison.
    expect(provisionalCalls).toHaveLength(2);
    expect(provisionalCalls[0]).toBeGreaterThan(notScrollable);
    expect(provisionalCalls[1]).toBeGreaterThan(autoHeavy);
  });

  // The value half must not add a geometry read above the width-drag gate. The
  // observer's own comment records why that gate exists; the sink call has to sit
  // below it.
  it("pins the height sink below the widthHandleDragging gate in the layout observer", () => {
    const renderer = codeOnly(read(RENDERER_TS));
    const observer = renderer.slice(renderer.indexOf("new ResizeObserver("));
    const gate = observer.indexOf("if (widthHandleDragging) {");
    const sink = observer.indexOf("reconcileMinimapWithDocumentHeight();");
    expect(gate).toBeGreaterThan(-1);
    expect(sink).toBeGreaterThan(gate);
  });
});
