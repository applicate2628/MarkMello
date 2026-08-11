using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;
using MarkMello.Applicate.Desktop;
using Xunit;

namespace MarkMello.Applicate.Tests;

/// <summary>
/// Guards the invariant behind the 0xC000041D startup crash
/// (work-items/bugs/2026-08-01-app-crashes-on-session-with-nine-documents.md).
///
/// <para>The crash needed a LIVE control whose layout root changed: the status hint's
/// subtree was queued into the shell's LayoutManager while rooted in the shell, then
/// re-hosted as <c>Popup.Child</c>, and the shell's next arrange pass threw
/// "Attempt to call InvalidateArrange on wrong LayoutManager" out of the window
/// procedure. The fix is that the Popup's child is BUILT, never borrowed.</para>
///
/// <para>The installer itself cannot be exercised headless — <c>Popup.IsOpen = true</c>
/// throws "Unable to create IPopupImpl and no overlay layer is found" under the headless
/// platform (see ApplicateMainWindowStartupSessionTests:128-134). So these tests pin the
/// half that IS testable and that the fix actually turns on: the content is a fresh,
/// unparented tree, produced anew on every call.</para>
/// </summary>
public sealed class ApplicateStatusHintTests
{
    // The only literal text the hint may contain: three modifier caps and three key caps,
    // in reading order. Everything else is a localized view-model binding.
    private static readonly string[] ExpectedKeyCapGlyphs = ["Ctrl", "O", "Ctrl", "E", "Ctrl", ","];

    [Fact]
    public async Task StatusHintContentIsBuiltFreshAndUnparented()
    {
        Control? first = null;
        Control? second = null;

        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(
            () =>
            {
                first = BuildStatusHint();
                second = BuildStatusHint();
            },
            CancellationToken.None);

        Assert.NotNull(first);
        Assert.NotNull(second);

        // A borrowed subtree would arrive already parented; a built one cannot.
        // This is the whole defect in one assertion.
        Assert.Null(first!.GetVisualParent());
        Assert.Null(((ILogical)first!).LogicalParent);

        // ...and the assertion above discriminates, rather than being vacuously true for
        // every control. Parent one and watch the same predicate go the other way.
        Control? parented = null;
        await session.Dispatch(
            () =>
            {
                var panel = new Panel();
                var borrowed = BuildStatusHint();
                panel.Children.Add(borrowed);
                parented = borrowed;
            },
            CancellationToken.None);

        Assert.NotNull(parented!.GetVisualParent());
        Assert.NotNull(((ILogical)parented!).LogicalParent);

        // Built anew per call, so no second caller can ever be handed the instance
        // another visual root already owns.
        Assert.NotSame(first, second);
    }

    [Fact]
    public async Task StatusHintReproducesTheUpstreamSubtreeShape()
    {
        Control? hint = null;

        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() => hint = BuildStatusHint(), CancellationToken.None);

        Assert.NotNull(hint);
        var root = Assert.IsType<Border>(hint);
        Assert.Contains("mm-status", root.Classes);

        var nodes = new[] { root }.Concat(root.GetVisualDescendants().OfType<Control>()).ToList();

        // 11 TextBlock + 7 Border + 5 StackPanel + 1 Grid = 24. That is not a decorative
        // number: it is the exact census of the offending `_toArrangeAfterMeasure` set in
        // all five crash dumps, and it is the shape of MainWindow.axaml:595-679, which
        // remains the definition for upstream (non-Applicate) builds. If upstream changes
        // the hint and this copy is not updated, this test is the thing that says so.
        Assert.Equal(11, nodes.OfType<TextBlock>().Count());
        Assert.Equal(7, nodes.OfType<Border>().Count());
        Assert.Equal(5, nodes.OfType<StackPanel>().Count());
        Assert.Single(nodes.OfType<Grid>());
        Assert.Equal(24, nodes.Count);

        // The six key caps carry the shared Border.kbd style rather than a local copy of
        // its surface/border/radius values.
        Assert.Equal(6, nodes.OfType<Border>().Count(b => b.Classes.Contains("kbd")));
    }

    [Fact]
    public async Task StatusHintCarriesNoLiteralLabelText()
    {
        List<string?>? literals = null;

        // TextBlock.Text is a styled property and VerifyAccess()es the UI thread, so the
        // read has to happen inside the dispatch, not just the construction.
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(
            () =>
            {
                // Every human-readable label stays owned by the localized view-model
                // properties (StatusOpen, StatusPrefs, EditShortcutLabel,
                // WordCountStatusLabel, ReadTimeStatusLabel). Only the key-cap glyphs are
                // literal, because they are typographic, not linguistic. A label appearing
                // here would be a second, untranslated owner of a string upstream owns.
                literals = BuildStatusHint()
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Select(t => t.Text)
                    .Where(t => !string.IsNullOrEmpty(t))
                    .ToList();
            },
            CancellationToken.None);

        Assert.Equal(ExpectedKeyCapGlyphs, literals);
    }

    [Fact]
    public void StatusHintInstallerDoesNotRehostTheUpstreamBorder()
    {
        // The reflection tests above cannot see this: keeping BuildStatusHint but assigning
        // the found Border back to Popup.Child would pass all of them and reinstate the
        // crash. The installer is not reachable headless (Popup.IsOpen throws there), so
        // the call site is guarded at source level -- the same technique
        // MainWindowOverlayTests already uses on this file.
        var source = File.ReadAllText(Path.Combine(
            FindRepoRoot(), "src", "MarkMello.Applicate.Desktop", "ApplicateMainWindow.cs"));

        Assert.Contains("Child = BuildStatusHint(),", source, StringComparison.Ordinal);

        // The exact spelling the defect had. `statusBorder` must be found and REMOVED,
        // never re-hosted.
        Assert.DoesNotContain("Child = statusBorder", source, StringComparison.Ordinal);
        Assert.Contains("currentParent.Children.Remove(statusBorder);", source, StringComparison.Ordinal);
    }

    // Local, like the other source-reading tests in this project -- there is no shared
    // repo-root helper here to call.
    private static string FindRepoRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "MarkMello.sln")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the MarkMello repository root.");
    }

    private static Control BuildStatusHint()
    {
        var method = typeof(ApplicateMainWindow).GetMethod(
            "BuildStatusHint",
            BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException(
                "ApplicateMainWindow.BuildStatusHint is gone. If the status hint went back to "
                + "MOVING upstream's Border into the Popup, the 0xC000041D startup crash is back.");

        return (Control)method.Invoke(null, null)!;
    }
}
