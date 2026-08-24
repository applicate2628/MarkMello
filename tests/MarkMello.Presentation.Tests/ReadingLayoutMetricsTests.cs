using MarkMello.Domain;
using MarkMello.Presentation.ViewModels;

namespace MarkMello.Presentation.Tests;

public sealed class ReadingLayoutMetricsTests
{
    [Fact]
    public void GetDocumentColumnMaxWidthAddsDocumentHorizontalPaddingToUsefulContentWidth()
    {
        var preferences = ReadingPreferences.Default with { ContentWidth = ReadingPreferences.WideContentWidth };

        var maxWidth = ReadingLayoutMetrics.GetDocumentColumnMaxWidth(preferences);

        Assert.Equal(1224d, maxWidth);
    }

    [Fact]
    public void GetDocumentHorizontalPaddingMatchesCanonicalConstantWhenContentWidthIsNormalized()
    {
        // F-02 fix: when ContentWidth is one of the named presets the
        // formula collapses to the canonical horizontal padding constant.
        var preferences = ReadingPreferences.Default with { ContentWidth = ReadingPreferences.MediumContentWidth };

        var horizontalPadding = ReadingLayoutMetrics.GetDocumentHorizontalPadding(preferences);

        Assert.Equal(ReadingLayoutMetrics.DocumentHorizontalPadding, horizontalPadding);
    }

    [Fact]
    public void GetDocumentHorizontalPaddingCompensatesForUnnormalizedContentWidth()
    {
        // F-02 fix: when the active ContentWidth differs from the
        // Normalize(...) result, the formula widens the padding so the
        // rendered column still reaches the canonical max width.
        var preferences = ReadingPreferences.Default with { ContentWidth = 319 };
        // The width is genuinely out of range, so normalization still raises it
        // to the persisted floor before the compensation formula is applied.
        var normalized = ReadingPreferences.Normalize(preferences);
        Assert.Equal(ReadingPreferences.MinContentWidth, normalized.ContentWidth);

        var horizontalPadding = ReadingLayoutMetrics.GetDocumentHorizontalPadding(preferences);

        Assert.Equal(
            145d,
            horizontalPadding);
    }
}
