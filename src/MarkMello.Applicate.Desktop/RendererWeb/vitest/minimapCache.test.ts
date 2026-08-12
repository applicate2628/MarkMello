import { describe, expect, it } from "vitest";
import {
  extractMinimapSnapshot,
  restoreMinimapSnapshot,
  type CachedMinimapSnapshot
} from "../src/minimapCache";

// The contract under test is MOVE, not copy. The minimap mount holds a full structural
// clone of the document, and deep-cloning it a second time on every switch-away was the
// cost this pair exists to remove. Everything below is written so that a silent
// regression to copying — in either direction — fails a named assertion rather than
// merely getting slower.
describe("minimap cache", () => {
  const LAST_POSTED_STATE = { hasPosted: true, visible: true, reservedWidth: 168 } as const;

  function mountMinimap(): { content: HTMLElement; viewport: HTMLElement } {
    document.body.innerHTML = `
      <main class="mm-document"><h1>source after switch</h1></main>
      <aside class="mm-minimap">
        <div class="mm-minimap-content" style="width: 120px; transform: scale(0.2);"><section data-minimap-copy="cached">cached minimap tree</section><section data-minimap-copy="second">second block</section><section data-minimap-copy="third">third block</section></div>
        <div class="mm-minimap-viewport" style="height: 44px; transform: translateY(12px);"></div>
      </aside>
    `;

    return {
      content: document.querySelector<HTMLElement>(".mm-minimap-content")!,
      viewport: document.querySelector<HTMLElement>(".mm-minimap-viewport")!,
    };
  }

  function extract(mount: { content: HTMLElement | null; viewport: HTMLElement | null }): CachedMinimapSnapshot | null {
    return extractMinimapSnapshot({
      ownerDocument: document,
      minimapContent: mount.content,
      minimapViewport: mount.viewport,
      documentHeight: 1234,
      lastPostedState: { ...LAST_POSTED_STATE },
    });
  }

  it("extracts rendered minimap content by MOVING it, emptying the live mount", () => {
    const mount = mountMinimap();

    const snapshot = extract(mount);

    expect(snapshot).not.toBeNull();
    // The postcondition that names the function. Under the old deep-copy this was 3.
    expect(mount.content.childNodes.length).toBe(0);
    expect(snapshot!.content.childNodes.length).toBe(3);
    expect(snapshot!.consumed).toBe(false);
  });

  it("adopts the very same nodes into the restore mount rather than copying them", () => {
    const mount = mountMinimap();
    const originalNodes = Array.from(mount.content.childNodes);

    const snapshot = extract(mount)!;

    // Nothing may re-read the live document between extract and restore.
    document.querySelector<HTMLElement>(".mm-document")!.innerHTML = "<h1>new source must not be cloned</h1>";

    const restoredContent = document.createElement("div");
    const restoredViewport = document.createElement("div");
    const restored = restoreMinimapSnapshot(snapshot, {
      minimapContent: restoredContent,
      minimapViewport: restoredViewport,
    });

    // IDENTITY, not equality: these must be the same three node objects that were
    // mounted before the switch. A structural deep copy would satisfy every textual
    // assertion below and fail exactly here.
    expect(restoredContent.childNodes.length).toBe(3);
    expect(restoredContent.firstChild).toBe(originalNodes[0]);
    expect(restoredContent.childNodes[1]).toBe(originalNodes[1]);
    expect(restoredContent.lastChild).toBe(originalNodes[2]);

    expect(restored).toEqual({
      contentNodeCount: 3,
      documentHeight: 1234,
      lastPostedState: { hasPosted: true, visible: true, reservedWidth: 168 },
    });
    expect(restoredContent.querySelector("[data-minimap-copy='cached']")).not.toBeNull();
    expect(restoredContent.textContent).toContain("cached minimap tree");
    expect(restoredContent.textContent).not.toContain("new source must not be cloned");
    expect(restoredContent.style.width).toBe("120px");
    expect(restoredContent.style.transform).toBe("scale(0.2)");
    expect(restoredViewport.style.height).toBe("44px");
    expect(restoredViewport.style.transform).toBe("translateY(12px)");
  });

  it("reports the true node count even though adoption empties the snapshot fragment", () => {
    const mount = mountMinimap();
    const snapshot = extract(mount)!;

    const restoredContent = document.createElement("div");
    const restored = restoreMinimapSnapshot(snapshot, {
      minimapContent: restoredContent,
      minimapViewport: document.createElement("div"),
    });

    // Read after the write, this number is 0 — a plausible-looking value that flows
    // straight into the mm-minimap-cache-hit diagnostic. It must be the count that was
    // actually adopted.
    expect(restored?.contentNodeCount).toBe(3);
    expect(restoredContent.childNodes.length).toBe(3);
    // The fragment really is emptied by adoption; that is why the read order matters.
    expect(snapshot.content.childNodes.length).toBe(0);
    expect(snapshot.consumed).toBe(true);
  });

  it("throws on a second adopt instead of silently installing an empty minimap", () => {
    const mount = mountMinimap();
    const snapshot = extract(mount)!;

    const firstContent = document.createElement("div");
    restoreMinimapSnapshot(snapshot, {
      minimapContent: firstContent,
      minimapViewport: document.createElement("div"),
    });
    expect(firstContent.childNodes.length).toBe(3);

    const secondContent = document.createElement("div");
    secondContent.appendChild(document.createElement("span"));
    expect(() => restoreMinimapSnapshot(snapshot, {
      minimapContent: secondContent,
      minimapViewport: document.createElement("div"),
    })).toThrow(/already adopted/);
    // And it threw BEFORE writing, so the second mount is untouched rather than blanked.
    expect(secondContent.childNodes.length).toBe(1);
  });

  it("returns null for an empty mount without disturbing it", () => {
    document.body.innerHTML = `<div class="mm-minimap-content"></div>`;
    const content = document.querySelector<HTMLElement>(".mm-minimap-content")!;

    expect(extract({ content, viewport: null })).toBeNull();
    expect(extract({ content: null, viewport: null })).toBeNull();
    expect(content.childNodes.length).toBe(0);
  });
});
