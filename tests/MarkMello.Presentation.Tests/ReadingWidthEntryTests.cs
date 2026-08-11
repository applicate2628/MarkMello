using MarkMello.Application.Abstractions;
using MarkMello.Application.UseCases;
using MarkMello.Domain;
using MarkMello.Infrastructure.Markdown;
using MarkMello.Presentation.Localization;
using MarkMello.Presentation.ViewModels;

namespace MarkMello.Presentation.Tests;

/// <summary>
/// The reading panel's width row gained a numeric entry beside its three presets.
/// </summary>
/// <remarks>
/// <para>Why it exists at all: the row was three preset buttons (640/820/1080) and
/// a read-only readout, so the width DRAG HANDLE was the only way a reader could
/// state an arbitrary width — and if a drag destroyed a configured 1461 there was
/// no route in the whole application to type it back.</para>
/// <para>What is asserted here is the view-model half: what the field states, what
/// it writes, and — the part that carries the risk — what it does when the request
/// is refused, clamped, or already in force. The Enter/focus-loss wiring that
/// CALLS this is asserted against the real Avalonia input pipeline in
/// MarkMello.Applicate.Tests/ReadingWidthEntryInputTests.cs; neither half is
/// evidence for the other.</para>
/// </remarks>
public sealed class ReadingWidthEntryTests
{
    // The operator's own measured case, from
    // bugs/2026-07-27-content-width-setting-silently-clamped-to-viewport.md:
    // settings.json carries contentWidth 1461, which matches no preset.
    private const int OperatorConfiguredContentWidth = 1461;

    [Fact]
    public void TheEntryStatesTheConfiguredWidthWithoutTheUnit()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        // Precondition, not decoration: a width that matches no preset is exactly
        // the state the row could not previously express, so the assertion below
        // is not being satisfied by a checked segment.
        Assert.False(viewModel.IsNarrowWidthSelected);
        Assert.False(viewModel.IsMediumWidthSelected);
        Assert.False(viewModel.IsWideWidthSelected);

        Assert.Equal("1461", viewModel.ContentWidthText);

        // The entry and the row's readout formatting state ONE quantity — the
        // configured width — and differ only by the unit printed beside the field.
        Assert.Equal(
            viewModel.ContentWidthLabel,
            viewModel.ContentWidthText + MainWindowViewModel.ContentWidthUnit);
    }

    [Fact]
    public void TheEntryStatesTheConfiguredWidthAndNotTheDeliveredOne()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        // The viewport cannot honour 1461 here. The existing hint below the row
        // is what says so; the entry must keep stating what was CONFIGURED, or
        // the next commit would silently ratchet the setting down to whatever the
        // window happened to be able to show.
        viewModel.DeliveredContentWidth = 880.8;

        Assert.True(viewModel.IsContentWidthConstrained);
        Assert.Equal("1461", viewModel.ContentWidthText);
    }

    [Fact]
    public void TypingCommitsNothing()
    {
        var viewModel = CreateViewModel(ReadingPreferences.MediumContentWidth);

        // Every prefix of "1461" on the way to being typed. Each one is a legal,
        // storable width in its own right — "1" normalizes to the 320 floor, "14"
        // and "146" likewise — so a per-keystroke commit would not merely be
        // wasteful, it would persist widths the reader never asked for and drive
        // a document relayout for each.
        foreach (var keystroke in new[] { "1", "14", "146", "1461" })
        {
            viewModel.ContentWidthText = keystroke;

            Assert.Equal(keystroke, viewModel.ContentWidthText);
            Assert.Equal(
                ReadingPreferences.MediumContentWidth,
                viewModel.ReadingPreferences.ContentWidth);
            Assert.Equal(ReadingPreferences.MediumContentWidth, viewModel.ContentWidthSetting);
        }

        // Positive control: the draft above really was reaching the property that
        // commits, so the silence asserted is the commit being withheld and not a
        // test that could never have observed a write.
        viewModel.CommitContentWidthText();
        Assert.Equal(1461, viewModel.ReadingPreferences.ContentWidth);
    }

    [Fact]
    public void CommittingStoresTheTypedWidth()
    {
        var viewModel = CreateViewModel(ReadingPreferences.MediumContentWidth);

        viewModel.ContentWidthText = "1461";
        viewModel.CommitContentWidthText();

        Assert.Equal(1461, viewModel.ReadingPreferences.ContentWidth);
        Assert.Equal(1461, viewModel.ContentWidthSetting);
        Assert.Equal("1461", viewModel.ContentWidthText);
        Assert.Equal("1461px", viewModel.ContentWidthLabel);
    }

    [Theory]
    // Nothing typed at all, and whitespace that is not a number either.
    [InlineData("")]
    [InlineData("   ")]
    // Not a number.
    [InlineData("abc")]
    [InlineData("82O")]
    // Numbers this field does not accept: it stores whole pixels, so a fraction,
    // an exponent and a thousands separator are refusals rather than roundings —
    // a silent rounding would store a width other than the one on screen.
    [InlineData("12.5")]
    [InlineData("1e3")]
    [InlineData("1,461")]
    // Malformed sign, and a magnitude no integer width can hold.
    [InlineData("--5")]
    [InlineData("99999999999999999999999")]
    public void CommittingAnUnreadableEntryStoresNothingAndRestatesTheSetting(string typed)
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        viewModel.ContentWidthText = typed;
        Assert.Equal(typed, viewModel.ContentWidthText);

        viewModel.CommitContentWidthText();

        Assert.Equal(OperatorConfiguredContentWidth, viewModel.ReadingPreferences.ContentWidth);
        Assert.Equal("1461", viewModel.ContentWidthText);
    }

    [Theory]
    // Above the ceiling, at it, and inside it.
    [InlineData("99999", 8192)]
    [InlineData("8193", 8192)]
    [InlineData("8192", 8192)]
    [InlineData("8191", 8191)]
    // Inside the floor, at it, and below it — including a negative, which is the
    // one an unguarded parser would have stored as-is.
    [InlineData("321", 321)]
    [InlineData("320", 320)]
    [InlineData("319", 320)]
    [InlineData("10", 320)]
    [InlineData("0", 320)]
    [InlineData("-1200", 320)]
    public void AnOutOfRangeEntryStoresTheNormalizedWidthAndSaysSo(string typed, int expectedStored)
    {
        // Pin the bounds this theory's literals mean, so a future change to the
        // persistable range fails here loudly instead of leaving the boundary
        // rows quietly asserting the wrong numbers.
        Assert.Equal(320, ReadingPreferences.MinContentWidth);
        Assert.Equal(8192, ReadingPreferences.MaxContentWidth);

        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        viewModel.ContentWidthText = typed;
        viewModel.CommitContentWidthText();

        Assert.Equal(expectedStored, viewModel.ReadingPreferences.ContentWidth);

        // The field states what was STORED, not what was typed. A field that
        // showed 99999 over a stored 8192 would be lying about the setting.
        Assert.Equal(
            expectedStored.ToString(System.Globalization.CultureInfo.InvariantCulture),
            viewModel.ContentWidthText);
    }

    [Fact]
    public void AnOutOfRangeEntryIsRestatedEvenWhenTheStoredWidthCannotChange()
    {
        // The dangerous case, and the reason the field is restated
        // unconditionally rather than off a PropertyChanged: at the floor, a
        // request BELOW the floor normalizes back to the width already in force,
        // so ContentWidthSetting short-circuits and the preference raises nothing
        // at all. Without the unconditional restatement "10" would sit on screen
        // as a claim about a setting that is really 320.
        var viewModel = CreateViewModel(ReadingPreferences.MinContentWidth);

        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        viewModel.ContentWidthText = "10";
        viewModel.CommitContentWidthText();

        Assert.Equal(ReadingPreferences.MinContentWidth, viewModel.ReadingPreferences.ContentWidth);
        Assert.Equal("320", viewModel.ContentWidthText);

        // The preference genuinely did not move, so nothing but the entry itself
        // could have put the number back.
        Assert.DoesNotContain(nameof(MainWindowViewModel.ContentWidthLabel), names);
        Assert.Contains(nameof(MainWindowViewModel.ContentWidthText), names);
    }

    [Theory]
    [InlineData("580", 640)]
    [InlineData("720", 820)]
    [InlineData("860", 1080)]
    public void AWidthTheMigrationRewritesIsStillStatedAsWhatWasStored(string typed, int expectedStored)
    {
        // WITNESS, not a specification. ReadingPreferences.NormalizeContentWidth
        // (src/MarkMello.Domain/ReadingPreferences.cs:138-151) carries a legacy
        // migration — 580->640, 720->820, 860->1080 — and Normalize runs on every
        // WRITE, not only at load, so these three widths cannot be set at all:
        // not by this entry, and not by the width handle either. That is a
        // pre-existing defect at HEAD with its own root (a migration living on
        // the validation path) and its own record,
        // bugs/2026-08-12-three-widths-cannot-be-set-because-a-load-time-migration-runs-on-every-write.md.
        // It is deliberately NOT worked around here: the entry writes through
        // ContentWidthSetting exactly like the three presets do, and special-
        // casing these values in the field would hide the defect while leaving
        // the drag handle to hit it.
        //
        // The load-bearing assertion is the second one, and it is the invariant
        // this entry owns: whatever the preference decides to store, the field
        // states THAT and not what was typed. It is expressed against the stored
        // value rather than a literal, so it stays true — and stays this file's
        // guard — after the record above is fixed. The first assertion is the one
        // that documents today's defect, and it is the line to update then.
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        viewModel.ContentWidthText = typed;
        viewModel.CommitContentWidthText();

        Assert.Equal(expectedStored, viewModel.ReadingPreferences.ContentWidth);

        Assert.Equal(
            viewModel.ReadingPreferences.ContentWidth.ToString(System.Globalization.CultureInfo.InvariantCulture),
            viewModel.ContentWidthText);
        Assert.NotEqual(typed, viewModel.ContentWidthText);
    }

    [Theory]
    [InlineData("1080px")]
    [InlineData("1080PX")]
    [InlineData("  1080 px  ")]
    [InlineData("  1080  ")]
    public void TheEntryAcceptsTheUnitItPrintsBesideItself(string typed)
    {
        Assert.Equal("px", MainWindowViewModel.ContentWidthUnit);

        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        viewModel.ContentWidthText = typed;
        viewModel.CommitContentWidthText();

        Assert.Equal(ReadingPreferences.WideContentWidth, viewModel.ReadingPreferences.ContentWidth);
        Assert.Equal("1080", viewModel.ContentWidthText);
    }

    [Fact]
    public void SelectingAPresetRestatesTheEntryAndDropsAnyPendingDraft()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        // A half-typed number left in the field. The preset is a statement of the
        // width, so it supersedes the draft rather than being contradicted by it.
        viewModel.ContentWidthText = "999";

        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        viewModel.IsWideWidthSelected = true;

        Assert.Equal(ReadingPreferences.WideContentWidth, viewModel.ReadingPreferences.ContentWidth);
        Assert.Equal("1080", viewModel.ContentWidthText);
        Assert.Contains(nameof(MainWindowViewModel.ContentWidthText), names);
    }

    [Theory]
    [InlineData(640)]
    [InlineData(820)]
    [InlineData(1080)]
    public void EveryPresetRestatesTheEntry(int preset)
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        switch (preset)
        {
            case ReadingPreferences.NarrowContentWidth:
                viewModel.IsNarrowWidthSelected = true;
                break;
            case ReadingPreferences.MediumContentWidth:
                viewModel.IsMediumWidthSelected = true;
                break;
            default:
                viewModel.IsWideWidthSelected = true;
                break;
        }

        Assert.Equal(
            preset.ToString(System.Globalization.CultureInfo.InvariantCulture),
            viewModel.ContentWidthText);

        // Asserting the value alone would pass without the notification, because
        // with no draft pending the getter already derives from the preference —
        // and a bound field that is never told repaints nothing. Mutation-checked:
        // removing the notify leaves the value assertion above green.
        Assert.Contains(nameof(MainWindowViewModel.ContentWidthText), names);
    }

    [Fact]
    public void AnEntryThatNamesAPresetChecksThatPresetsSegment()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        // Precondition: no segment is checked at 1461, so a checked segment
        // afterwards can only have come from the commit.
        Assert.False(viewModel.IsNarrowWidthSelected);
        Assert.False(viewModel.IsMediumWidthSelected);
        Assert.False(viewModel.IsWideWidthSelected);

        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        viewModel.ContentWidthText = "640";
        viewModel.CommitContentWidthText();

        Assert.True(viewModel.IsNarrowWidthSelected);
        Assert.False(viewModel.IsMediumWidthSelected);
        Assert.False(viewModel.IsWideWidthSelected);

        // ...and the segmented control was told, so the radio buttons actually
        // repaint rather than staying visually stale until something else moves.
        Assert.Contains(nameof(MainWindowViewModel.IsNarrowWidthSelected), names);
        Assert.Contains(nameof(MainWindowViewModel.IsMediumWidthSelected), names);
        Assert.Contains(nameof(MainWindowViewModel.IsWideWidthSelected), names);
    }

    [Fact]
    public void AnEntryThatNamesNoPresetLeavesEverySegmentUnchecked()
    {
        var viewModel = CreateViewModel(ReadingPreferences.NarrowContentWidth);
        Assert.True(viewModel.IsNarrowWidthSelected);

        viewModel.ContentWidthText = "1461";
        viewModel.CommitContentWidthText();

        Assert.False(viewModel.IsNarrowWidthSelected);
        Assert.False(viewModel.IsMediumWidthSelected);
        Assert.False(viewModel.IsWideWidthSelected);
        Assert.Equal("1461", viewModel.ContentWidthText);
    }

    [Fact]
    public void AWidthArrivingFromTheResizerRestatesTheEntry()
    {
        var viewModel = CreateViewModel(ReadingPreferences.MediumContentWidth);
        viewModel.ContentWidthText = "999";

        // What the width handle's commit does at the end of a drag: it writes
        // ContentWidthSetting. The entry is a view of the setting, so it must
        // follow a width that arrived from outside the panel too.
        viewModel.ContentWidthSetting = 733;

        Assert.Equal("733", viewModel.ContentWidthText);
    }

    [Fact]
    public void CommittingTheWidthAlreadyInForceChangesAndBreaksNothing()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);
        viewModel.DeliveredContentWidth = 880.8;

        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        viewModel.ContentWidthText = "1461";
        viewModel.CommitContentWidthText();

        Assert.Equal(OperatorConfiguredContentWidth, viewModel.ReadingPreferences.ContentWidth);
        Assert.Equal("1461", viewModel.ContentWidthText);

        // The existing disclosure is untouched by a no-op commit: no churn, and
        // the sentence still says what it said.
        Assert.True(viewModel.IsContentWidthConstrained);
        Assert.DoesNotContain(nameof(MainWindowViewModel.ContentWidthLabel), names);
        Assert.DoesNotContain(nameof(MainWindowViewModel.IsContentWidthConstrained), names);
    }

    [Fact]
    public void CommittingWithNothingTypedIsInert()
    {
        // Focus can enter and leave the field without a single keystroke — a Tab
        // through the panel does exactly that — and the commit that focus loss
        // fires must then be a no-op rather than a write of the current width.
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        viewModel.CommitContentWidthText();

        Assert.Equal(OperatorConfiguredContentWidth, viewModel.ReadingPreferences.ContentWidth);
        Assert.Equal("1461", viewModel.ContentWidthText);
        Assert.DoesNotContain(nameof(MainWindowViewModel.ContentWidthLabel), names);
        Assert.DoesNotContain(nameof(MainWindowViewModel.ContentWidthSetting), names);
    }

    [Theory]
    [InlineData("1461", true, 1461)]
    [InlineData("1461px", true, 1461)]
    [InlineData(" -20 ", true, -20)]
    [InlineData("+900", true, 900)]
    [InlineData(null, false, 0)]
    [InlineData("", false, 0)]
    [InlineData("px", false, 0)]
    [InlineData("12.5", false, 0)]
    [InlineData("99999999999999999999999", false, 0)]
    public void TheParserIsTotalOverEveryEntry(string? typed, bool expectedRead, int expectedRequest)
    {
        // The parser reads a REQUEST and decides no range of its own: -20 and
        // 1461 are both read, and ReadingPreferences.NormalizeContentWidth is the
        // single owner that turns -20 into the floor. Splitting the clamp across
        // both would be the start of two policies for one setting.
        Assert.Equal(expectedRead, MainWindowViewModel.TryParseContentWidth(typed, out var request));
        Assert.Equal(expectedRequest, request);
    }

    [Fact]
    public void AnEntryTooLargeForAWidthIsClampedBeforeItIsNarrowed()
    {
        // long.MaxValue's decimal form parses, and the request it names has to
        // survive the narrowing to int intact — an unchecked cast would have
        // wrapped it into some arbitrary width, possibly a small positive one
        // that then looked like a deliberate choice.
        Assert.True(
            MainWindowViewModel.TryParseContentWidth(
                long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
                out var request));
        Assert.Equal(int.MaxValue, request);

        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);
        viewModel.ContentWidthText = long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
        viewModel.CommitContentWidthText();

        Assert.Equal(ReadingPreferences.MaxContentWidth, viewModel.ReadingPreferences.ContentWidth);
        Assert.Equal("8192", viewModel.ContentWidthText);
    }

    [Fact]
    public void TheEntryReadsTheSameInEveryLanguage()
    {
        // The text is round-tripped through the parser, so it is formatted
        // culture-invariantly on purpose: a locale that printed "1 461" or
        // "1.461" would produce a field that could not re-read itself.
        var russian = CreateViewModel(OperatorConfiguredContentWidth, AppLanguage.Russian);

        Assert.Equal("1461", russian.ContentWidthText);

        russian.ContentWidthText = "2048";
        russian.CommitContentWidthText();

        Assert.Equal(2048, russian.ReadingPreferences.ContentWidth);
        Assert.Equal("2048", russian.ContentWidthText);
    }

    [Fact]
    public void TheWidthRowCarriesTheEntryAndItsCommitWiring()
    {
        var readingSettings = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "..",
            "src",
            "MarkMello.Presentation",
            "Views",
            "ReadingSettingsPanelView.axaml"));

        // Sanity: the file really is the reading panel, so a path that silently
        // resolved to something else cannot make the assertions below vacuous.
        Assert.Contains("GroupName=\"ReadingWidth\"", readingSettings, StringComparison.Ordinal);

        var entryIndex = readingSettings.IndexOf(
            "Text=\"{Binding ContentWidthText, Mode=TwoWay}\"",
            StringComparison.Ordinal);
        Assert.True(entryIndex >= 0, "The width entry's two-way binding is missing.");

        // Scope every remaining assertion to the ONE element, so none of them can
        // be satisfied by a stranger elsewhere in the panel.
        var elementStart = readingSettings.LastIndexOf("<TextBox", entryIndex, StringComparison.Ordinal);
        Assert.True(elementStart >= 0, "The width entry binding is not on a TextBox.");

        var elementEnd = readingSettings.IndexOf("/>", entryIndex, StringComparison.Ordinal);
        Assert.True(elementEnd > elementStart, "The width entry's TextBox is not self-closing.");

        var entryElement = readingSettings[elementStart..elementEnd];

        // Commit is Enter and focus loss, and nothing else: no TextChanged, no
        // per-keystroke handler.
        Assert.Contains("KeyDown=\"OnContentWidthEntryKeyDown\"", entryElement, StringComparison.Ordinal);
        Assert.Contains("LostFocus=\"OnContentWidthEntryLostFocus\"", entryElement, StringComparison.Ordinal);
        Assert.DoesNotContain("TextChanged", readingSettings, StringComparison.Ordinal);

        // An input with no visible label of its own needs an accessible name, and
        // the row's own label is it.
        Assert.Contains(
            "AutomationProperties.Name=\"{Binding ReadingWidthLabel}\"",
            entryElement,
            StringComparison.Ordinal);
    }

    private static MainWindowViewModel CreateViewModel(
        int contentWidth,
        AppLanguage language = AppLanguage.English)
    {
        var viewModel = new MainWindowViewModel(
            new OpenDocumentUseCase(new StubDocumentLoader()),
            new SaveDocumentUseCase(new RecordingDocumentSaver()),
            new StubFilePicker(),
            new StubCommandLineActivation(),
            new LocalizationService(language),
            new InMemorySettingsStore(),
            new RecordingThemeService(),
            new RecordingStartupMetrics(),
            new RenderMarkdownDocumentUseCase(new TestMarkdownRenderer()),
            new StubUpdateService(),
            new MarkdigTableCellSourceEditor());

        viewModel.ContentWidthSetting = contentWidth;

        Assert.Equal(contentWidth, viewModel.ReadingPreferences.ContentWidth);
        return viewModel;
    }
}
