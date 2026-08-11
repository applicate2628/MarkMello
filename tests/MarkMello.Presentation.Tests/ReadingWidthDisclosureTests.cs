using MarkMello.Application.Abstractions;
using MarkMello.Application.UseCases;
using MarkMello.Domain;
using MarkMello.Infrastructure.Markdown;
using MarkMello.Presentation.Localization;
using MarkMello.Presentation.ViewModels;

namespace MarkMello.Presentation.Tests;

/// <summary>
/// bugs/2026-07-27-content-width-setting-silently-clamped-to-viewport.md.
/// </summary>
/// <remarks>
/// The clamp is correct, deliberate, and documented at
/// <see cref="ReadingPreferences"/>: "the render path re-clamps to the live
/// viewport". Nothing here tests or duplicates it. What is tested is the part
/// that was missing: whether the reading settings panel TELLS the reader that
/// his configured width is not the width he is getting, and — just as
/// important — whether it stays quiet when it has no business speaking.
/// </remarks>
public sealed class ReadingWidthDisclosureTests
{
    // The operator's own measured case, from the record: settings.json carries
    // contentWidth 1461; at his window the delivered text column was 880.8.
    private const int OperatorConfiguredContentWidth = 1461;
    private const double OperatorDeliveredContentWidth = 880.8;

    [Fact]
    public void ARowWithNoMatchingPresetStillStatesTheConfiguredWidth()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        // Precondition, not decoration: this is exactly the state that made the
        // row mute. If one of the presets happened to match, the row would have
        // had a checked segment and the readout would be redundant.
        Assert.False(viewModel.IsNarrowWidthSelected);
        Assert.False(viewModel.IsMediumWidthSelected);
        Assert.False(viewModel.IsWideWidthSelected);

        Assert.Equal("1461px", viewModel.ContentWidthLabel);
    }

    [Fact]
    public void AWidthTheViewportCannotExpressIsDisclosed()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        // Precondition: the viewport must actually be short of the configured
        // width, or the assertion below would pass for the wrong reason.
        Assert.True(
            OperatorDeliveredContentWidth < OperatorConfiguredContentWidth,
            "The reported viewport must be narrower than the configured width, "
            + "or nothing is being withheld and there is nothing to disclose.");

        viewModel.DeliveredContentWidth = OperatorDeliveredContentWidth;

        Assert.True(viewModel.IsContentWidthConstrained);
        // The configured width is still stated in full — the setting is not lost.
        Assert.Equal("1461px", viewModel.ContentWidthLabel);
        // ...and the reader is told what he is actually getting instead.
        Assert.Contains("880", viewModel.ContentWidthConstraintHint, StringComparison.Ordinal);
        Assert.Contains("kept", viewModel.ContentWidthConstraintHint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AWidthTheViewportCanExpressIsNotDisclosedAsConstrained()
    {
        var viewModel = CreateViewModel(ReadingPreferences.MediumContentWidth);

        viewModel.DeliveredContentWidth = 1600;

        Assert.False(viewModel.IsContentWidthConstrained);
        Assert.Equal(string.Empty, viewModel.ContentWidthConstraintHint);
        Assert.Equal("820px", viewModel.ContentWidthLabel);
    }

    [Fact]
    public void AnUnreportedViewportProducesNoClaimAtAll()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);

        // Nothing has written DeliveredContentWidth. The panel must not invent a
        // verdict about a viewport nobody measured — even though the configured
        // width here is one that most windows genuinely cannot honour.
        Assert.True(double.IsNaN(viewModel.DeliveredContentWidth));
        Assert.False(viewModel.IsContentWidthConstrained);
        Assert.Equal(string.Empty, viewModel.ContentWidthConstraintHint);
    }

    // bugs/2026-08-11-the-width-disclosure-can-state-a-permanently-false-claim.md,
    // the cheap half of its falsifying probe. This records the PRECONDITION only and
    // deliberately asserts the predicate's CURRENT answer: on a genuine shortfall a
    // sub-pixel gap is a real gap and TRUE is the right verdict, exactly as the
    // (1461, 1460.9) row above already pins. The defect is not here -- it is that the
    // width-drag commit path can manufacture this exact input pair out of its own
    // rounding, which is asserted where that round trip lives
    // (ApplicateViewerViewTests.AWideningDragAtAFractionalCeilingDoesNotManufactureAConstraint).
    [Fact]
    public void ASubPixelShortfallIsReportedAsAConstraint()
    {
        Assert.True(MainWindowViewModel.IsContentWidthConstrainedAt(881, 880.8));
    }

    [Theory]
    // Never reported, or reported as something that is not a width at all.
    [InlineData(1461, double.NaN, false)]
    [InlineData(1461, double.PositiveInfinity, false)]
    [InlineData(1461, double.NegativeInfinity, false)]
    // A measure taken before layout, or an over-subtracted reservation. Both are
    // below the floor a persistable width can take, so neither describes a column
    // this application would render, and neither licenses a claim.
    [InlineData(1461, 0d, false)]
    [InlineData(1461, -1d, false)]
    [InlineData(1461, 319d, false)]
    // At the floor and genuinely truncating.
    [InlineData(1461, 320d, true)]
    // Just short, exactly met, and with room to spare.
    [InlineData(1461, 1460.9d, true)]
    [InlineData(1461, 1461d, false)]
    [InlineData(1461, 1462d, false)]
    // Floor configured, floor available: the resizer floor is a width the user
    // can ask for and get, so it is his choice and nothing is imposed. This is
    // the same two-ended reading of the clamp the width-handle commit policy
    // uses — only the ceiling end is an imposition.
    [InlineData(320, 320d, false)]
    public void ConstraintPredicateIsTotalOverEveryReportedWidth(
        int configuredContentWidth,
        double deliveredContentWidth,
        bool expected)
    {
        // The 319/320 rows above are the floor boundary written as literals so
        // xUnit sees compile-time doubles. Pin them to the constant they mean, so
        // a future change to the persistable floor fails here loudly instead of
        // leaving the boundary rows quietly testing the wrong number.
        Assert.Equal(320, ReadingPreferences.MinContentWidth);

        Assert.Equal(
            expected,
            MainWindowViewModel.IsContentWidthConstrainedAt(configuredContentWidth, deliveredContentWidth));
    }

    [Theory]
    [InlineData(880.8, 880)]
    [InlineData(880.0, 880)]
    [InlineData(880.999, 880)]
    public void TheDeliveredWidthIsFlooredSoItNeverOverstates(double deliveredContentWidth, int expected)
        => Assert.Equal(expected, MainWindowViewModel.GetWholePixelContentWidth(deliveredContentWidth));

    [Fact]
    public void CrossingIntoAndOutOfTheConstraintNotifiesTheBoundControls()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);
        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        viewModel.DeliveredContentWidth = OperatorDeliveredContentWidth;

        Assert.Contains(nameof(MainWindowViewModel.IsContentWidthConstrained), names);
        Assert.Contains(nameof(MainWindowViewModel.ContentWidthConstraintHint), names);

        names.Clear();
        viewModel.DeliveredContentWidth = 2000;

        Assert.False(viewModel.IsContentWidthConstrained);
        Assert.Contains(nameof(MainWindowViewModel.IsContentWidthConstrained), names);
        Assert.Contains(nameof(MainWindowViewModel.ContentWidthConstraintHint), names);
    }

    [Fact]
    public void AResizeThatChangesNothingVisibleNotifiesNothing()
    {
        // DeliveredContentWidth is written from layout: a window drag, a size
        // change, every frame of a width-handle drag. The input is continuous and
        // the disclosure is a step function, so a resize that leaves the verdict
        // and the displayed number alone must stay silent. A per-frame
        // PropertyChanged storm through an open panel would be a regression, and
        // this is the guard against re-introducing one.
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);
        viewModel.DeliveredContentWidth = 880.8;

        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        // Still constrained, and still 880 whole pixels delivered.
        viewModel.DeliveredContentWidth = 880.9;

        Assert.True(viewModel.IsContentWidthConstrained);
        Assert.Contains(nameof(MainWindowViewModel.DeliveredContentWidth), names);
        Assert.DoesNotContain(nameof(MainWindowViewModel.IsContentWidthConstrained), names);
        Assert.DoesNotContain(nameof(MainWindowViewModel.ContentWidthConstraintHint), names);
    }

    [Fact]
    public void ARepeatedUnreportedWidthNotifiesNothing()
    {
        // The setter short-circuits on double.Equals rather than ==, and NaN is
        // the ONE value where the two disagree: NaN == NaN is false, so an ==
        // setter would fall through and notify on every repeat of the "nobody has
        // measured this yet" report. The property's default IS NaN and every
        // surface that cannot measure reports NaN again, so that is a live path,
        // not a curiosity. Without this test the choice of .Equals was documented
        // in a comment and enforced by nothing.
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);
        Assert.True(
            double.IsNaN(viewModel.DeliveredContentWidth),
            "The unreported default must be NaN, or this test is not exercising "
            + "the value where .Equals and == disagree.");

        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        viewModel.DeliveredContentWidth = double.NaN;
        viewModel.DeliveredContentWidth = double.NaN;

        Assert.Empty(names);

        // Positive control: the subscription above is live, so the silence
        // asserted just now is the setter short-circuiting and not a test that
        // could never have observed anything.
        viewModel.DeliveredContentWidth = OperatorDeliveredContentWidth;
        Assert.Contains(nameof(MainWindowViewModel.DeliveredContentWidth), names);
    }

    [Fact]
    public void ChangingTheConfiguredWidthRefreshesTheReadoutAndTheVerdict()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);
        viewModel.DeliveredContentWidth = 900;
        Assert.True(viewModel.IsContentWidthConstrained);

        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        // Pick a preset the reported viewport CAN honour.
        viewModel.IsNarrowWidthSelected = true;

        Assert.Equal("640px", viewModel.ContentWidthLabel);
        Assert.False(viewModel.IsContentWidthConstrained);
        Assert.Contains(nameof(MainWindowViewModel.ContentWidthLabel), names);
        Assert.Contains(nameof(MainWindowViewModel.IsContentWidthConstrained), names);
        Assert.Contains(nameof(MainWindowViewModel.ContentWidthConstraintHint), names);
    }

    [Fact]
    public void TheConstraintSentenceIsLocalized()
    {
        var english = CreateViewModel(OperatorConfiguredContentWidth);
        english.DeliveredContentWidth = OperatorDeliveredContentWidth;

        var russian = CreateViewModel(OperatorConfiguredContentWidth, AppLanguage.Russian);
        russian.DeliveredContentWidth = OperatorDeliveredContentWidth;

        Assert.Contains("kept", english.ContentWidthConstraintHint, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("сохранена", russian.ContentWidthConstraintHint, StringComparison.Ordinal);
        Assert.Contains("880", russian.ContentWidthConstraintHint, StringComparison.Ordinal);
    }

    [Fact]
    public void SwitchingLanguageRefreshesTheConstraintSentence()
    {
        var viewModel = CreateViewModel(OperatorConfiguredContentWidth);
        viewModel.DeliveredContentWidth = OperatorDeliveredContentWidth;

        var names = new List<string?>();
        viewModel.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        viewModel.SelectedLanguageOption =
            viewModel.LanguageOptions.Single(option => option.Language == AppLanguage.Russian);

        Assert.Contains(nameof(MainWindowViewModel.ContentWidthConstraintHint), names);
        Assert.Contains("сохранена", viewModel.ContentWidthConstraintHint, StringComparison.Ordinal);
    }

    [Fact]
    public void TheWidthRowBindsBothHalvesOfTheDisclosure()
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

        // Half one: the configured width is stated, in the panel's own readout
        // idiom, whether or not a preset matches it.
        //
        // That readout was a read-only TextBlock bound to ContentWidthLabel until
        // the width row gained a numeric entry; the entry now IS the readout and
        // states the same quantity (ReadingWidthEntryTests pins ContentWidthText
        // against ContentWidthLabel, and pins the entry to the CONFIGURED width
        // rather than the delivered one). Retargeted rather than dropped: what
        // must not regress is that the row is never mute about the width in
        // force, not which control carries the number.
        Assert.Contains(
            "Text=\"{Binding ContentWidthText, Mode=TwoWay}\"",
            readingSettings,
            StringComparison.Ordinal);
        Assert.Contains(
            "Classes=\"mm-settings-number\"",
            readingSettings,
            StringComparison.Ordinal);

        // Half two: when the viewport cannot express it, the row says so — inside
        // the width row, in the panel's own hint idiom, and only then.
        Assert.Contains(
            "IsVisible=\"{Binding IsContentWidthConstrained}\"",
            readingSettings,
            StringComparison.Ordinal);
        Assert.Contains(
            "Text=\"{Binding ContentWidthConstraintHint}\"",
            readingSettings,
            StringComparison.Ordinal);

        // Everything above proves the four strings are somewhere in the file. The
        // rest of this test proves they are on ONE element, which is the part that
        // actually makes the row behave.
        //
        // This used to compare the index of the FIRST TextWrapping="Wrap" in the
        // whole file against the index of the binding. That passed only because
        // the file happened to contain exactly one such attribute: the moment any
        // element above the width row gained TextWrapping="Wrap", the assertion
        // would have gone vacuous — still green, but no longer capable of failing
        // when the constraint sentence itself lost its wrap. Scope it to the
        // element instead, so it cannot be satisfied by a stranger.
        var constraintIndex = readingSettings.IndexOf(
            "Text=\"{Binding ContentWidthConstraintHint}\"",
            StringComparison.Ordinal);
        Assert.True(constraintIndex >= 0, "The constraint sentence binding is missing.");

        var elementStart = readingSettings.LastIndexOf("<TextBlock", constraintIndex, StringComparison.Ordinal);
        Assert.True(elementStart >= 0, "The constraint sentence is not inside a TextBlock.");

        var elementEnd = readingSettings.IndexOf("/>", constraintIndex, StringComparison.Ordinal);
        Assert.True(elementEnd > elementStart, "The constraint sentence's TextBlock is not self-closing.");

        var constraintElement = readingSettings[elementStart..elementEnd];

        // The sentence wraps rather than being cut off by the class's default
        // CharacterEllipsis trimming, which would hide the delivered number.
        Assert.Contains("TextWrapping=\"Wrap\"", constraintElement, StringComparison.Ordinal);

        // ...and the same element is the one gated on the verdict, so the sentence
        // cannot appear while nothing is being withheld.
        Assert.Contains(
            "IsVisible=\"{Binding IsContentWidthConstrained}\"",
            constraintElement,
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
