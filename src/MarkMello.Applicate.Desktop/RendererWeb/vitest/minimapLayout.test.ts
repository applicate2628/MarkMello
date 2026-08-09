import { describe, expect, it } from "vitest";
import { calculateMinimapViewportLayout } from "../src/minimapLayout";

describe("calculateMinimapViewportLayout", () => {
  it("uses uniform scale so minimap text keeps document proportions", () => {
    const layout = calculateMinimapViewportLayout({
      minimapWidth: 136,
      minimapHeight: 600,
      documentWidth: 820,
      documentHeight: 20000,
      viewportHeight: 900,
      scrollTop: 1000
    });

    expect(layout).not.toBeNull();
    expect(layout!.contentWidth).toBe(820);
    expect(layout!.scale).toBe(136 / 820);
    expect(layout!.transform).toBe(`translateY(${layout!.contentTranslateY}px) scale(${136 / 820})`);
    expect(layout!.contentTranslateY).toBeLessThan(0);
  });

  it("maps viewport overlay through uniform scale and vertical translation", () => {
    const layout = calculateMinimapViewportLayout({
      minimapWidth: 136,
      minimapHeight: 600,
      documentWidth: 820,
      documentHeight: 20000,
      viewportHeight: 900,
      scrollTop: 1000
    });

    expect(layout).not.toBeNull();
    expect(layout!.thumbHeight).toBe(900 * (136 / 820));
    expect(layout!.thumbTop).toBeGreaterThan(0);
    expect(layout!.thumbTop).toBeLessThan(600 - layout!.thumbHeight);
  });

  it("keeps minimum viewport overlay height for very long documents", () => {
    const layout = calculateMinimapViewportLayout({
      minimapWidth: 136,
      minimapHeight: 600,
      documentWidth: 820,
      documentHeight: 120000,
      viewportHeight: 20,
      scrollTop: 0
    });

    expect(layout).not.toBeNull();
    expect(layout!.thumbHeight).toBe(22);
  });

  it("does not translate content when scaled document fits minimap height", () => {
    const layout = calculateMinimapViewportLayout({
      minimapWidth: 136,
      minimapHeight: 600,
      documentWidth: 820,
      documentHeight: 1200,
      viewportHeight: 900,
      scrollTop: 100
    });

    expect(layout).not.toBeNull();
    expect(layout!.contentTranslateY).toBe(0);
    expect(layout!.thumbTop).toBe(100 * (136 / 820));
  });
});

// `thumbSlope` is the true slope d(thumbTop)/d(scrollTop) of the UNCLAMPED forward
// map, and the quantity drag-to-pan inverts to keep the grabbed point under the
// cursor. Per the contract on `MinimapViewportLayout.thumbSlope`:
//
//   rawThumbTop       = scrollTop*scale + contentTranslateY
//   contentTranslateY = -(scrollTop/maximumScrollTop) * overflowHeight
//   => thumbSlope     = scale - overflowHeight/maximumScrollTop     (NOT `scale`)
//
// Every expectation below is derived by hand from that relation, never from the
// function's own output.
describe("calculateMinimapViewportLayout thumbSlope", () => {
  // Derivation:
  //   scale            = min(1, 100/1000)      = 0.1
  //   projectedHeight  = 10000 * 0.1           = 1000
  //   maximumScrollTop = max(0, 10000 - 2000)  = 8000
  //   overflowHeight   = max(0, 1000 - 400)    = 600
  //   thumbSlope       = 0.1 - 600/8000        = 0.025
  // scale (0.1) and thumbSlope (0.025) differ by 4x, so this case cannot pass for
  // an implementation that returns `scale` — the mistake the contract warns about.
  // overflowHeight (600) is deliberately kept distinct from minimapHeight (400) so
  // the expected value pins the right height rather than passing by coincidence.
  it("is scale minus overflowHeight/maximumScrollTop, not scale, when content overflows the minimap", () => {
    const layout = calculateMinimapViewportLayout({
      minimapWidth: 100,
      minimapHeight: 400,
      documentWidth: 1000,
      documentHeight: 10000,
      viewportHeight: 2000,
      scrollTop: 2000
    });

    expect(layout).not.toBeNull();
    expect(layout!.scale).toBeCloseTo(0.1, 12);
    expect(layout!.thumbSlope).toBeCloseTo(0.025, 12);
    // The whole point of the field: here it is NOT the scale.
    expect(layout!.thumbSlope).not.toBeCloseTo(layout!.scale, 6);
  });

  // Independent cross-check of the documented claim: thumbSlope must equal the
  // MEASURED slope of thumbTop over scrollTop, not merely restate the formula.
  // Same geometry as above, where thumbTravel = 200 and rawThumbTop spans 50..150
  // across these two samples, so both lie strictly inside the clamp and
  // thumbTop === rawThumbTop.
  it("equals the measured d(thumbTop)/d(scrollTop) across the unclamped range", () => {
    const geometry = {
      minimapWidth: 100,
      minimapHeight: 400,
      documentWidth: 1000,
      documentHeight: 10000,
      viewportHeight: 2000
    };
    const lower = calculateMinimapViewportLayout({ ...geometry, scrollTop: 2000 });
    const upper = calculateMinimapViewportLayout({ ...geometry, scrollTop: 6000 });

    expect(lower).not.toBeNull();
    expect(upper).not.toBeNull();
    // A clamped sample would make the finite difference meaningless, so pin that
    // both samples really are inside the travel range before differencing them.
    expect(lower!.thumbTop).toBeGreaterThan(0);
    expect(upper!.thumbTop).toBeLessThan(upper!.thumbTravel);

    const measuredSlope = (upper!.thumbTop - lower!.thumbTop) / (6000 - 2000);
    expect(measuredSlope).toBeCloseTo(0.025, 12);
    expect(lower!.thumbSlope).toBeCloseTo(measuredSlope, 12);
  });

  // Derivation:
  //   scale            = min(1, 100/1000)     = 0.1
  //   projectedHeight  = 5000 * 0.1           = 500
  //   overflowHeight   = max(0, 500 - 600)    = 0      (scaled document fits)
  //   maximumScrollTop = max(0, 5000 - 1000)  = 4000   (still > 0)
  //   thumbSlope       = 0.1 - 0/4000         = 0.1    = scale
  it("collapses to scale when the scaled document fits the minimap height", () => {
    const layout = calculateMinimapViewportLayout({
      minimapWidth: 100,
      minimapHeight: 600,
      documentWidth: 1000,
      documentHeight: 5000,
      viewportHeight: 1000,
      scrollTop: 500
    });

    expect(layout).not.toBeNull();
    expect(layout!.contentTranslateY).toBe(0);
    expect(layout!.thumbSlope).toBe(0.1);
    expect(layout!.thumbSlope).toBe(layout!.scale);
  });

  // maximumScrollTop === 0 is the division guard. Without it the expression is
  // 0/0 = NaN when nothing overflows and scale - n/0 = -Infinity when it does;
  // either would propagate into drag-to-pan as a non-finite scroll target.
  it("returns scale without dividing when the document cannot scroll", () => {
    // documentHeight (800) <= viewportHeight (1000) => maximumScrollTop = 0, and
    // overflowHeight = max(0, 800*0.25 - 600) = 0, so unguarded this is 0/0 = NaN.
    const unscrollable = calculateMinimapViewportLayout({
      minimapWidth: 100,
      minimapHeight: 600,
      documentWidth: 400,
      documentHeight: 800,
      viewportHeight: 1000,
      scrollTop: 0
    });

    expect(unscrollable).not.toBeNull();
    expect(Number.isFinite(unscrollable!.thumbSlope)).toBe(true);
    expect(unscrollable!.thumbSlope).toBe(0.25);
    expect(unscrollable!.thumbSlope).toBe(unscrollable!.scale);

    // maximumScrollTop = 0 while overflowHeight = max(0, 1000 - 600) = 400 > 0, so
    // the unguarded expression would be 1 - 400/0 = -Infinity.
    const unscrollableWithOverflow = calculateMinimapViewportLayout({
      minimapWidth: 1000,
      minimapHeight: 600,
      documentWidth: 1000,
      documentHeight: 1000,
      viewportHeight: 1000,
      scrollTop: 0
    });

    expect(unscrollableWithOverflow).not.toBeNull();
    expect(Number.isFinite(unscrollableWithOverflow!.thumbSlope)).toBe(true);
    expect(unscrollableWithOverflow!.thumbSlope).toBe(1);
  });
});

// The minimap drag pins BOTH surfaces itself, because the scroll-driven
// updateMinimapViewport that would normally write them is suppressed for the whole
// gesture (269cc51). The indicator pin has existed since 250bd01; the content pin
// is its missing twin, and these tests are the contract that keeps the twin exact.
//
// The pin must be computable from CACHED constants plus the cursor alone — it may
// not re-run the layout, because re-running it is exactly the per-frame work the
// suppression exists to avoid.
describe("drag-time content pin", () => {
  // From minimapLayout's own forward map: rawThumbTop = scrollTop*scale +
  // contentTranslateY. The drag knows where it wants the indicator (desiredThumbTop,
  // straight from the cursor) and derives cloneY = desiredThumbTop/thumbSlope. Solve
  // the forward map for contentTranslateY at that same point and the pin falls out
  // with no division and no layout call. The clamp reproduces the scrollProgress
  // clamp inside calculateMinimapViewportLayout.
  const pinnedContentTranslateY = (
    desiredThumbTop: number,
    cloneY: number,
    scale: number,
    overflowHeight: number
  ): number => Math.max(-overflowHeight, Math.min(0, desiredThumbTop - cloneY * scale));

  // Every geometry is a real one. The first is the operator's own, read off the
  // 2026-08-08 CDP drag run; the rest are the regimes that break naive variants.
  // The two referenced individually below are named, so no test indexes the array —
  // under noUncheckedIndexedAccess an indexed read is possibly-undefined, and spreading
  // that makes every property optional, which fails the layout input's contract.
  const OPERATOR_GEOMETRY = {
    minimapWidth: 136,
    minimapHeight: 1107,
    documentWidth: 1334.03,
    documentHeight: 34021,
    viewportHeight: 1235
  };

  // Projected content is shorter than the minimap window, so it never pans.
  const FITTING_GEOMETRY = {
    minimapWidth: 80,
    minimapHeight: 300,
    documentWidth: 720,
    documentHeight: 2400,
    viewportHeight: 600
  };

  const GEOMETRIES = [
    {
      name: "operator's measured geometry (2026-08-08 drag run A)",
      ...OPERATOR_GEOMETRY
    },
    {
      // viewportHeight*scale falls under DEFAULT_MINIMUM_THUMB_HEIGHT, so thumbTravel
      // is capped by maximumClampedThumbTop (1085) rather than maximumRawThumbTop
      // (1100.88). This is the ONLY regime that catches a pin fed the CLAMPED indicator
      // top instead of the raw desired one — measured worst error 13.1 px, and it bites
      // in a narrow band near the bottom of the track, which is why the sweep below is
      // fine-grained. The operator's own geometry has all three caps equal and shows
      // exactly 0.000 px, so it cannot catch this on its own.
      name: "minimum-thumb-height floor (the two thumb caps disagree)",
      minimapWidth: 136,
      minimapHeight: 1107,
      documentWidth: 1334.03,
      documentHeight: 120000,
      viewportHeight: 60
    },
    {
      name: "projection fits the window (overflowHeight is zero)",
      ...FITTING_GEOMETRY
    }
  ];

  for (const geometry of GEOMETRIES) {
    it(`pins content exactly as the canonical layout would — ${geometry.name}`, () => {
      const atRest = calculateMinimapViewportLayout({ ...geometry, scrollTop: 0 });
      expect(atRest).not.toBeNull();

      const { scale, thumbSlope, overflowHeight } = atRest!;
      const maximumCloneScroll = Math.max(0, geometry.documentHeight - geometry.viewportHeight);

      // Sweep the whole track, and overshoot both ends: a drag hands in a raw cursor
      // position, so out-of-range input is normal, not exceptional. The step is fine
      // because the clamped-top defect lives in a narrow band near the bottom — a
      // 40-step sweep steps straight over it and reports a false pass.
      for (let step = -40; step <= 440; step += 1) {
        const cloneY = (maximumCloneScroll * step) / 400;
        const desiredThumbTop = cloneY * thumbSlope;

        const canonical = calculateMinimapViewportLayout({ ...geometry, scrollTop: cloneY });
        expect(canonical).not.toBeNull();

        expect(pinnedContentTranslateY(desiredThumbTop, cloneY, scale, overflowHeight))
          .toBeCloseTo(canonical!.contentTranslateY, 9);
      }
    });
  }

  it("rejects a pin computed from DOCUMENT-space scroll progress", () => {
    // The trap this test exists to keep shut. overflowHeight is derived from the
    // CLONE's height; pairing it with progress measured against the live document's
    // scrollHeight only agrees while the two happen to be equal. They are equal once
    // the document has settled — and NOT equal in the window right after open, where
    // content-visibility is still estimating block heights. Measured on this corpus:
    // 37090 at grab versus 34021 once settled, with an unchanged block count.
    const geometry = OPERATOR_GEOMETRY;
    const layout = calculateMinimapViewportLayout({ ...geometry, scrollTop: 0 })!;
    const unsettledDocumentHeight = 37090;

    // Drag all the way to the bottom of the clone. The two forms agree at the top and
    // diverge most here, so the midpoint would have hidden the whole defect.
    const cloneY = geometry.documentHeight - geometry.viewportHeight;

    const canonical = calculateMinimapViewportLayout({ ...geometry, scrollTop: cloneY })!;
    const clonePin = pinnedContentTranslateY(
      cloneY * layout.thumbSlope, cloneY, layout.scale, layout.overflowHeight);
    const documentSpacePin =
      -(cloneY / (unsettledDocumentHeight - geometry.viewportHeight)) * layout.overflowHeight;

    // The clone-space pin is exact wherever the drag puts it.
    expect(clonePin).toBeCloseTo(canonical.contentTranslateY, 9);
    expect(clonePin).toBeCloseTo(-layout.overflowHeight, 9);

    // The document-space form, fed the same physical position, lands 202 px short —
    // 18% of the minimap's own height, and it never reaches the bottom at all.
    expect(Math.abs(documentSpacePin - clonePin)).toBeGreaterThan(200);
    expect(documentSpacePin).toBeGreaterThan(-layout.overflowHeight);
  });

  it("returns the pan range the drag needs, and it is zero when nothing pans", () => {
    const pans = calculateMinimapViewportLayout({ ...OPERATOR_GEOMETRY, scrollTop: 0 })!;
    expect(pans.overflowHeight).toBeCloseTo(
      OPERATOR_GEOMETRY.documentHeight * pans.scale - OPERATOR_GEOMETRY.minimapHeight, 9);
    expect(pans.overflowHeight).toBeGreaterThan(0);

    // Fully scrolled, the content sits at exactly -overflowHeight.
    const atBottom = calculateMinimapViewportLayout({
      ...OPERATOR_GEOMETRY,
      scrollTop: OPERATOR_GEOMETRY.documentHeight - OPERATOR_GEOMETRY.viewportHeight
    })!;
    expect(atBottom.contentTranslateY).toBeCloseTo(-pans.overflowHeight, 9);

    const fits = calculateMinimapViewportLayout({ ...FITTING_GEOMETRY, scrollTop: 0 })!;
    expect(fits.overflowHeight).toBe(0);
  });
});
