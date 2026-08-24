export type ScrollCoalescerDeps = {
  postScroll: (renderId: number | null) => void;
  schedule: (cb: () => void) => void;
};

export function createScrollCoalescer(deps: ScrollCoalescerDeps): (renderId: number | null) => void {
  let pending = false;
  let pendingRenderId: number | null = null;
  return function queuePostScroll(renderId: number | null): void {
    pendingRenderId = renderId;
    if (pending) return;
    pending = true;
    deps.schedule(() => {
      pending = false;
      deps.postScroll(pendingRenderId);
    });
  };
}
