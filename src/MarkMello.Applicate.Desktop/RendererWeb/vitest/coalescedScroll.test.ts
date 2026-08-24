import { describe, it, expect } from "vitest";
import { createScrollCoalescer } from "../src/scrollCoalescer";

describe("scrollCoalescer", () => {
  it("keeps the latest event-time render id while one frame is pending", () => {
    const postedRenderIds: Array<number | null> = [];
    const scheduledCallbacks: Array<() => void> = [];
    const coalesce = createScrollCoalescer({
      postScroll: (renderId: number | null) => { postedRenderIds.push(renderId); },
      schedule: (cb) => { scheduledCallbacks.push(cb); },
    });

    (coalesce as (renderId: number) => void)(41);
    (coalesce as (renderId: number) => void)(42);
    scheduledCallbacks[0]!();

    expect(postedRenderIds).toEqual([42]);
  });

  it("burst of 10 sync calls + 1 schedule fire produces exactly 1 postScroll", () => {
    let postScrollCount = 0;
    const scheduledCallbacks: Array<() => void> = [];
    const coalesce = createScrollCoalescer({
      postScroll: () => { postScrollCount++; },
      schedule: (cb) => { scheduledCallbacks.push(cb); },
    });
    for (let i = 0; i < 10; i++) coalesce(null);
    expect(scheduledCallbacks).toHaveLength(1);
    expect(postScrollCount).toBe(0);
    scheduledCallbacks[0]!();
    expect(postScrollCount).toBe(1);
  });

  it("sequential scrolls across separate schedules each get a postScroll", () => {
    let postScrollCount = 0;
    const scheduledCallbacks: Array<() => void> = [];
    const coalesce = createScrollCoalescer({
      postScroll: () => { postScrollCount++; },
      schedule: (cb) => { scheduledCallbacks.push(cb); },
    });
    coalesce(null);
    scheduledCallbacks[0]!();
    coalesce(null);
    scheduledCallbacks[1]!();
    expect(postScrollCount).toBe(2);
  });
});
