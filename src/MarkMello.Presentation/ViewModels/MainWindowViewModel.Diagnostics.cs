using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarkMello.Domain.Diagnostics;

namespace MarkMello.Presentation.ViewModels;

/// <summary>
/// Document-health banner. Whenever the active document changes the host scans the
/// loaded markdown with <see cref="MarkdownMathHealthAnalyzer"/> and reports only the
/// defect shapes admitted by <see cref="IsReportable"/>. The banner itself never writes;
/// its review action opens the separately pinned in-memory review sheet.
/// <para>
/// No scan or dismissal writes to disk, creates a sidecar, mutates the editor buffer,
/// or reloads the document.
/// </para>
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>
    /// Number of defects from the last scan that <see cref="IsReportable"/> admits.
    /// The analyzer reports every shape it detects and offers no count of its own;
    /// which of them reaches the reader is decided here, by <see cref="IsReportable"/>.
    /// </summary>
    private int _reportableDefectCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDocumentHealthBannerVisible))]
    [NotifyCanExecuteChangedFor(nameof(OpenDocumentHealthReviewCommand))]
    private bool _isDocumentHealthDismissed;

    public bool HasDocumentMathDefects => _reportableDefectCount > 0;

    public int DocumentMathDefectCount => _reportableDefectCount;

    public bool IsDocumentHealthBannerVisible
        => HasDocumentMathDefects && !IsDocumentHealthDismissed;

    public string DocumentHealthBannerText => _localization["DocumentHealthBannerNotice"];

    public string DocumentHealthBannerTooltip => _localization["DocumentHealthBannerTooltip"];

    public string DocumentHealthDismissLabel => _localization["DocumentHealthDismiss"];

    /// <summary>
    /// Re-scan the currently loaded document and refresh the banner. Called by the
    /// host whenever the active document changes (open / tab-switch / reload).
    /// Synchronous by contract: it is a pure string analysis with no I/O, called
    /// inline from a <c>PropertyChanged</c> handler, so the surface has no loading
    /// state to represent. Making it asynchronous would require adding one.
    /// </summary>
    public void AnalyzeCurrentDocumentHealth()
    {
        var text = Document?.Content;
        _reportableDefectCount = string.IsNullOrEmpty(text)
            ? 0
            : CountReportableDefects(MarkdownMathHealthAnalyzer.Analyze(text));
        IsDocumentHealthDismissed = false;
        // Single per-document reset point, so the review sheet's pin cannot outlive the
        // document it was taken from. A sheet left open across a document change would be
        // offering a change to text that is no longer on screen.
        CloseDocumentHealthReviewCore();
        RaiseDocumentHealthBindings();
    }

    /// <summary>
    /// The single rule deciding whether a detected defect is worth a reader's
    /// attention. Measured over ~29,600 markdown documents, the analyzer's original
    /// output shapes have wildly different precision:
    /// <list type="bullet">
    /// <item><c>WrappedInlineMath</c> (a formula split across two source lines) — 4
    /// genuine in ~935.</item>
    /// <item><c>LatexDisplayMath</c> on ONE line, <c>\[ … \]</c> — 7 genuine in 73;
    /// the rest are escaped literal brackets in prose, e.g. <c>\[OCR unreadable: …\]</c>.</item>
    /// <item><c>LatexDisplayMath</c> spanning a MULTI-LINE <c>\[</c> block — 56 genuine
    /// in 58; a bare <c>\[</c> alone on its line closed by a bare <c>\]</c> alone on its
    /// line is not a plausible way to escape a bracket.</item>
    /// </list>
    /// Of those original shapes, only the last earns the reader's attention, and
    /// <see cref="MarkdownMathDefect.JoinedLineCount"/> separates it exactly: the
    /// single-line branch records 1 and the unterminated branch records 1, while the
    /// multi-line branch records the span, which is always ≥ 2.
    /// <para>
    /// The two range-repair kinds are reportable only when the analyzer actually minted
    /// a complete repair for the defect. <c>WrappedInlineMath</c> remains hidden even if
    /// a future producer accidentally attaches a token.
    /// </para>
    /// </summary>
    private static bool IsReportable(MarkdownMathDefect defect)
        => defect.Kind switch
        {
            MarkdownMathDefectKind.LatexDisplayMath => defect.JoinedLineCount > 1,
            MarkdownMathDefectKind.BareParenthesizedInlineMath
                or MarkdownMathDefectKind.CorruptedLatexCommandEscape
                => defect.DelimiterFixes.Count > 0,
            _ => false,
        };

    private static int CountReportableDefects(MarkdownMathHealthResult health)
    {
        var count = 0;
        foreach (var defect in health.Defects)
        {
            if (IsReportable(defect))
            {
                count++;
            }
        }

        return count;
    }

    // DocumentHealthBannerText / -Tooltip / -DismissLabel are language-dependent
    // only; a document scan cannot change them, so the language-change refresh in
    // MainWindowViewModel.Localization.cs is their single owner.
    private void RaiseDocumentHealthBindings()
    {
        OnPropertyChanged(nameof(HasDocumentMathDefects));
        OnPropertyChanged(nameof(DocumentMathDefectCount));
        OnPropertyChanged(nameof(IsDocumentHealthBannerVisible));
        // The banner is the review sheet's only entry point, so its visibility is half of
        // that command's CanExecute.
        OpenDocumentHealthReviewCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void DismissDocumentHealthBanner() => IsDocumentHealthDismissed = true;
}
