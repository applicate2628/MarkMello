# Applicate MarkMello Fork

This fork keeps upstream MarkMello source files unchanged. Fork-specific behavior is added through separate overlay files and projects so upstream updates can be pulled with fewer merge conflicts.

## Current Overlay Goals

- Render technical Markdown documents with TeX formulas more comfortably.
- Keep normal Markdown rendering close to upstream behavior wherever possible.
- Add flexible reader width adjustment while preserving the existing Narrow, Medium, and Wide presets.
- Add a WebView/KaTeX renderer without replacing the native Avalonia renderer.
- Keep all renderer work local; no remote document upload or network-served renderer is used.
- Keep fork-specific code in `src/MarkMello.Applicate.Desktop`.
- Keep fork-specific packaging in additive files such as `packaging/windows/MarkMello.Applicate.iss`.

## Authorship

- Upstream MarkMello: MarkMello contributors, https://github.com/dartdavros/MarkMello.
- Applicate additions: Copyright (C) 2026 Dmitry Denisenko (@applicate2628).
- License: GPL-3.0, see [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md).

## Formula Rendering Scope

- Native formula rendering remains available through the Applicate native viewer path where it is useful.
- The primary technical-document path is now the optional WebView/KaTeX renderer.
- WebView renderer input is generated from the safe Markdown model, not from arbitrary raw HTML execution.
- KaTeX runtime assets are stored under `src/MarkMello.Applicate.Desktop/RendererWeb/assets/katex`.
- The generated HTML document is written to a local temporary application folder and loaded from disk by the embedded WebView.
- WebView navigation is restricted by `ApplicateWebResourcePolicy`; external navigation is not allowed as a renderer side effect.
- Remote Markdown image URLs render as placeholders in WebView mode instead of being fetched during rendering.
- The native renderer remains the fallback if WebView initialization or rendering fails.
- Renderer preferences include Native/WebView backend selection, minimap mode, width-resizer visibility, font size, line height, and content width.

## Reader Width Scope

- The original Narrow, Medium, and Wide presets remain available.
- The overlay viewer adds a right-edge drag handle for manual content-width adjustment without changing upstream source files.
- Presets are treated as default starting widths; manual dragging can move narrower or wider than those presets within the current viewport.
- The resize edge uses a rounded animated track that smoothly highlights on hover and while dragging so the draggable boundary is discoverable without a heavy permanent border.
- Native mode preserves the document minimap behavior from the original viewer, including auto/on/off visibility policy and scroll tracking.
- WebView mode has its own document minimap, scroll progress, width-resizer handle, and edit-preview rendering surface.
- Native/WebView backend switching keeps the previous renderer visible until the target renderer is ready, then crossfades without a blank frame.

## Multi-Document Tabs Scope

- A fork-only tabs strip rendered above the document body shows every open document; each tab has a close-button and the active tab is visually distinct (brighter background, semibold label).
- The strip lives in `src/MarkMello.Applicate.Desktop/Views/ApplicateTabsView.cs` as a code-only `UserControl`; it is mounted on top of `BodyPanel` at runtime by `ApplicateMainWindow` without modifying upstream XAML.
- Document state is owned by `IOpenDocumentsService` (`src/MarkMello.Applicate.Desktop/Editing/`). The service is the single source of truth for the open document list and the active document; the upstream `MainWindowViewModel.Document` is mirrored from it via a bridge.
- Tabs support click-to-activate, click-`×`-to-close (active-tab close routes through the upstream dirty prompt so cancel does not orphan the tab), and click+drag horizontal reorder with animated neighbour displacement.
- Drag reorder uses Avalonia `TransformOperationsTransition` for neighbour tabs sliding into a new slot (160ms cubic ease-out); the dragged tab follows the cursor without transition so the press point stays anchored.
- Open documents and the active tab are persisted between launches in JSON at `%AppData%/MarkMello/applicate-session.json` via `JsonApplicateSessionStore`.

## Drag-and-Drop Scope

- The Applicate WebView body and edit-preview surfaces accept file drag-and-drop without modifying upstream surfaces.
- Reading-mode drops route through `IOpenDocumentsService.OpenAsync` and open the dropped file as a new tab; the service deduplicates by file content-hash so dropping the same file twice (or dropping a file that is already open) does not create a duplicate tab.
- Edit-mode drops insert the file at the caret position. Image files are saved next to the document under `images/` with a content-hash collision suffix when a same-name image with different content already exists, and inserted as Markdown `![alt](images/name.png)` so the document remains portable.
- Cross-source dedupe in the active-document bridge also catches files opened from different paths but with identical content and display name.

## About-Panel Scope

- The About panel shows version and license information, then points to `NOTICE.md` for copyright and attribution details.
- Personal upstream author credits are not duplicated in the application UI. Repository-level notice files are the canonical attribution surface for the fork.

## Renderer Pipeline Scope

- The document is withheld until it is readable, so the user does not watch a fallback state assemble — web fonts not yet swapped, `\[ ... \]` math placeholders, raw mermaid source, a width handle at a stale X coordinate. **Corrected 2026-08-09**: the paragraph that stood here described a mechanism that does not exist, and misled three separate investigations of a reported flicker before being checked against the code. What actually happens:
  - **The three surfaces are gated separately, not together.** The document body is covered by an opaque full-viewport shield the host raises and drops (`renderer.ts:766-820`); the width handle waits on its own `hasInitialLayoutSettled` flag; the minimap waits on its own visibility decision.
  - **The reveal is an instant cut, not a fade.** The shield is removed outright with no transition. There is no 120 ms opacity transition anywhere on this path — the only 120 ms in the stylesheet governs a table cell's background.
  - **`layout-ready` does not mean the document has settled.** It means the *initially visible* math reached a terminal state **or a 1200 ms timeout expired**, fonts were awaited for at most 250 ms, and two frames were awaited or a 120 ms fallback fired. Mermaid and syntax highlighting are explicitly deferred past it — for documents that contain them the host holds the reveal separately, on `post-ready-enhancements-complete`; for documents that do not, the reveal happens on `layout-ready` alone.
- The document body's own hide is the host's shield, so the minimap's cloned `.mm-document` subtree is unaffected either way; the clone always renders at full opacity inside the minimap container.

## Release Scope (v0.3.37-applicate)

This hotfix expands the reviewed math-repair flow without making it automatic. It now safely recognizes
strictly formed bare parenthesized formulas and the three validated forms of decoded escape corruption.
Every proposed repair remains previewed and individually selectable, stays unsaved until the reader saves,
and preserves code, links, ordinary prose, and ambiguous single atoms.

Correctly delimited math inside table cells is now pinned as valid and is never offered as corruption. A
section 12-style embedded carriage return no longer splits a table row after repair. The repair banner now
closes and stops announcing while the window is minimized, then returns once when the window is restored.
The update was validated with targeted repair, table-rendering, and window-state checks.

## Release Scope (v0.3.36-applicate)

Every fix below was found by rendering two documents a reader actually opened and then reading the output.
Every one was a wrong answer the application gave confidently. Most of them destroyed content rather than
merely mis-styling it, and several overwrote the reader's own file to do it. One repository-hygiene change
ships alongside them.

**The biggest change is a removal, so it goes first.** The document-health banner no longer offers to fix
your file, because it was not good enough at it to be allowed to try.

That banner used to appear when the application suspected a formula had been split across two lines, and it
offered a one-click "fix & save" that joined those lines and rewrote the file on disk. Every fix listed below
made that guess less wrong. So the guess was finally measured against **29,600 real markdown documents**, and
the result settled the question: of roughly 935 places where it would have offered that repair, **4 were
actually a split formula.** The other 931 were prices, shell commands, code, ordinary prose — and joining
those lines destroyed them. About one correct repair in two hundred and thirty.

A warning that is wrong that often is not merely useless. It is worse than useless, because a reader learns
to dismiss it without looking, including on the one occasion it was right.

The banner itself does not write automatically: it never overwrites the file, creates a backup, or reloads
the document. For supported multi-line `\[ … \]` delimiter changes, choose **Review changes…** to inspect
every proposed edit, exclude any row, and apply exactly the selected delimiter replacements to the current
editor buffer. The action does not save to disk; undo or discard remains under the reader's control. No
reviewed repair re-joins a split inline formula, so that separate case is still manual.

The banner also became reachable: its dismiss control is now a labelled button instead of a bare `×`, it
carries a name for screen readers, and `Escape` closes it.

- **A price list is no longer merged into a single line.** Two list items carrying prices —

  ```markdown
  - Basic $20
  - Pro $30
  ```

  raised the "unclosed formula" banner, and accepting its offered repair produced `- Basic $20 - Pro $30`:
  **both prices destroyed**, replaced by a formula reading "20 minus Pro". The application treated the second
  line as the continuation of a formula begun on the first, because a line carrying one price has one dollar
  sign, and two such lines look exactly like one formula split across a line break. Worse, the repair itself
  manufactured its own justification: the joined text swallowed the second line's `-` bullet, and that bullet is
  what made the result parse as arithmetic. The repair now refuses to join a line that carries a list bullet or
  a quote marker, on the reasoning that **a wrapped formula continues inside the same paragraph, so a line
  starting a new one is not its continuation.** That is the reasoning, not the whole of what ships — the limits
  below name where it over-reaches and where it does not reach far enough.
- **A formula quoted across two lines is no longer rewritten into a different formula.** In a block quote,
  `> Text $E =` followed by `> mc^2$ more.` became `> Text $E = > mc^2$ more.` — the quote marker landed *inside*
  the formula, which then closed around `= >`. The reader got a formula their author never wrote. The
  same rule fixes it, and it draws the line exactly where it belongs: a *lazy* continuation, one whose second
  line carries no quote marker, is still repaired as before.
- **A heading written under an unclosed formula is no longer swallowed by the repair.** `Text $a +` followed by
  `# Heading b$ here` was joined into one line, and the heading stopped being a heading — the rendered document
  lost it entirely. Headings, horizontal rules and underlined titles now end a repair instead of being absorbed
  into one.
- **A table of prices is no longer reported as a broken document.** Opening a document whose tables carry
  figures like `$20` and `$200` raised the banner, and accepting its repair **broke every table in the file**.
  The check reads a line, sees a `$` it thinks was never closed, and proposes to close it — but a table row is a
  grid of cells, not a sentence, and the repair inserted its closing marker into the middle of the grid. The
  check now recognises a table where it begins and leaves its rows alone. On the document that was reported:
  banner raised on nine spans before, **zero defects after**.
- **Indented command blocks are no longer merged, and no longer turn into an internal marker.** Command blocks
  in a README rendered as `@@APPLICATE_MATH_0@@ cd build` — a raw internal token shown to the reader, with the
  command **destroyed**: unreadable, and copying the block yielded the token instead of the command. Separately,
  the document check offered to merge two such commands into one line. Both come from one blind spot: the
  application knew to leave fenced code blocks alone but had no notion of a code block marked by indentation, so
  it read `$ mkdir build $` on such a line as a formula. **Four leaked tokens on that document before, zero
  after**, with the commands showing their own text again.
- **A displayed formula is no longer swallowed by a repair happening around it.** A `$$ … $$` formula sitting
  between two lines that the check wanted to join was absorbed into the joined line and stopped being a formula
  at all — the rendered document lost a whole block. The two halves of the check that decide where a line ends
  disagreed with each other; they now agree.
- **An image is now identified by what it contains, not by what its address happens to end in.** A README full
  of status badges showed four of them as broken-image icons. Their addresses end in no extension at all — they
  are generated by a service — so the application guessed a type from the text of the URL, guessed wrong, and
  handed the renderer bytes it had labelled incorrectly. It now reads the first bytes of the image itself, which
  is where PNG, JPEG, GIF, WebP, SVG and BMP each announce what they are. On that README: **twelve badges of
  twelve now render**, where four did not.
- **A formula the converter does not recognise is no longer silently deleted.** The quietest defect of the set
  and the one that made the others safe to fix. When the document converter met an inline element it had no rule
  for, it produced nothing at all — the text simply vanished, with no marker and no warning. Mathematics, which
  is what led here, now has a rule of its own. A second live loss was found only because a general fallback was
  added rather than reasoned about: plain bracketed web addresses were being deleted whole — **twenty-five
  reference links in a single test document**. The fallback now keeps the element's own text.
- **A price is no longer rendered as a formula.** `$20 000` and `$200` were being set in mathematical type,
  italic and letter-spaced, because a dollar sign opens a formula and the next one closes it — and prices come
  in pairs. The application now looks at what sits between the two signs and declines the ones that are plainly
  currency. On the reported document: **nine mathematical spans became one**, and the one that remains is a
  genuinely ambiguous fragment rather than a price.

**On the currency rule, and why it is not a rule about dollar signs.** The obvious fix — refuse to open or close
a formula next to a digit — was measured across 137,602 documents and **12,119 hand-checked spans**, and it does
not work: the prices it would catch and the formulas it would destroy are nearly the same set. `$\sim$51` and
`$\le$3` are ordinary technical writing and would have been the casualties. The rule that ships reads the
*content* instead, which is why it is narrow enough to be safe. It only became safe to write at all once the
deletion defect above was fixed: before that, declining a span meant deleting its text.

**How confident these are, stated as a measurement rather than an assurance.** The document-check changes were
compared against the previous release over **160,000 generated documents**, with damage detected by comparing
the parsed code blocks of both outputs. The result: **13,203 documents that the old version damaged are now
left intact, and zero documents are damaged that were not damaged before.** The change is strictly one-way.
Separately, the whole 14-document formula corpus renders with **one line removed and one added**, and the
removal *is* a defect — a leaked token found inside the corpus itself. At that validation point, the focused
suite had **1,630 passing tests**, up from 1,603 at the start of this work. The new logic was checked by
deliberately corrupting it twenty-three
times; twenty-two of those corruptions turned a test red. The twenty-third is a guard deliberately kept for a
boundary that cannot arise today, and the code says so where it sits.

Final release verification: **1,801 .NET tests** and **500 renderer tests across 62 files** passed; the
renderer bundle was deterministic.

**The new rule's own limits, stated because this is the kind of claim that gets quietly overstated.** It looks
at two line shapes — a list bullet and a quote marker — which is narrower than the reasoning behind it, and it is
imprecise in both directions.

It **over-reaches**: a formula wrapped onto a line beginning `2.`, `7)` or an indented `-` is a genuine
continuation, and those are now left unrepaired where they were repaired before. Deliberate, not an oversight.
Telling them apart from a real new list item needs the check to track which block it is standing in, which it
does not; and the shape it would have to be wrong about instead — a numbered price list, `1. Basic $20` /
`2. Pro $30` — was being **destroyed** before this release and now survives. A repair not offered costs a
convenience; the alternative cost the reader their file.

It **also refuses lines that only look like block openers**, and this is worth stating precisely because the
first attempt to describe it was wrong. A heading, a horizontal rule and an underlined title were added to the
same refusal, which closes a real defect: a heading written directly under an unclosed formula was being pulled
into it and destroyed. But a rule or an underline only counts as one when its line carries nothing else, so
`*** and more text` was never a horizontal rule at all — joining it destroyed nothing. Those lines are refused
anyway, on the same conservative footing as the rest: the repair is not offered where the document might have
structure. That costs a repair, never a file.

**Also known and not fixed, all measured and filed.** The document check can still merge two ordinary paragraph
lines that each carry a price, because neither line starts a block and so the new rule does not reach them — that
needs the check to ask the renderer whether a repair would achieve anything, which costs roughly seventy times more
than the check itself and is being designed separately. Commands indented *inside* a list item are still merged —
inside a block quote they now survive, because the quote marker on the continuation line is what the new rule
refuses. Commands following a fenced or displayed block with no blank line between them are also still merged. A
shell prompt written outside a code block is still set as mathematics: the rule that would fix it was measured and
**loses 13 real formulas to recover 39**, so it was declined rather than shipped blind. The display-math splitter
now recognises CommonMark indented code at the top level and inside nested list content, so dollar text there
remains code. This does not remove the separately described document-health limitation for ambiguous indented
list continuations. None of these is a regression; all predate this release.

**Also in 0.3.36:**

- Delayed renderer-scroll callbacks now carry their producer render identity and stale callbacks are rejected;
  same-document reloads restore only current reading progress.
- Exact in-range reading widths are preserved as pixels; presets and the existing settings wire shape remain
  available.
- Document-health banner and review-state changes are announced through Windows UI Automation exactly once.
- Malformed review defects with no proposed delimiter fixes are rejected at the review-row boundary instead of
  surfacing an incidental range error.
- Applicate and its test project now explicitly target `net10.0-windows` and reference
  `Microsoft.WindowsDesktop.App.WPF`; `.dev/` is ignored as local fixture material.

## Release Scope (v0.3.35-applicate)

- **A width drag can no longer silently destroy your configured reading width.** Dragging the handle once, in a
  window narrower than your configured width, replaced that width with a smaller number — permanently, with no
  undo and no notice. A configured 4000 became 600 in the test that reproduced it. The application was storing
  the number it had CLIPPED to fit the current window, not the number you asked for, so a temporarily narrow
  window overwrote a preference meant to outlive it. It now stores a width only when that width is one this
  window could actually show AND the gesture happened in an honest coordinate system — so no number you never
  saw reaches your settings.
- **The reading width can now be typed.** The width row offered three presets and a read-only number, so the
  drag handle was the only way to express any other width — and a width lost to a drag could not be typed back.
  There is now a numeric entry, writing through the same path the preset buttons use.
- **The minimap no longer stays missing when a document is opened before it has unfolded.** Companion to the
  0.3.34 fix, and the structural half of it. The application asks "is this document tall enough to need a
  minimap?" — and before the document unfolds, every block still reports a placeholder height, so a document
  about to be sixty times taller could confidently answer "nothing to scroll". 0.3.34 added a way to recover
  from that answer; this release stops it being given.
- **Switching back to a document no longer restores a minimap you had turned off.** Every other place that
  builds the minimap asks the policy first; the path that restores a cached one did not. So a minimap captured
  while the setting was on came back under a setting that was off — and the application reserved 168 pixels of
  window width for a minimap that was not there.
- **The document column no longer jumps sideways shortly after a document appears.** A long-standing complaint.
  The class that makes room for the minimap was applied a moment late, and that class adds 168 pixels to the
  document's own width and padding — so the text was laid out at one width, shown, and then re-wrapped. Reading
  preferences are now committed in the same instant they arrive rather than on a later frame.
- **Switching between open tabs is measurably cheaper, though you are unlikely to feel it yet — see the honest
  limits below.** Two separate costs were found by measurement, and one of them is fixed here.
  - The one that is fixed: a **0.4-pixel** width correction, sent automatically during every switch, was costing
    a **full-document style recalculation — 126,710 elements**. Not because 0.4 pixels is expensive, but because
    of *where* the width was written: on the document root, where a change forces every element beneath it to be
    rebuilt whether or not it uses that width. The minimap holds a complete second copy of your document, and it
    is deliberately not skippable, so it paid in full every time. The width now lives on the one element that
    actually uses it. Measured across four runs: **126,710 → 2**.
  - Fixing it also uncovered a stylesheet defect worth naming on its own. A rule written to keep the minimap's
    copy free of the reading width had been silently losing to another rule since the feature's first commit —
    so the copy had been following the reading width all along, while two separate comments in the code asserted
    it did not.
  - A second change stops the cached minimap being deep-copied on every switch. It removes 211,515 memory
    allocations per switch, but it was measured and it changed the timing by nothing at all: copying and moving
    attach the same number of elements, and attaching is the expensive half. It ships as a structural
    improvement, not as a speed-up, and it is recorded that way.

**Honest limits, and this one matters more than usual.** The switching fix removes about 43% of the style
recalculation, but that recalculation is 41.8% of the switch — so **at most about a fifth of the wait, on a
machine whose measurements vary by more than that between identical runs.** In plain terms: **it will probably
not feel different.** It was accepted on element counts taken from the browser engine's own trace, never on a
stopwatch, and a stopwatch is the wrong instrument to judge it with. The other half of the cost — the minimap's
copy being detached and re-attached on every switch, roughly the same size again — is **not fixed in this
release**. It has now been measured and cleared for design, and until it lands the change you can feel is not
yet here.

The remaining measurements are also single-machine and single-document, as before. The minimap appearance was
verified as pixel-identical before and after, on a heavy document and a light one, by direct comparison of
captured images rather than by inspection of the code.

**Also known and not fixed:** the width fixes above close the drag data loss, but the underlying preference
still cannot express two different quantities at once — the reasoning is recorded as a decision rather than
left implicit. Two small maintainability defects found along the way are filed and deliberately not folded into
this release: a constant that exists specifically to prevent a duplicate spelling of one selector now has two,
and the relocated width declaration is protected by the fact that nothing removes it rather than by a check
that notices if something ever does.

## Release Scope (v0.3.34-applicate)

- **Closing the window during the first seconds after launch no longer kills the application.** It did not
  merely close badly — it died by unhandled exception, so nothing that normally runs on shutdown ran. The cause
  was that the opaque cover raised over the document during startup could be destroyed while it was still
  being shown: a close already waiting for the main window got delivered from inside that very operation, the
  main window tore down, and the cover went with it — and then the half-finished operation carried on using a
  window that no longer existed. The cover now refuses to be destroyed while it is being shown, and carries the
  refused close out the moment it is safe to. Measured on the same test that reproduced the crash 12 times out
  of 12: none.
- **The minimap no longer fails to appear when a large document is opened.** On roughly one cold start in
  three, the small picture of the document simply never showed up, and only appeared after nudging the width
  handle. The application decides whether a document is long enough to need a minimap — and it was asking that
  question in the wrong instant, while the document was still folded up and reported itself as barely taller
  than the window. The answer came back "nothing to scroll", and nothing ever asked again. The correct height
  arrived a fraction of a second later and was even noticed, but there was no path from noticing it to
  rebuilding the picture. There is now. Measured: absent in 6 of 10 launches before, 0 of 10 after.

- **The application no longer dies at startup on a busy machine.** A third startup crash, separate from the two
  above and the one this family has been chasing since July — it needed a loaded machine to appear, which is
  why it was caught only by accident and never on demand. The cause: the small hint in the bottom-right corner
  (word count, reading time, shortcuts) was being lifted out of the window and re-hosted into its own floating
  layer *while still live*. Opening that layer makes it position itself, which makes Windows deliver the
  window's pending resize right back into the middle of that work — and the twenty-four pieces of the hint were
  then laid out against a parent that was no longer theirs. The hint now builds its own copy instead of moving
  the original, matching what the two neighbouring notices in the same file already did. Measured: 10 crashes
  in 12 runs that reached the race before, 0 in 22 after.

**Honest limits.** All three fixes were measured in a development build on one machine, and the minimap measurement
used one large document with the minimap setting on. The startup crash also has two neighbours that are NOT
fixed here: a third startup fault that only appears on a heavily loaded machine, and a path where the window
is closed by Windows itself while shutting down, which no test can currently produce. Both are recorded.

**Also known and not fixed:** the minimap's decision still reads a document height without any guarantee that
the height has settled. This release adds a way to recover when that goes wrong; it does not stop it going
wrong. That is filed separately.

## Release Scope (v0.3.33-applicate)

- **Opening a document no longer shows the text re-flow.** This is the longest-standing complaint about this application, and until now nobody had found its cause — three earlier investigations reached conclusions that had to be withdrawn. The mechanism turned out to be that the document was **laid out at one width and then shown at another**: the browser view is parked at a placeholder size while the document is being built, the panel holding it is deliberately hidden during that time, and a hidden panel is never measured — so the real width never reached the view before the document appeared. What you saw was the page being re-wrapped to the correct width immediately after it became visible: a clause jumping up to join the line above it, a three-line list item becoming two, a section that ended in blank page suddenly continuing. The application now settles on the final width before building the document, and follows it if the layout changes — for example when the table of contents opens partway through startup.
- **Formulas near the bottom of the window appear sooner.** The same placeholder size was too short as well as too narrow, so during startup roughly two-thirds of the document counted as being off-screen. Everything the application does "only for the visible part" — rendering formulas, preparing blocks — was therefore being done for a much smaller area than you were actually looking at.

**Honest limits of the testing.** The fix was verified frame by frame: the marker that only appears when a re-wrap happens was never painted in any test run of the fixed build, and always painted in the unfixed one. But the exact configuration that produces the symptom on your own screen — the table of contents open, at your window width — was not among the runs that passed. **If you still see it, say so; that is a real result and not a failure of the fix to matter.**

**Not fixed, and worth knowing:** closing the window during the first seconds after launch still ends the application abnormally, and a third startup fault remains that only appears on a heavily loaded machine. Both are recorded.

## Release Scope (v0.3.32-applicate)

- **Maximizing the window in the first seconds after launch no longer kills the application.** It was not an occasional thing: on a busy machine it happened on every single attempt measured, and on an idle one in three attempts out of four. The window simply vanished, with the work of that session going with it. The cause was that the opaque cover shown during startup registered the handler that destroys it one statement before it finished appearing, so a resize arriving in that gap destroyed the window while it was still being built. Measured across 48 runs after the change: none.
- **Dragging on the minimap now shows you where you are going.** The outline moved and the document scrolled, but the small picture underneath stayed frozen until you released the mouse — so the outline sat over a picture of a part of the document you had already left, and the discrepancy grew the further you dragged, reaching two thirds of the document's height at the exact moment you let go. You were aiming with a picture that was most wrong precisely when you committed to it. The picture now follows every movement.
- **Dragging the width handle no longer destroys a wider width you configured elsewhere.** When the window was narrower than your configured width, one drag overwrote the stored setting with the narrowed value — permanently, with no undo and no notice. Widening the window afterwards restored nothing, because the value no longer existed anywhere. A drag that cannot express your configured width no longer replaces it.
- **An export can no longer hang with nothing to show for it.** If the component that delivers the document was missing, the export waited forever: no error, no message, no log line, nothing to cancel. Both paths that could do this were corrected, not just the one that was reported.
- **Switching between many open documents is fast again.** The cache that keeps prepared documents was sized for a session about half as large as one with fourteen documents open, so switching tabs quietly rebuilt them from scratch. Its limits were raised on measurement rather than on a comment nobody could source, and the count limit now applies only to genuinely stale entries rather than to documents you have open.

**Not fixed, and worth knowing:** closing the window during those same first seconds still fails the same way, and a third startup fault remains that needs a heavily loaded machine to appear. Both are recorded. All three share one cause — the startup sequence tears down windows while the interface framework is still setting them up — and that shared cause is what wants correcting, rather than each entry point in turn.

## Release Scope (v0.3.31-applicate)

- The application no longer starts with a permanently blank document area when its browser profile folder is unusable — because a file sits where the folder should be, because the drive is gone, or because the folder cannot be written to. Previously the browser component could hang partway through starting up: the window opened, the document area stayed empty, and **nothing was written anywhere** — no message, no log entry, no crash record — so it read as the application being slow rather than broken. The folder is now checked before it is handed over, an alternate is used if the preferred one is unusable, and either way the reason is recorded. If neither folder works the behaviour is exactly what it was before, with the reason now on the record.
- The startup log now marks both the moment the browser component is handed over and the moment it comes back, so a start that never finishes can be told apart from one that merely took a while. This is a diagnostic addition only; nothing waits on a clock.

**Two latent faults were also closed. Neither had any effect you could have observed** — both were traps that a future feature would have armed, and they are recorded here for completeness rather than as fixes to anything you experienced:

- A background operation could have cancelled a document render that you were waiting on, had anything ever passed it a cancellation. Renders are now shared properly: one is abandoned only when nobody at all is still waiting for it.
- The recent-documents list was capped when it was written but not when it was read back, so a session file that arrived over-length from an older build or a hand edit would have been carried forward and saved again unchecked.

## Release Scope (v0.3.30-applicate)

- When the application dies unexpectedly it now leaves a record of why, in `applicate-crash.log` beside the settings in `%AppData%/MarkMello`. Previously the window simply vanished with nothing written anywhere — no message, no log, no trace — so a crash was indistinguishable from work that quietly did not happen. **This does not stop the application crashing**; it makes a crash explicable after the fact.
- Five background operations that could previously take the whole window down when they failed now report the failure and leave the rest of the application running. The failure is written to the same record.

## Release Scope (v0.3.29-applicate)

- After a restart, the app now pre-loads in the background the documents the last session actually reached for, rather than the last few tabs in the strip. The pre-load was reading the recent list correctly but the list was being rebuilt in reverse tab order on restore, so the warming consistently favoured whatever happened to sit rightmost.
- The recent-files list now records the document you last **looked at**, not merely the one you first opened. Switching between already-open tabs previously left the list untouched, so a document you had been reading for an hour could sit below one you opened once and closed. The menu's own wording already said "recently viewed"; the behaviour now matches it.
- The width-adjustment handle no longer disappears after switching to a short document and back. It was hidden during the restore and, on documents with no minimap to rebuild, nothing ever brought it back for the rest of the session.
- Tables no longer pay a style recalculation per cell every time a document is restored from the cache. On a table-heavy document the switch cost drops from about 80 ms to about 4 ms; on a very large table it was over a second.

## Release Scope (v0.3.28-applicate)

- The minimap no longer shows a block of raw diagram source where the document shows the rendered diagram. Each mermaid diagram is now decided and rendered once, against the document, and the result is copied into the minimap — so the two always agree instead of drifting apart as soon as the reader scrolls to a diagram.
- Minimap navigation is accurate again on documents containing diagrams. Previously, dragging the minimap indicator landed the document roughly one screen away from where the indicator pointed, because a diagram rendering during the gesture shortened the document without the minimap noticing.
- The minimap no longer rebuilds itself from scratch after the document's formulas finish rendering. That rebuild replaced a copy that was already correct, cost a single uninterruptible pause of roughly half a second on a heavy technical document, and discarded any diagrams the minimap had already drawn. Measured on the heaviest test document: the largest single layout pass drops from 144 840 elements to about 18 000, and the browser's own layout, style and paint work over the load falls by about 509 ms.
- Each diagram is now drawn once per document instead of twice, and a theme change redraws each diagram once instead of twice.

## Release Scope (v0.3.27-applicate)

- The edit-preview renderer no longer holds a second rendered copy of a document nobody is editing. It is created and primed only when the session shows editing intent, so a reading-only session keeps one copy instead of two; on the heaviest measured document the edit-preview host dropped from 357.7 MB holding a full document to 35.3 MB holding zero document blocks, for a process-tree reduction of 341 to 370 MB. Verified in both Release and Debug builds.
- The renderer document cache now evicts on a measured weight budget instead of a fixed count of four entries, so a session of small documents keeps more of them cached while a session of very heavy documents stops accumulating them past the memory the budget allows. Entry weight is measured from the rendered payload rather than estimated.
- After the first document finishes painting, the other already-open tabs render their bodies in the background, so a later click on one of them lands on content that is already prepared instead of starting from nothing.
- A document restored from the cache no longer warms itself before its first paint, removing layout work that delayed the moment the restored document became visible.
- Table cells keep words whole instead of breaking them mid-word when a column is narrow.
- Host diagnostics now tag every trace line with the identity of the WebView host that produced it, and the two previously unlogged tab-switch stages report their boundaries, so a slow tab switch can be attributed to a stage rather than inferred.

## Release Scope (v0.3.6-applicate)

- The renderer find bar now keeps keyboard focus while typing past the first character and navigates between matches correctly. Matches are drawn with the CSS Custom Highlight API so the input caret and the match highlight no longer fight over the single document selection.
- Table of Contents and host-rendered inline math now render headings and formulas where CSharpMath previously failed. TeX that glues an operator onto a control word (for example `\omega=0`) is normalized before rendering, and a formula CSharpMath still cannot parse falls back to a readable text approximation instead of a red inline error.
- Dragging the WebView minimap viewport indicator now keeps the grabbed point under the cursor across the whole document, inverting the indicator's true non-linear position map instead of a linear approximation, with the indicator pinned optimistically to the cursor during the drag.
- The Updates panel no longer flickers its action buttons on hover (the download/open buttons toggle by visibility instead of overlapping by opacity), holds the checking status text and progress indicator together for a minimum span so a fast check does not flash, and keeps the status title on a single line on the narrow panel.
- The tab strip now scrolls horizontally with the mouse wheel when it overflows, and the overflow scroll arrows are fenced off from the tabs by thin dividers so they read as distinct controls.
- The bottom-right status hint (word count and Ctrl+O/E/, hotkeys) stays pinned to the bottom and no longer flips up onto the tab strip when the window bottom is off-screen.

## Release Scope (v0.3.5-applicate)

- Table of Contents headings now preserve inline TeX formulas through the renderer payload/cache and host TOC row, so formulas in Markdown headings render in the outline instead of disappearing into blank gaps.
- Applicate scrollbar theme styles now load through Avalonia `StyleInclude`, preventing startup crashes when the style-only resource is loaded from a Debug or published build.
- The reading Line Height setting now supports the full `1.00` to `3.00` range while preserving the existing `0.05` step and normalization path.
- Menu -> Settings now includes a Reset settings action that restores persisted defaults for reading preferences, theme, language, and window placement while also clearing the live always-on-top toggle; reset now applies the default light/white theme through the normal theme path so theme switching keeps working afterward.

## Release Scope (v0.3.4-applicate)

- The Applicate tab strip now exposes overflow navigation when many documents are open: edge scroll arrows page the hidden tabs, the active tab is kept in view, and an all-tabs dropdown jumps directly to any open document.
- Tab labels reserve their semibold selected width, preventing tab widths from shifting when selection changes.
- Viewer-mode `Ctrl`/`Cmd` + wheel zoom is restored by letting Chromium handle browser zoom gestures instead of consuming them in the document wheel proxy.
- The startup reveal gate now receives the authoritative renderer id from the initial post-ready pipeline, avoiding the long fallback wait on documents that require post-ready renderer work.
- Startup now drops the already paint-gated splash cover immediately after renderer readiness, while in-session mode and tab-switch cover timing remains unchanged.
- The main-window chrome popups are hydrated lazily after first composite, preserving their bindings and overlay shells while reducing startup `InitializeComponent` work.
- The Table of Contents (TOC) panel replays active-heading scrolling after the panel becomes visible and laid out, so the highlighted heading is brought into view even when Avalonia rows were virtualized.
- Cached WebView documents that still contain unrendered TeX math now re-enter the initial render pipeline before reporting layout-ready instead of using the cached fast path too early.
- Applicate release publishes enable .NET ReadyToRun precompilation for managed assemblies to reduce cold first-launch Just-In-Time compilation cost without changing Debug builds.
- The Updates menu path now swaps between the menu and updates panel inside one stable popup, keeps update action buttons steady during busy states, and keeps the top-level update notification on the welcome shell instead of document renderer surfaces.
- The main window shell now draws a subtle one-pixel frame border, keeping the custom chrome visually bounded on light backgrounds.
- Russian settings labels and segmented controls were tightened so font options, line-height labels, slider values, and menu/settings text fit reliably, including Win10 font metrics.
- Repo-local release instructions now document the Applicate release workflow, GitHub CLI checks, PowerShell-safe tag-peel commands, release-body editing, and asset hash verification.

## Bugfix Release Scope (v0.3.3-applicate)

- Heavy WebView documents keep the previous rendered surface visible until the replacement document, mode, or tab state is ready, avoiding blank or raw intermediate frames on startup, tab switch, and reading/edit transitions.
- Heavy Markdown bodies are loaded visible-first: the initial viewport is published first, the rest of the document is appended in background chunks, and secondary WebView prewarm waits until the visible document finishes its progressive append.
- Renderer body caching and deferred post-ready work reduce repeated Markdown rendering, Mermaid/code highlighting, theme switching, tab switching, and width-resizer latency on large documents without enabling the future virtualization feature.
- The WebView minimap remains detailed when explicitly enabled; automatic heavy-document mode can still hide the minimap, but explicit `on` no longer falls back to schematic stripes.
- The detailed WebView minimap now maps through document block anchors and clone height, keeping heavy-document scrolling synchronized through downward scroll, upward scroll, and bottom-of-document positions.
- Startup reveal keeps a themed splash/shield visible until the target heavy document is ready, preventing exposed raw or partially sized document frames during the first load.
- Dark/light switches keep Avalonia and WebView theme changes covered until the renderer confirms the matching theme paint.
- The host-side Table of Contents keeps its panel and active selection stable during tab switches and tolerates virtualized Avalonia row recycling without crashing.

## Bugfix Release Scope (v0.3.2-applicate)

- The Updates entry in the application menu now opens a Settings-style overlay panel. The manual `Check now`, download, and open-release actions live inside that panel instead of expanding inline in the menu.
- Existing local links to Markdown and text files open as Applicate tabs, while links to other existing local files are passed to the operating system's default application.
- The release workflow treats Applicate suffix tags such as `v0.3.2-applicate` as stable releases so the published GitHub Release can become Latest automatically.

## Bugfix Release Scope (v0.3.1-applicate)

- Markdown links rendered by the WebView path now keep their authored target in `data-mm-href` and resolve display links against the source document directory instead of the generated temporary HTML directory.
- WebView minimap drag now maps through document/content coordinates and clamps short-document drags so the pointer stays anchored to the minimap thumb.
- Secondary process launches with supported Markdown file paths now forward those paths to the running Applicate instance and open them as tabs instead of creating another app instance.
- Edit saves now refresh the open-document cache, and the top-bar `Save` button is visible only when the edit buffer is dirty. `Save As` remains available throughout edit mode.
- WebView-rendered Markdown tables now have explicit table, header, and cell styling in the bundled renderer CSS.
- GitHub-facing repository text now uses English as the default README language, with the Russian README kept separately.
- Agent working directories (`.agents/`, `.claude/`, `.reports/`, `.plans/`, and `docs/superpowers/`) are kept out of the published repository state.

## Sibling-Mount of ViewerView and EditWorkspaceView (v0.3.0)

- `ApplicateMainWindow.InstallSiblingMountedViews` replaces the unnamed `<ContentControl Content="{Binding ActiveDocumentContent}">` in upstream `MainWindow.axaml` line 356-358 at runtime, swapping it for a `Panel` that holds both `ViewerView` and `EditWorkspaceView` as permanent siblings. Each sibling is a `ContentControl`; visibility, enabled-state, focus, tab-stop, and hit-test are driven by `ApplicateSiblingMountBridge` subscribing to `MainWindowViewModel.PropertyChanged` for `IsViewer` / `IsEditMode` / `EditorSession` / `Document`.
- The bridge keeps `editSlot.Content` sticky on the last non-null `EditorSession` ref. It is cleared only when the document is closed (`EditorSession` itself becomes null), not on every Ctrl+E. This prevents cascading `DataContext=null` events that would tear down the shared-host attachment on every mode toggle.
- The visibility gate is `isViewer && !isEdit && document is not null`. The `document is not null` clause closes a parasitic-frame hazard on the close-file path: `IsViewer` is a derived property on `State` (via `NotifyPropertyChangedFor`) and fires last in the close-file sequence (`IsEditMode=false → EditorSession=null → Document=null → State=NoDocument → IsViewer=false`). Without the document gate the viewer slot would flash visible at Tick 1 with a stale document still painted.
- Bridge is UI-thread safe: `Dispatcher.UIThread.CheckAccess()` then `Post()` if not on the UI thread. Necessary because `ApplyLoadedDocument` and similar VM mutations may run from `Task` continuations. An `Interlocked`-guarded `_reconcilePending` flag coalesces rapid PropertyChanged cascades into a single reconcile per UI tick. A `_disposed` flag makes post-close queued reconciles no-op.
- `IsHitTestVisible` is set in lockstep with `IsVisible`/`IsEnabled`/`IsTabStop`/`Focusable` on each slot. Native WebView2 HWND can receive Win32 input chain events independently of Avalonia's `IsEnabled`; hit-test is the explicit gate.
- Memory cost: two WebView2 instances live for the app lifetime instead of one being created/destroyed per mode toggle. Expect ~180-280 MB extra resident on heavy formula files compared with the v0.2.x ContentControl-swap design.
- Workarounds removed (now dead code, gone in v0.3.0):
  - `ApplicateEditPreviewView._pendingFirstAttachWithRealBounds` field and the `OnSizeChanged` latch that re-ran `AttachSession` on first real-size arrival.
  - `ApplicateSharedWebViewHost.AttachTo` warmup pre-resize block (the warmup → edit-slot reparent still happens once, but the slot's bounds are already correct at first attach under sibling-mount).
- Workarounds RETAINED for correctness:
  - `ApplicateViewerView._webRenderMask` (v0.2.5) — per-document navigation gap in the viewer's WebView is unchanged by mount strategy.
  - `ApplicateEditPreviewView.OnDataContextChanged` deferred-attach guard — still needed for tab switches within edit mode.
  - `ApplicateSharedWebViewHost BeginIntentionalReparent` — still needed for the warmup → edit-slot reparent (happens once at first edit-enter) and for `WebPreviewFailed` / `OnSharedFallbackRequested` recovery paths.
  - `ApplicateEditWorkspaceTemplate.cs:43` `parentBorder.HorizontalAlignment = Stretch` patch — retained as defensive. Load-bearing-ness under sibling-mount was not directly probed in v0.3.0 (template materialization happens once with real slot bounds; the v0.2.5-era zero-width Border bug may no longer reproduce, but a probe was deferred to v0.3.1 cleanup).
- Known pre-existing limitation NOT introduced by Phase 3 but worth recording: window-level `KeyBindings` in `MainWindow.axaml:29-44` (Ctrl+E, Ctrl+O, Ctrl+S, Ctrl+N, F5, Escape) stop responding when keyboard focus has been captured by the WebView2 native HWND (i.e., after the user clicked inside the rendered document). Clicking the tab strip or title bar restores keyboard focus to the Avalonia routing tree and accelerators resume. Resolving this requires either the `CoreWebView2.AcceleratorKeyPressed` event (currently blocked by `Avalonia.Controls.WebView 12.0.x` not exposing the managed `CoreWebView2` object) or an in-page JS keyhandler that forwards accelerators via the host message channel. Tracked for v0.3.1.

## Packaging Scope

- The upstream Windows installer remains in `packaging/windows/MarkMello.iss`.
- The Applicate fork has a separate Windows installer script, `packaging/windows/MarkMello.Applicate.iss`.
- The Applicate installer uses its own AppId, ProgId, installed app name, and executable name so it does not share installer identity with upstream MarkMello.
- Build commands for the fork-specific installer are documented in [packaging/README.md](packaging/README.md).

## Upstream-Sync Rule

Do not modify existing upstream files for fork features. Add new overlay files instead. If a future feature cannot be implemented additively, document the missing extension seam before changing upstream-owned files.

## Scroll-rendering Architecture

### Avalonia ScrollBar overlay (replaces WebKit scrollbar)

Both edit-preview and reader-mode WebView surfaces use an Avalonia `ScrollBar` overlay parented as a sibling of the WebView slot instead of the native `::-webkit-scrollbar` rendered by Chromium. The overlay runs on the Avalonia layout pass and is the visible scrollbar; Chromium retains the native scroll model (`overflow-y: auto` on the renderer body) so wheel / touch / keyboard / programmatic scrolling continues at native latency. Renderer-side `ScrollStateChanged` events (rAF-coalesced) mirror `scrollTop` / `scrollHeight` / `clientHeight` into the overlay's `Value` / `Maximum` / `ViewportSize`; thumb drag posts `ScrollToProgress` back through the bridge with a drag-gate state machine that suppresses inbound echoes during active drag plus a 200ms grace window after `EndScroll`.

Outcomes: thumb drag tracks the mouse without the Win32 → IPC → Chromium round-trip lag of the native scrollbar; no sideways release-zone artifact when the cursor drifts off the thumb mid-drag (Avalonia pointer capture follows the document body, not a native HWND child); the scrollbar stays anchored to the pane's right edge through splitter drag, tab switch, and document swap because the overlay's position is decided by Avalonia layout rather than by HWND geometry and Chromium reflow. See [WebViewHostScrollBarOverlay.cs](src/MarkMello.Applicate.Desktop/Views/WebViewHostScrollBarOverlay.cs).

## Terms and Abbreviations

- `Avalonia ScrollBar overlay`: the fork-side ScrollBar that mirrors WebView scroll state and replaces the native WebKit scrollbar as the visible thumb.
- `Chromium reflow`: HTML/CSS re-layout triggered when the WebView2 viewport resizes.
- `CSS scrollbar`: the `::-webkit-scrollbar` pseudo-element rendered by Chromium inside the WebView2 HWND — hidden in the fork via `display:none` + `width:0` + `height:0`.
- `IPC`: inter-process communication between the host process and the WebView2 renderer process.
- `NCH`: `Avalonia.Controls.NativeControlHost`; the Avalonia control wrapping a native Win32 HWND.
- `overlay`: fork-specific code added beside upstream code instead of editing upstream files.
- `ProgId`: Windows file-association program identifier.
- `ReadyToRun`: .NET publish option that precompiles managed assemblies to reduce startup Just-In-Time compilation work.
- `TeX`: math notation syntax commonly used in Markdown formula renderers.
- `TOC`: Table of Contents; the heading navigation panel shown beside the document.
- `upstream`: the original MarkMello repository used as the update source.
- `WebView2`: Microsoft Edge Chromium-based WebView control hosted via Avalonia.Controls.WebView.
