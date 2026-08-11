using System;
using System.IO;
using Xunit;

namespace MarkMello.Applicate.Tests;

/// <summary>
/// The reading settings panel discloses a clamped width
/// (bugs/2026-07-27-content-width-setting-silently-clamped-to-viewport.md), but
/// the disclosure is only as live as its writer. The view model side is covered
/// by MarkMello.Presentation.Tests.ReadingWidthDisclosureTests; what those tests
/// cannot see is whether anything in the shipped application ever writes the
/// value they exercise. Delete the one hand-off line and every one of them still
/// passes while the panel goes permanently mute — which is exactly the state the
/// feature was found in before this guard existed.
/// </summary>
/// <remarks>
/// Source text rather than behaviour because ApplyColumnWidth needs a live
/// Avalonia host with real Bounds; the same idiom the surrounding suite already
/// uses for host-side wiring it cannot instantiate.
/// </remarks>
public sealed class ApplicateViewerContentWidthHandoffTests
{
    [Fact]
    public void ApplyColumnWidthHandsTheClampedWidthToTheViewModel()
    {
        var body = ExtractMethodBody(ReadViewerCodeBehind(), "private void ApplyColumnWidth(");

        Assert.Contains("_viewModel.DeliveredContentWidth = visibleContentWidth;", body, StringComparison.Ordinal);
    }

    [Fact]
    public void TheHandoffReusesTheClampItAlreadyRanRatherThanReclampingTheWidth()
    {
        var body = ExtractMethodBody(ReadViewerCodeBehind(), "private void ApplyColumnWidth(");

        // The value handed over is the one ClampManualContentWidth already
        // produced. A second CalculateAvailableContentWidth call here would be a
        // third evaluation of a policy that already disagrees between this
        // surface and edit-preview, which is the divergence the record warns
        // about — so the absence is the point, not an accident.
        Assert.Equal(1, CountOccurrences(body, "ClampManualContentWidth("));
        Assert.DoesNotContain("CalculateAvailableContentWidth(", body, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyTheActiveConsumerReportsTheDeliveredWidth()
    {
        var body = ExtractMethodBody(ReadViewerCodeBehind(), "private void ApplyColumnWidth(");

        // The inactive viewer keeps stale Bounds and still receives cascaded
        // PropertyChanged, so an ungated write would let it report a width for a
        // layout it is not performing. The same guard already protects the web
        // surface's AvailableContentWidth write; this asserts the view model
        // write is inside it and not after it.
        var guard = body.IndexOf(
            "if (_sharedHost is not null && _isAttachedToHost && IsEffectivelyVisible)",
            StringComparison.Ordinal);
        Assert.True(guard >= 0, "The active-consumer guard should exist.");

        var guardedBlock = ExtractMethodBody(body[guard..], "if (");
        Assert.Contains("_viewModel.DeliveredContentWidth", guardedBlock, StringComparison.Ordinal);
    }

    private static string ReadViewerCodeBehind()
        => File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "..",
            "..",
            "..",
            "..",
            "..",
            "src",
            "MarkMello.Applicate.Desktop",
            "Views",
            "ApplicateViewerView.cs"));

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (index >= 0)
        {
            count++;
            index = haystack.IndexOf(needle, index + needle.Length, StringComparison.Ordinal);
        }

        return count;
    }

    private static string ExtractMethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} should exist.");

        var braceStart = source.IndexOf('{', start);
        Assert.True(braceStart >= 0, $"{signature} should have a body.");

        var depth = 0;
        for (var index = braceStart; index < source.Length; index++)
        {
            depth += source[index] switch
            {
                '{' => 1,
                '}' => -1,
                _ => 0,
            };

            if (depth == 0)
            {
                return source[braceStart..(index + 1)];
            }
        }

        throw new InvalidOperationException($"{signature} body was not closed.");
    }
}
