import type { PostedMinimapState } from "./minimapState";

type MinimapElementStyle = {
  width: string;
  transform: string;
};

type MinimapViewportStyle = {
  height: string;
  transform: string;
};

export type CachedMinimapSnapshot = {
  content: DocumentFragment;
  // Adoption is ONE-SHOT, and this is what makes that checkable. `content` holds the
  // only copy of the clone tree; `restoreMinimapSnapshot` moves those children into the
  // live mount and leaves the fragment empty. A second adopt would therefore install
  // NOTHING and report it as success — a blank minimap with no error anywhere. The flag
  // turns that into a throw at the exact call that broke the contract.
  consumed: boolean;
  documentHeight: number;
  lastPostedState: PostedMinimapState;
  contentStyle: MinimapElementStyle;
  viewportStyle: MinimapViewportStyle;
};

export type RestoredMinimapSnapshot = {
  contentNodeCount: number;
  documentHeight: number;
  lastPostedState: PostedMinimapState;
};

// EXTRACT, not copy — and the name says so because the postcondition is destructive:
// ON RETURN, `input.minimapContent` IS EMPTY. The nodes are MOVED into the snapshot
// fragment rather than deep-copied into it.
//
// The copy is what this removes. The mount holds a full structural clone of the
// document (~121k elements on the measured heavy document); deep-cloning it a second
// time on the switch-away path, only to discard the original in the same burst, was the
// larger half of the layout invalidation charged to a tab switch — 147k layout objects
// removed per switch, against a clone whose ONLY consumer is the snapshot.
//
// The move is safe for the same reason the document body's is: this is the identical
// contract `preserveCurrentProcessedDocument` (renderer.ts) already uses one statement
// earlier for `main.mm-document` — empty it into a fragment on the way out, refill it
// unconditionally on the way in. `applyLoadDocument` (loadDocument.ts) reaches
// `ensureChromeNodes` on every path that gets this far, and `ensureChromeNodes` writes
// the mount wholesale either way: `restoreCachedMinimapContent` adopts this snapshot
// back, or `refreshMinimapContent("A")` rebuilds from the incoming document. Neither
// reads what was there before, so the emptied window is never observed.
export function extractMinimapSnapshot(input: {
  ownerDocument: Document;
  minimapContent: HTMLElement | null;
  minimapViewport: HTMLElement | null;
  documentHeight: number;
  lastPostedState: PostedMinimapState;
}): CachedMinimapSnapshot | null {
  if (!input.minimapContent || input.minimapContent.childNodes.length === 0) {
    return null;
  }

  // Materialized BEFORE the move: `childNodes` is live, so appending straight from it
  // would walk a list the append is mutating.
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
      transform: input.minimapContent.style.transform,
    },
    viewportStyle: {
      height: input.minimapViewport?.style.height ?? "",
      transform: input.minimapViewport?.style.transform ?? "",
    },
  };
}

export function restoreMinimapSnapshot(
  snapshot: CachedMinimapSnapshot,
  input: {
    minimapContent: HTMLElement | null;
    minimapViewport: HTMLElement | null;
  }
): RestoredMinimapSnapshot | null {
  // Checked before the mount, deliberately: this asserts the SNAPSHOT's state, and a
  // missing mount is an unrelated condition that must not be able to mask it.
  if (snapshot.consumed) {
    throw new Error("restoreMinimapSnapshot: snapshot already adopted — its content fragment is empty.");
  }

  if (!input.minimapContent) {
    return null;
  }

  // ADOPT: `replaceChildren` MOVES the fragment's children into the mount, leaving
  // `snapshot.content` empty. Hence both lines below, in this order and no other:
  //
  //   * the count is read BEFORE the write. Read afterwards it would be 0 — and 0 is a
  //     plausible-looking number that flows straight into the mm-minimap-cache-hit mark,
  //     so the failure would be silent in exactly the diagnostics meant to catch it.
  //   * `consumed` is set BEFORE the write, so a write that throws part-way still leaves
  //     a half-emptied fragment marked unusable rather than inviting a second adopt.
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
    lastPostedState: { ...snapshot.lastPostedState },
  };
}
