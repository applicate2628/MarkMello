using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MarkMello.Applicate.Tests.Fakes;
using MarkMello.Domain;
using MarkMello.Presentation.ViewModels;
using MarkMello.Presentation.Views;
using Xunit;

namespace MarkMello.Applicate.Tests;

/// <summary>
/// The reading panel's width entry, driven through the REAL Avalonia input
/// pipeline: headless key press, Tab focus traversal, focus loss.
/// </summary>
/// <remarks>
/// <para>The view-model half — what the field states, what it stores, what it
/// does with a refused or clamped request — is asserted in
/// MarkMello.Presentation.Tests/ReadingWidthEntryTests.cs. What is asserted HERE
/// is the part that file cannot see: that Enter and focus loss are genuinely
/// wired to the commit, that typing is genuinely not, and that a keyboard user
/// can reach the field at all. A view-model test calling CommitContentWidthText()
/// directly proves the method works and proves nothing whatsoever about the two
/// events that are supposed to call it.</para>
/// <para>The panel is hosted in a plain <see cref="Window"/> rather than in the
/// production <c>Popup</c>: the popup's own host is not what this file is about,
/// and the same idiom is already used by
/// <see cref="ApplicateTocPanelKeyboardAccessibilityTests"/> for the same reason.
/// FluentTheme plus the app's own Controls.axaml are both added for the duration
/// of each test — without FluentTheme a TextBox has no ControlTheme and no
/// template at all, and without Controls.axaml the mm-settings-number style under
/// test is not even in scope.</para>
/// </remarks>
public sealed class ReadingWidthEntryInputTests
{
    private const int UnpresetConfiguredContentWidth = 1461;

    // Every prefix on the way to typing 900, each of them a storable width in its
    // own right — which is exactly why a per-keystroke commit would be wrong.
    private static readonly string[] KeystrokesTowards900 = ["9", "90", "900"];

    // The token dictionaries MarkMello.Presentation/App.axaml merges, in its order.
    private static readonly string[] TokenDictionaries = ["Colors", "Typography", "Motion"];

    [Fact]
    public async Task EnterCommitsTheTypedWidth()
    {
        await RunOnPanel(panel =>
        {
            var entry = FindWidthEntry(panel.Root);
            entry.Focus(NavigationMethod.Tab);
            entry.Text = "900";

            // Precondition: reaching the field and putting text in it must not
            // have stored anything yet, or the Enter below proves nothing.
            Assert.Equal(UnpresetConfiguredContentWidth, panel.ViewModel.ReadingPreferences.ContentWidth);

            PressKey(panel.Window, Key.Enter, PhysicalKey.Enter);

            Assert.Equal(900, panel.ViewModel.ReadingPreferences.ContentWidth);
            Assert.Equal("900", entry.Text);
        });
    }

    [Fact]
    public async Task LosingFocusCommitsTheTypedWidth()
    {
        await RunOnPanel(panel =>
        {
            var entry = FindWidthEntry(panel.Root);
            entry.Focus(NavigationMethod.Tab);
            entry.Text = "900";

            Assert.Equal(UnpresetConfiguredContentWidth, panel.ViewModel.ReadingPreferences.ContentWidth);

            // Real focus movement, not a synthetic LostFocus raise: the handler
            // has to survive the event actually being routed to it.
            panel.FocusSink.Focus(NavigationMethod.Tab);
            Assert.True(panel.FocusSink.IsFocused, "Setup: focus must really have left the entry.");

            Assert.Equal(900, panel.ViewModel.ReadingPreferences.ContentWidth);
            Assert.Equal("900", entry.Text);
        });
    }

    [Fact]
    public async Task TypingCommitsNothingUntilOneOfThoseTwoEvents()
    {
        await RunOnPanel(panel =>
        {
            var entry = FindWidthEntry(panel.Root);
            entry.Focus(NavigationMethod.Tab);

            foreach (var keystroke in KeystrokesTowards900)
            {
                entry.Text = keystroke;
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(
                    UnpresetConfiguredContentWidth,
                    panel.ViewModel.ReadingPreferences.ContentWidth);
            }

            // Positive control: the keystrokes above really were reaching the
            // bound property, so the silence is the commit being withheld and not
            // a field nothing was ever typed into.
            PressKey(panel.Window, Key.Enter, PhysicalKey.Enter);
            Assert.Equal(900, panel.ViewModel.ReadingPreferences.ContentWidth);
        });
    }

    [Fact]
    public async Task AnUnreadableEntryIsRestoredRatherThanStored()
    {
        await RunOnPanel(panel =>
        {
            var entry = FindWidthEntry(panel.Root);
            entry.Focus(NavigationMethod.Tab);
            entry.Text = "not a width";

            PressKey(panel.Window, Key.Enter, PhysicalKey.Enter);

            Assert.Equal(UnpresetConfiguredContentWidth, panel.ViewModel.ReadingPreferences.ContentWidth);
            Assert.Equal("1461", entry.Text);
        });
    }

    [Fact]
    public async Task AWidthOutsideTheRangeIsRestatedAsWhatWasStored()
    {
        await RunOnPanel(panel =>
        {
            var entry = FindWidthEntry(panel.Root);
            entry.Focus(NavigationMethod.Tab);
            entry.Text = "99999";

            PressKey(panel.Window, Key.Enter, PhysicalKey.Enter);

            Assert.Equal(ReadingPreferences.MaxContentWidth, panel.ViewModel.ReadingPreferences.ContentWidth);

            // The field cannot be left claiming 99999 over a stored 8192.
            Assert.Equal("8192", entry.Text);
        });
    }

    [Fact]
    public async Task AWidthTheMigrationRewritesIsShownOnScreenAsWhatWasStored()
    {
        await RunOnPanel(panel =>
        {
            // The on-screen half of the same witness
            // ReadingWidthEntryTests.AWidthTheMigrationRewritesIsStillStatedAsWhatWasStored
            // states: ReadingPreferences.NormalizeContentWidth rewrites 860 to
            // 1080 on every write (a pre-existing defect with its own record,
            // bugs/2026-08-12-three-widths-cannot-be-set-because-a-load-time-migration-runs-on-every-write.md).
            // What this file has to prove is that the FIELD does not then sit
            // there showing 860 over a stored 1080 — a field echoing the typed
            // text instead of re-reading the setting would be a new defect, and
            // only a run through the real binding can show it is not happening.
            var entry = FindWidthEntry(panel.Root);
            entry.Focus(NavigationMethod.Tab);
            entry.Text = "860";

            PressKey(panel.Window, Key.Enter, PhysicalKey.Enter);

            Assert.Equal(ReadingPreferences.WideContentWidth, panel.ViewModel.ReadingPreferences.ContentWidth);
            Assert.Equal("1080", entry.Text);
            Assert.NotEqual("860", entry.Text);
        });
    }

    [Fact]
    public async Task ChoosingAPresetRestatesTheEntryOnScreen()
    {
        await RunOnPanel(panel =>
        {
            var entry = FindWidthEntry(panel.Root);
            Assert.Equal("1461", entry.Text);

            // The preset's own production path: the same property the segmented
            // control's IsChecked binding sets.
            panel.ViewModel.IsWideWidthSelected = true;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(ReadingPreferences.WideContentWidth, panel.ViewModel.ReadingPreferences.ContentWidth);
            Assert.Equal("1080", entry.Text);
        });
    }

    [Fact]
    public async Task TheEntryIsReachableAndOperableFromTheKeyboard()
    {
        await RunOnPanel(panel =>
        {
            var entry = FindWidthEntry(panel.Root);

            Assert.True(entry.Focusable, "A width the user can only reach with a mouse is not an entry.");
            Assert.True(entry.IsTabStop);

            // Tab must actually land on it, not merely be permitted to.
            panel.FocusSink.Focus(NavigationMethod.Tab);
            var reached = false;
            for (var i = 0; i < 40 && !reached; i++)
            {
                PressKey(panel.Window, Key.Tab, PhysicalKey.Tab);
                reached = entry.IsFocused;
            }

            Assert.True(reached, "Tab traversal never reached the width entry.");
        });
    }

    [Fact]
    public async Task EnterIsConsumedButTheSettingsShortcutKeyIsNot()
    {
        await RunOnPanel(panel =>
        {
            var entry = FindWidthEntry(panel.Root);
            entry.Focus(NavigationMethod.Tab);

            var reachedWindowUnhandled = new List<Key>();
            panel.Window.AddHandler(
                InputElement.KeyDownEvent,
                (object? _, KeyEventArgs e) => reachedWindowUnhandled.Add(e.Key),
                Avalonia.Interactivity.RoutingStrategies.Bubble,
                handledEventsToo: false);

            entry.Text = "900";
            PressKey(panel.Window, Key.Enter, PhysicalKey.Enter);

            // Enter is this field's commit, so it is consumed here rather than
            // bubbling out of the panel as some unrelated activation.
            Assert.DoesNotContain(Key.Enter, reachedWindowUnhandled);

            // ...and the key the settings shortcut is built on is NOT consumed.
            // MainWindow.OnWindowKeyDown matches Ctrl + comma on the window; a
            // field that swallowed the comma would trap the reader inside the
            // panel that shortcut opened.
            PressKey(panel.Window, Key.OemComma, PhysicalKey.Comma, RawInputModifiers.Control);
            Assert.Contains(Key.OemComma, reachedWindowUnhandled);
        });
    }

    [Fact]
    public async Task ThePanelStillClosesWhileTheEntryHoldsFocusAndAnUncommittedDraft()
    {
        await RunOnPanel(panel =>
        {
            panel.ViewModel.ToggleSettingsCommand.Execute(null);
            Assert.True(panel.ViewModel.IsSettingsOpen, "Setup: the panel must be open to be closed.");

            var entry = FindWidthEntry(panel.Root);
            entry.Focus(NavigationMethod.Tab);
            entry.Text = "900";
            Assert.True(entry.IsFocused);

            // The close path the panel's own header button runs.
            panel.ViewModel.CloseSettingsCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            Assert.False(panel.ViewModel.IsSettingsOpen);

            // Closing is not a commit: the width the reader never confirmed is
            // dropped, not stored behind his back.
            Assert.Equal(UnpresetConfiguredContentWidth, panel.ViewModel.ReadingPreferences.ContentWidth);
        });
    }

    [Fact]
    public async Task TheEntryAdvertisesTheRowsOwnLabelAsItsAccessibleName()
    {
        await RunOnPanel(panel =>
        {
            var entry = FindWidthEntry(panel.Root);

            // Read back through the control's own AutomationPeer — the object the
            // platform automation provider queries — rather than through
            // AutomationProperties.GetName(entry), which would only read back the
            // attached property the panel just wrote and would still pass if the
            // peer chain never surfaced it.
            var name = ControlAutomationPeer.CreatePeerForElement(entry).GetName();

            Assert.Equal(panel.ViewModel.ReadingWidthLabel, name);
            Assert.Equal("Width", name);
        });
    }

    [Fact]
    public async Task FocusIsVisibleOnTheEntryItself()
    {
        await RunOnPanel(panel =>
        {
            var entry = FindWidthEntry(panel.Root);
            entry.ApplyTemplate();

            var borderElement = entry.GetVisualDescendants()
                .OfType<Border>()
                .Single(border => border.Name == "PART_BorderElement");

            // Structural, not a pixel capture: the field paints a resting border
            // and a DIFFERENT one while focused, so a keyboard user can see where
            // he is. Both must be a real brush — two nulls would compare equal and
            // would mean the token dictionaries never resolved.
            var resting = borderElement.BorderBrush;
            Assert.NotNull(resting);

            entry.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            Assert.True(entry.IsFocused, "Setup: the entry must actually be focused.");

            var focused = borderElement.BorderBrush;
            Assert.NotNull(focused);
            Assert.NotEqual(resting!.ToString(), focused!.ToString());
        });
    }

    private static TextBox FindWidthEntry(Control root)
    {
        var entry = root.GetVisualDescendants()
            .OfType<TextBox>()
            .SingleOrDefault(box => box.Name == "ContentWidthEntry");

        Assert.NotNull(entry);

        // Proves the style graph below is genuinely live rather than the test
        // asserting against an unstyled control: mm-settings-number is what makes
        // Enter a commit key at all, because it is what pins AcceptsReturn off.
        Assert.False(entry!.AcceptsReturn, "mm-settings-number never applied — the panel's styles are not in scope.");
        return entry;
    }

    private static void PressKey(
        Window window,
        Key key,
        PhysicalKey physicalKey,
        RawInputModifiers rawModifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, rawModifiers, physicalKey, null);
        window.KeyRelease(key, rawModifiers, physicalKey, null);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task RunOnPanel(Action<WiredPanel> body)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(Assembly.GetExecutingAssembly());
        await session.Dispatch(() =>
        {
            // Mirrors MarkMello.Presentation/App.axaml: FluentTheme (a TextBox has
            // no template at all without it), Controls.axaml (the style under
            // test), and the token dictionaries the style's DynamicResource
            // brushes resolve against. This assembly's own Application is a bare
            // Avalonia.Application with none of them.
            var app = Avalonia.Application.Current!;
            var fluent = new FluentTheme();
            var controls = new StyleInclude(new Uri("avares://MarkMello.Presentation/"))
            {
                Source = new Uri("avares://MarkMello.Presentation/Themes/Controls.axaml"),
            };
            var tokens = TokenDictionaries
                .Select(name => new ResourceInclude(new Uri("avares://MarkMello.Presentation/"))
                {
                    Source = new Uri($"avares://MarkMello.Presentation/Themes/{name}.axaml"),
                })
                .ToArray();

            app.Styles.Add(fluent);
            app.Styles.Add(controls);
            foreach (var token in tokens)
            {
                app.Resources.MergedDictionaries.Add(token);
            }

            try
            {
                var wired = BuildWiredPanel();
                try
                {
                    body(wired);
                }
                finally
                {
                    wired.Window.Close();
                }
            }
            finally
            {
                foreach (var token in tokens)
                {
                    app.Resources.MergedDictionaries.Remove(token);
                }

                app.Styles.Remove(controls);
                app.Styles.Remove(fluent);
            }

            return 0;
        }, CancellationToken.None);
    }

    private static WiredPanel BuildWiredPanel()
    {
        var viewModel = MinimalMainWindowViewModelFactory.Create();
        viewModel.ContentWidthSetting = UnpresetConfiguredContentWidth;
        Assert.Equal(UnpresetConfiguredContentWidth, viewModel.ReadingPreferences.ContentWidth);

        var panel = new ReadingSettingsPanelView { DataContext = viewModel };

        // A second focusable control, so "focus left the entry" can be produced
        // by moving focus somewhere real rather than by raising LostFocus by hand.
        var focusSink = new Button { Content = "sink" };

        var host = new StackPanel();
        host.Children.Add(panel);
        host.Children.Add(focusSink);

        var window = new Window { Content = host, Width = 420, Height = 900 };
        window.Show();

        for (var i = 0; i < 10; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        return new WiredPanel(window, viewModel, panel, focusSink);
    }

    private sealed record WiredPanel(
        Window Window,
        MainWindowViewModel ViewModel,
        Control Root,
        Button FocusSink);
}
