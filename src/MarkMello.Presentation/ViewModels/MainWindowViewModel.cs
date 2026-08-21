using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarkMello.Application.Abstractions;
using MarkMello.Application.Diagnostics;
using MarkMello.Application.Updates;
using MarkMello.Application.UseCases;
using MarkMello.Domain;
using MarkMello.Domain.Diagnostics;
using MarkMello.Presentation.Diagnostics;
using MarkMello.Presentation.Localization;
using System.Globalization;
using System.Reflection;
using System.ComponentModel;

namespace MarkMello.Presentation.ViewModels;

public sealed class ThemeTransitionStartingEventArgs(ThemeMode targetEffectiveTheme) : EventArgs
{
    public ThemeMode TargetEffectiveTheme { get; } = targetEffectiveTheme;
}

/// <summary>
/// View model главного окна. Отвечает за state machine (NoDocument/Viewing/LoadError),
/// тему, reading preferences, команды open/reload, lazy edit mode и dirty/save flow.
/// </summary>
public partial class MainWindowViewModel : ObservableObject
{
    private readonly OpenDocumentUseCase _openDocument;
    private readonly SaveDocumentUseCase _saveDocument;
    private readonly IFilePicker _filePicker;
    private readonly IDocumentExporter? _documentExporter;
    private readonly ICommandLineActivation _commandLine;
    private readonly ILocalizationService _localization;
    private readonly ISettingsStore _settings;
    private readonly IThemeService _themeService;
    private readonly IStartupMetrics _startupMetrics;
    private readonly RenderMarkdownDocumentUseCase _renderMarkdown;
    private readonly IUpdateService _updateService;
    private readonly IImageSourceResolver? _imageSourceResolver;
    private readonly IRendererReadinessService? _rendererReadiness;
    private MarkdownSource? _pendingDeferredRenderedDocument;

    private bool _documentModelReadyMarked;
    private bool _readableDocumentMarked;
    private bool _secondaryFeaturesMarked;
    private bool _editorActivationMarked;
    private string? _currentPath;
    private readonly object _openingPathsGate = new();
    private readonly Dictionary<string, int> _openingPathCounts = new(StringComparer.OrdinalIgnoreCase);

    // Document-load currency. Every load REQUEST takes a ticket; every PUBLISH of current-document
    // identity bumps the epoch. A load may publish only while its ticket is still the epoch --
    // "newest wins", independent of which load finishes first.
    //
    // NOT _currentPath equality: that is a derived mirror with six writers, and for a fresh open
    // target != current is the NORMAL state until the publish lands, so a path-equality guard would
    // veto every ordinary open. NOT a _currentPath snapshot-compare either: with requests A then B,
    // if older A completes first it would publish (snapshot unchanged) and newer B would then bail --
    // first-completer-wins, a NEW wrongness. A monotonic counter gives newest-wins in both
    // completion orders. Pure event-ordered state, no timing (no-timers law).
    private long _documentLoadEpoch;
    private Func<Task>? _pendingDirtyAction;
    // Fired ONLY when the user cancels the dirty prompt; lets a queued
    // tab-switch revert the tab strip to the previous document (the service
    // committed the click before the prompt opened). Cleared on every
    // resolution via ClearDirtyPromptState, so it can never fire stale.
    private Action? _pendingDirtyCancelAction;
    private readonly bool _showCustomTitleBar = OperatingSystem.IsWindows();
    private readonly string _aboutVersion;
    private readonly string _aboutLicense = "GPLv3";
    private readonly string _aboutForkAuthor;
    private readonly string _aboutRepositoryUrl;
    private AppUpdatePackage? _availableUpdatePackage;
    // WHICH release the user dismissed, not a bare "dismissed" bool: the periodic 5-min re-check
    // re-enters UpdateAvailable/DownloadReady with the SAME release, and a bool got blindly
    // recomputed there, resurrecting a banner the user had closed. A genuinely newer release has a
    // different tag and therefore shows again on its own.
    private string? _dismissedUpdateReleaseTag;
    private LightPaletteMode _selectedLightPalette = LightPaletteMode.White;
    private ReadingPreferences _lastNotifiedReadingPreferences = ReadingPreferences.Default;
    private const ThemeMode DefaultResetTheme = ThemeMode.Light;

    public event EventHandler? CloseRequested;

    /// <summary>
    /// Raised immediately BEFORE a document load mutates
    /// <see cref="Document"/>. The Applicate airspace compositor
    /// subscribes to raise the active surface's transition cover FIRST, so the
    /// synchronous teardown that follows happens UNDER the cover instead of as
    /// a visible staged teardown. Presentation-layer event so the VM keeps no
    /// dependency on the Applicate-side compositor.
    /// </summary>
    public event EventHandler? DocumentTransitionStarting;

    /// <summary>
    /// Raised immediately BEFORE a user-driven theme/palette change mutates
    /// Avalonia's effective theme. Applicate uses it to cover the native
    /// WebView until the renderer acks the matching theme paint.
    /// </summary>
    public event EventHandler<ThemeTransitionStartingEventArgs>? ThemeTransitionStarting;

    /// <summary>
    /// Raised only when a reading-mode in-place edit is discarded after its
    /// persisted baseline has been republished. The desktop bridge uses this to
    /// re-render the distinct primed edit-preview host, whose DOM intentionally
    /// does not observe inactive editor-session changes.
    /// </summary>
    public event EventHandler<MarkdownSource>? InPlaceEditDiscarded;

    /// <summary>
    /// Raised immediately BEFORE <see cref="DiscardEditorChanges"/> republishes the
    /// persisted baseline into <see cref="Document"/> after a reading-mode in-place
    /// edit is discarded. That republish is a same-path CONTENT update — the reader
    /// stays on the document they were already reading — so the host's airspace
    /// compositor must suppress its document-switch cover for exactly that one
    /// change; raising the cover would flash a "disappear / reappear" over a
    /// document that never left the screen, the same flicker the live-edit path
    /// already avoids. A real tab switch or F5 does not raise this and is
    /// unaffected. One-shot: the compositor consumes it on the next document change.
    /// </summary>
    public event EventHandler? SuppressNextDocumentReveal;

    public MainWindowViewModel(
        OpenDocumentUseCase openDocument,
        SaveDocumentUseCase saveDocument,
        IFilePicker filePicker,
        ICommandLineActivation commandLine,
        ILocalizationService localization,
        ISettingsStore settings,
        IThemeService themeService,
        IStartupMetrics startupMetrics,
        RenderMarkdownDocumentUseCase renderMarkdown,
        IUpdateService updateService,
        ITableCellSourceEditor tableCellSourceEditor,
        IImageSourceResolver? imageSourceResolver = null,
        IRendererReadinessService? rendererReadiness = null,
        IDocumentExporter? documentExporter = null)
    {
        _openDocument = openDocument;
        _saveDocument = saveDocument;
        _filePicker = filePicker;
        _commandLine = commandLine;
        _localization = localization;
        _settings = settings;
        _themeService = themeService;
        _startupMetrics = startupMetrics;
        _renderMarkdown = renderMarkdown;
        _updateService = updateService;
        _tableCellSourceEditor = tableCellSourceEditor;
        _imageSourceResolver = imageSourceResolver;
        _rendererReadiness = rendererReadiness;
        _documentExporter = documentExporter;
        _inDocumentEditCoordinator = new RealtimeInDocumentEditCoordinator();
        _inDocumentEditHost = new InDocumentEditHost(this);
        _aboutVersion = GetProductVersion();
        _aboutForkAuthor = GetAssemblyMetadata("MarkMelloForkAuthor") ?? string.Empty;
        _aboutRepositoryUrl = GetRepositoryUrl();
        _localization.PropertyChanged += OnLocalizationChanged;
        RefreshUpdateStatusTexts();
    }

    public IImageSourceResolver? ImageSourceResolver => _imageSourceResolver;

    public string this[string key] => _localization[key];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWelcome))]
    [NotifyPropertyChangedFor(nameof(IsViewer))]
    [NotifyPropertyChangedFor(nameof(IsError))]
    private ViewState _state = ViewState.NoDocument;

    private MarkdownSource? _document;

    // Hand-rolled (NOT [ObservableProperty]): a same-content reload (F5 / re-open
    // of the current doc / startup tab-restore) assigns a NEW but value-EQUAL
    // MarkdownSource (value record), so the generated value-equality setter
    // short-circuits and raises no PropertyChanged -> the viewer never re-syncs,
    // no render is requested, and the document-switch reveal cover waits out its
    // 8s idle fallback. Publish on REFERENCE identity so every fresh load drives
    // the render request that resolves the cover. OnDocumentChanged (the existing
    // hook) is still invoked, so TOC/summary/title/command-state are identical.
    public MarkdownSource? Document
    {
        get => _document;
        set
        {
            if (ReferenceEquals(_document, value))
            {
                return;
            }

            _document = value;
            OnDocumentChanged(value);
            OnPropertyChanged(nameof(Document));
        }
    }

    [ObservableProperty]
    private string _windowTitle = "MarkMello";

    [ObservableProperty]
    private bool _isDragHovering;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppMenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppExportOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppRecentOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppSettingsOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppAboutOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppUpdatesOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(HasOpenOverlay))]
    [NotifyCanExecuteChangedFor(nameof(OpenDocumentHealthReviewCommand))]
    private ShellOverlayKind _shellOverlay = ShellOverlayKind.None;

    [ObservableProperty]
    private double _readingProgress;

    [ObservableProperty]
    private ThemeMode _theme = ThemeMode.System;

    [ObservableProperty]
    private ReadingPreferences _readingPreferences = ReadingPreferences.Default;

    [ObservableProperty]
    private RenderedMarkdownDocument _renderedDocument = RenderedMarkdownDocument.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsMoonThemeIcon))]
    [NotifyPropertyChangedFor(nameof(ShowsSunThemeIcon))]
    [NotifyPropertyChangedFor(nameof(NextThemeHint))]
    private ThemeMode _effectiveTheme = ThemeMode.Light;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveDocumentContent))]
    [NotifyPropertyChangedFor(nameof(EditToggleLabel))]
    [NotifyPropertyChangedFor(nameof(EditShortcutLabel))]
    [NotifyPropertyChangedFor(nameof(ShowsEditPencilIcon))]
    [NotifyPropertyChangedFor(nameof(ShowsReadEyeIcon))]
    [NotifyPropertyChangedFor(nameof(ShowsAppMenuControl))]
    [NotifyPropertyChangedFor(nameof(IsAppMenuOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppExportOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppRecentOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppSettingsOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppAboutOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppUpdatesOpen))]
    [NotifyPropertyChangedFor(nameof(IsAppOverlayOpen))]
    [NotifyPropertyChangedFor(nameof(HasOpenOverlay))]
    [NotifyPropertyChangedFor(nameof(ShowsDirtySaveButton))]
    [NotifyPropertyChangedFor(nameof(IsUpdateNotificationVisible))]
    private bool _isEditMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveDocumentContent))]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(ShowsDirtySaveButton))]
    private EditorSessionViewModel? _editorSession;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWebViewOccludingModalOpen))]
    [NotifyCanExecuteChangedFor(nameof(OpenDocumentHealthReviewCommand))]
    private bool _isDirtyPromptOpen;

    [ObservableProperty]
    private string _dirtyPromptTitle = string.Empty;

    [ObservableProperty]
    private string _dirtyPromptMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDirtyPromptError))]
    private string _dirtyPromptErrorMessage = string.Empty;

    [ObservableProperty]
    private string _errorTitle = string.Empty;

    [ObservableProperty]
    private string _errorDetails = string.Empty;

    [ObservableProperty]
    private bool _isCheckingForUpdates;

    [ObservableProperty]
    private bool _isDownloadingUpdate;

    // Download progress for the update panel bar. Percent is 0-100; the bar
    // stays indeterminate (sweep) while checking or while a download has no
    // Content-Length, and becomes a real percentage once progress is reported.
    [ObservableProperty]
    private double _downloadProgressPercent;

    [ObservableProperty]
    private bool _isUpdateProgressIndeterminate = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAlwaysOnTopDisabled))]
    private bool _isAlwaysOnTop;

    [ObservableProperty]
    private string _updateStatusTitle = string.Empty;

    [ObservableProperty]
    private string _updateStatusMessage = string.Empty;

    [ObservableProperty]
    private string? _downloadedUpdatePath;

    public object ActiveDocumentContent => IsEditMode && EditorSession is not null ? EditorSession : this;

    public string FileName => EditorSession?.FileName ?? Document?.FileName ?? string.Empty;

    public string TitleFileDisplayName => string.IsNullOrWhiteSpace(FileName)
        ? string.Empty
        : FileName + (IsDirty ? " •" : string.Empty);

    public bool HasDocumentTitle => State == ViewState.Viewing && !string.IsNullOrWhiteSpace(FileName);

    public bool IsWelcome => State == ViewState.NoDocument;

    public bool IsViewer => State == ViewState.Viewing;

    public bool IsError => State == ViewState.LoadError;

    public bool IsDirty => EditorSession?.IsDirty == true;

    /// <summary>
    /// The bridge route for service-driven tab activation. A clean reader uses
    /// the reader fast path; an edit session or a dirty reader session must use
    /// the existing dirty-switch transaction.
    /// </summary>
    public bool NeedsDirtySwitchRouting
        => EditorSession is { } editorSession && (IsEditMode || editorSession.IsDirty);

    public bool ShowsDirtySaveButton => IsEditMode && IsDirty;

    public bool ShowCustomTitleBar => _showCustomTitleBar;

    public bool IsSettingsOpen => ShellOverlay == ShellOverlayKind.ReadingSettings;

    public bool ShowsAppMenuControl => !IsEditMode;

    public bool IsAppMenuOpen => ShowsAppMenuControl && ShellOverlay == ShellOverlayKind.AppMenu;

    public bool IsAppExportOpen => ShowsAppMenuControl && ShellOverlay == ShellOverlayKind.AppExport;

    public bool IsAppRecentOpen => ShowsAppMenuControl && ShellOverlay == ShellOverlayKind.AppRecent;

    public bool IsAppSettingsOpen => ShowsAppMenuControl && ShellOverlay == ShellOverlayKind.AppSettings;

    public bool IsAppAboutOpen => ShowsAppMenuControl && ShellOverlay == ShellOverlayKind.AppAbout;

    public bool IsAppUpdatesOpen => ShowsAppMenuControl && ShellOverlay == ShellOverlayKind.AppUpdates;

    public bool IsAppOverlayOpen => ShowsAppMenuControl
        && ShellOverlay is
            ShellOverlayKind.AppMenu
            or ShellOverlayKind.AppExport
            or ShellOverlayKind.AppRecent
            or ShellOverlayKind.AppSettings
            or ShellOverlayKind.AppAbout
            or ShellOverlayKind.AppUpdates;

    public bool HasOpenOverlay => IsSettingsOpen || IsAppOverlayOpen;

    public bool ShowsReadingStatus => IsViewer && !IsEditMode;

    public bool ShowsMoonThemeIcon => EffectiveTheme != ThemeMode.Dark;

    public bool ShowsSunThemeIcon => EffectiveTheme == ThemeMode.Dark;

    public bool IsOriginalPaletteSelected
    {
        get => _selectedLightPalette != LightPaletteMode.White;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsOriginalPaletteSelected));
                return;
            }

            ApplyLightPalette(LightPaletteMode.Original);
        }
    }

    public bool IsWhitePaletteSelected
    {
        get => _selectedLightPalette == LightPaletteMode.White;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsWhitePaletteSelected));
                return;
            }

            ApplyLightPalette(LightPaletteMode.White);
        }
    }

    public bool ShowsEditPencilIcon => !IsEditMode;

    public bool ShowsReadEyeIcon => IsEditMode;

    public bool ShowsEditToggle => State == ViewState.Viewing && Document is not null;

    public string EditToggleLabel => IsEditMode ? _localization["ModeReading"] : _localization["ModeEdit"];

    public string EditShortcutLabel => IsEditMode ? _localization["ModeReadShortcut"] : _localization["ModeEditShortcut"];

    public string AboutVersion => _aboutVersion;

    public string AboutLicense => _aboutLicense;

    public bool HasAboutForkInfo => !string.IsNullOrWhiteSpace(AboutForkAuthor);

    public string AboutForkAuthor => _aboutForkAuthor;

    public string AboutRepositoryUrl => _aboutRepositoryUrl;

    public bool HasDirtyPromptError => !string.IsNullOrWhiteSpace(DirtyPromptErrorMessage);

    public bool CanCheckForUpdates => !IsCheckingForUpdates && !IsDownloadingUpdate;

    public bool CanDownloadAvailableUpdate
        => _availableUpdatePackage is not null
           && string.IsNullOrWhiteSpace(DownloadedUpdatePath)
           && !IsCheckingForUpdates
           && !IsDownloadingUpdate;

    public bool CanOpenDownloadedUpdate
        => _availableUpdatePackage is not null
           && !string.IsNullOrWhiteSpace(DownloadedUpdatePath)
           && !IsCheckingForUpdates
           && !IsDownloadingUpdate;

    public bool IsUpdateBusy => IsCheckingForUpdates || IsDownloadingUpdate;

    public double UpdateBusyIndicatorOpacity => IsUpdateBusy ? 1.0 : 0.0;

    public double DownloadUpdateActionOpacity
        => _availableUpdatePackage is not null && string.IsNullOrWhiteSpace(DownloadedUpdatePath)
            ? 1.0
            : 0.0;

    public double OpenDownloadedUpdateActionOpacity
        => _availableUpdatePackage is not null && !string.IsNullOrWhiteSpace(DownloadedUpdatePath)
            ? 1.0
            : 0.0;

    public bool CanShowTopLevelUpdateNotification
        => State == ViewState.NoDocument && ShowsAppMenuControl;

    public bool IsUpdateNotificationVisible
        => CanShowTopLevelUpdateNotification
           && _updateStatus is UpdateStatusSnapshot.UpdateAvailableState or UpdateStatusSnapshot.DownloadReadyState
           && !IsUpdateNotificationDismissedForCurrentRelease;

    private bool IsUpdateNotificationDismissedForCurrentRelease
        => _dismissedUpdateReleaseTag is not null
           && string.Equals(
               UpdateReleaseTagOf(_updateStatus),
               _dismissedUpdateReleaseTag,
               StringComparison.Ordinal);

    public bool IsAlwaysOnTopDisabled
    {
        get => !IsAlwaysOnTop;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsAlwaysOnTopDisabled));
                return;
            }

            IsAlwaysOnTop = false;
        }
    }

    public string CheckForUpdatesLabel => IsCheckingForUpdates ? _localization["UpdateChecking"] : _localization["UpdateCheckNow"];

    public string CheckForUpdatesIdleLabel => _localization["UpdateCheckNow"];

    public string CheckForUpdatesBusyLabel => _localization["UpdateChecking"];

    public string DownloadUpdateLabel => IsDownloadingUpdate ? _localization["UpdateDownloading"] : _localization["UpdateDownload"];

    public string DownloadUpdateIdleLabel => _localization["UpdateDownload"];

    public string DownloadUpdateBusyLabel => _localization["UpdateDownloading"];

    public string DownloadedUpdateActionLabel
        => _availableUpdatePackage?.InstallAction switch
        {
            AppUpdateInstallAction.LaunchInstaller => _localization["UpdateLaunchInstaller"],
            AppUpdateInstallAction.OpenDiskImage => _localization["UpdateOpenDmg"],
            AppUpdateInstallAction.RevealFile => _localization["UpdateRevealAppImage"],
            _ => _localization["UpdateOpenDownloaded"]
        };

    public string UpdateStateBadge
        => IsCheckingForUpdates
            ? _localization["UpdateBadgeChecking"]
            : IsDownloadingUpdate
                ? _localization["UpdateBadgeDownloading"]
                : CanOpenDownloadedUpdate
                    ? _localization["UpdateBadgeReady"]
                    : CanDownloadAvailableUpdate
                        ? _localization["UpdateBadgeAvailable"]
                        : _localization["UpdateBadgeManual"];

    public string AppMenuUpdateStateBadge
        => IsDownloadingUpdate
            ? _localization["UpdateBadgeDownloading"]
            : CanOpenDownloadedUpdate
                ? _localization["UpdateBadgeReady"]
                : CanDownloadAvailableUpdate
                    ? _localization["UpdateBadgeAvailable"]
                    : _localization["UpdateBadgeManual"];

    public FontFamilyMode SelectedFontFamilyMode
    {
        get => ReadingPreferences.FontFamily;
        set
        {
            if (ReadingPreferences.FontFamily == value)
            {
                return;
            }

            ApplyReadingPreferences(ReadingPreferences with { FontFamily = value });
        }
    }

    public double FontSizeSetting
    {
        get => ReadingPreferences.FontSize;
        set
        {
            var fontSize = (int)Math.Round(value, MidpointRounding.AwayFromZero);
            if (ReadingPreferences.FontSize == fontSize)
            {
                return;
            }

            ApplyReadingPreferences(ReadingPreferences with { FontSize = fontSize });
        }
    }

    public double LineHeightSetting
    {
        get => ReadingPreferences.LineHeight;
        set
        {
            var normalized = Math.Round(
                value / ReadingPreferences.LineHeightStep,
                MidpointRounding.AwayFromZero) * ReadingPreferences.LineHeightStep;

            if (Math.Abs(ReadingPreferences.LineHeight - normalized) < 0.0001)
            {
                return;
            }

            ApplyReadingPreferences(ReadingPreferences with { LineHeight = normalized });
        }
    }

    public double DocumentColumnMaxWidth => ReadingLayoutMetrics.GetDocumentColumnMaxWidth(ReadingPreferences);

    public double ContentWidthSetting
    {
        get => ReadingPreferences.ContentWidth;
        set
        {
            // Round to 1 px (NOT the step grid) so the manual resizer width persists
            // exactly where the user left it; presets pass exact values unchanged.
            var contentWidth = (int)Math.Round(value, MidpointRounding.AwayFromZero);

            if (ReadingPreferences.ContentWidth == contentWidth)
            {
                return;
            }

            ApplyReadingPreferences(ReadingPreferences with { ContentWidth = contentWidth });
        }
    }

    // NaN = "no surface has reported one". Deliberately not 0: 0 is a width, and
    // a width would license the panel to speak.
    private double _deliveredContentWidth = double.NaN;

    // null = "the width entry is showing the configured width". Anything else is
    // text the user has typed and not yet committed. Deliberately NOT seeded with
    // a formatted default: a second stored copy of the width would have to be
    // kept in step with every writer of the preference, and the one that forgot
    // would put a stale number on screen.
    private string? _contentWidthDraft;

    /// <summary>
    /// The content width the surface that lays the document column out is
    /// actually giving it, in the same units as <see cref="ContentWidthSetting"/>
    /// (text column only, the document's horizontal padding excluded).
    /// <see cref="double.NaN"/> — the default — means no surface has reported
    /// one, and the panel then says nothing about the viewport.
    /// </summary>
    /// <remarks>
    /// This is an INPUT, never a second copy of the clamp. The reduction itself
    /// stays where it is; the settings panel only reports what that owner already
    /// decided. Recomputing the clamp here would create exactly the divergence the
    /// record warns about, since a second clamp of the same policy already exists
    /// on the edit-preview surface with a different formula.
    /// <para>The sole writer is ApplicateViewerView.ApplyColumnWidth, which hands
    /// over the <c>visibleContentWidth</c> local it has already computed — the
    /// result of its own ClampManualContentWidth call — from inside the guard that
    /// makes the ACTIVE consumer the only one allowed to speak for the layout.
    /// That guard is load-bearing: an inactive viewer still receives cascaded
    /// PropertyChanged and would otherwise report this number from its stale
    /// bounds. Note this is NOT the same quantity as the Avalonia property
    /// ApplicateWebMarkdownDocumentView.AvailableContentWidth, which the same
    /// method publishes one branch earlier: that one is the document COLUMN width
    /// and includes the horizontal padding. Two names, two units — do not wire one
    /// to the other.</para>
    /// <para>Writes are expected to be continuous — a layout pass, a window
    /// resize, every frame of a width-handle drag. That is why the setter raises
    /// the two derived properties only when their own values change: the input is
    /// continuous, the disclosure is a step function, and a per-frame
    /// PropertyChanged storm through an open panel would be a regression.</para>
    /// </remarks>
    public double DeliveredContentWidth
    {
        get => _deliveredContentWidth;
        set
        {
            // double.Equals, not ==, so a repeated NaN report short-circuits too
            // (NaN == NaN is false; NaN.Equals(NaN) is true). Guarded by
            // ARepeatedUnreportedWidthNotifiesNothing, which fails if this
            // becomes ==.
            if (_deliveredContentWidth.Equals(value))
            {
                return;
            }

            var wasConstrained = IsContentWidthConstrained;
            var previousHint = ContentWidthConstraintHint;
            _deliveredContentWidth = value;
            OnPropertyChanged();
            RaiseContentWidthDisclosureChanged(wasConstrained, previousHint);
        }
    }

    /// <summary>
    /// The configured content width, always shown. Same idiom as
    /// <see cref="FontSizeLabel"/>.
    /// </summary>
    /// <remarks>
    /// Before this the width row carried three preset buttons and no number at
    /// all, so any width that is not exactly Narrow/Medium/Wide — and the width
    /// handle persists any width — left every preset unchecked and the panel
    /// stated nothing whatsoever about the setting in force.
    /// </remarks>
    public string ContentWidthLabel => $"{ReadingPreferences.ContentWidth}px";

    /// <summary>
    /// The unit the width row states and the width entry accepts. One owner, so
    /// the suffix shown beside the field and the suffix the parser tolerates
    /// cannot drift apart.
    /// </summary>
    public const string ContentWidthUnit = "px";

    /// <summary>
    /// The width row's editable readout: the CONFIGURED content width in whole
    /// pixels, as text. Same quantity as <see cref="ContentWidthLabel"/> without
    /// the unit — never <see cref="DeliveredContentWidth"/>.
    /// </summary>
    /// <remarks>
    /// <para>A DRAFT holder, not a second copy of the setting. While the field is
    /// untouched <c>_contentWidthDraft</c> is null and the getter derives the text
    /// from <see cref="ReadingPreferences"/>, so a preset click, a width-handle
    /// commit, a settings restore and a reset all show through without any writer
    /// having to remember this property exists.</para>
    /// <para>The setter records what has been typed so far and commits
    /// NOTHING. This value drives a document relayout: committing per keystroke
    /// would thrash the layout and would persist half-typed numbers — "1" on the
    /// way to "1461" is a width, and a legal one. <see
    /// cref="CommitContentWidthText"/> is the only path from this text to the
    /// preference, and Enter and focus loss are its only callers.</para>
    /// </remarks>
    public string ContentWidthText
    {
        get => _contentWidthDraft ?? FormatContentWidth(ReadingPreferences.ContentWidth);
        set
        {
            if (string.Equals(ContentWidthText, value, StringComparison.Ordinal))
            {
                return;
            }

            _contentWidthDraft = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// Commits whatever is in <see cref="ContentWidthText"/> to the width
    /// preference, then restates the field from what was actually stored.
    /// </summary>
    /// <remarks>
    /// The write goes through <see cref="ContentWidthSetting"/> — the same
    /// property the three presets set — so the entry adds no second route into
    /// the preference and inherits that route's normalization and persistence
    /// unchanged.
    /// </remarks>
    public void CommitContentWidthText()
    {
        if (TryParseContentWidth(_contentWidthDraft, out var requestedContentWidth))
        {
            ContentWidthSetting = requestedContentWidth;
        }

        // Unconditional, and this is the part that stops the field lying. The
        // request may have been unparseable or empty (nothing was written), it
        // may have been clamped by ReadingPreferences.NormalizeContentWidth, or
        // ContentWidthSetting may have short-circuited because it named the width
        // already in force. In each of those the preference raised no change of
        // its own, so without this the typed text would stay on screen as a claim
        // about a setting that was never stored.
        _contentWidthDraft = null;
        OnPropertyChanged(nameof(ContentWidthText));
    }

    /// <summary>
    /// Reads a width entry. Whole pixels, optionally carrying the unit the row
    /// prints beside the field.
    /// </summary>
    /// <remarks>
    /// The admissible RANGE is deliberately not decided here:
    /// <c>ReadingPreferences.NormalizeContentWidth</c> owns the
    /// [<see cref="ReadingPreferences.MinContentWidth"/>,
    /// <see cref="ReadingPreferences.MaxContentWidth"/>] clamp and stays its only
    /// owner, which is why a typed 10 and a typed 99999 are both accepted here
    /// and both come back out of the preference as the width that was actually
    /// stored. The clamp below is a CONVERSION guard, not a policy one:
    /// <see cref="ContentWidthSetting"/> narrows to <see cref="int"/>, and an
    /// out-of-int-range value would otherwise be cast to a width nobody typed.
    /// </remarks>
    internal static bool TryParseContentWidth(string? text, out int requestedContentWidth)
    {
        requestedContentWidth = 0;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var candidate = text.Trim();
        if (candidate.EndsWith(ContentWidthUnit, StringComparison.OrdinalIgnoreCase))
        {
            candidate = candidate[..^ContentWidthUnit.Length].TrimEnd();
        }

        // long, not int: a typed 99999999999 must clamp to the persistable
        // ceiling like any other over-large request, not fail to parse and get
        // silently reverted as if it were nonsense.
        if (!long.TryParse(candidate, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        requestedContentWidth = (int)Math.Clamp(parsed, int.MinValue, int.MaxValue);
        return true;
    }

    /// <summary>
    /// Digits only and culture-invariant: this text is round-tripped through
    /// <see cref="TryParseContentWidth"/>, so a group separator that one culture
    /// prints and another refuses would make the field unable to re-read itself.
    /// </summary>
    private static string FormatContentWidth(int contentWidth)
        => contentWidth.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// True when the reported viewport cannot express the configured width, so
    /// the document column is being laid out narrower than the user asked for.
    /// </summary>
    public bool IsContentWidthConstrained
        => IsContentWidthConstrainedAt(ReadingPreferences.ContentWidth, DeliveredContentWidth);

    /// <summary>
    /// The sentence the width row shows while <see cref="IsContentWidthConstrained"/>;
    /// empty otherwise, so an unconstrained window produces no notification churn.
    /// </summary>
    public string ContentWidthConstraintHint
        => IsContentWidthConstrained
            ? _localization.Format(
                "ReadingWidthConstrainedHint",
                GetWholePixelContentWidth(DeliveredContentWidth))
            : string.Empty;

    /// <summary>
    /// Is the configured width being truncated by the viewport?
    /// </summary>
    /// <remarks>
    /// The discriminator is "the viewport can give LESS than was asked for" —
    /// which is now exactly the NEGATION of the second conjunct of
    /// ApplicateViewerView.ShouldPersistWidthDrag (ApplicateViewerView.cs:938).
    /// Where the ceiling binds, the delivered width IS that ceiling and the
    /// configured width IS its stated preference, so this predicate is true on
    /// precisely the states where that conjunct refuses a drag commit: the panel
    /// and the width handle tell one story about one setting rather than two.
    /// The clamp has two ends and only one of them is an imposition: the ceiling
    /// is the viewport overruling a stated preference, while the floor
    /// (MinContentWidth) is a width the user can actually ask for and get
    /// <i>through this panel</i> — a preset or the width entry stores 320 and
    /// the layout delivers 320, so no claim of constraint is owed. That last
    /// clause is scoped to the panel deliberately and no longer describes the
    /// drag path: in the latched state (stated width above the ceiling) the
    /// handle's whole coordinate frame is dishonest, so ShouldPersistWidthDrag
    /// now refuses every width a gesture produces there, the floor included.
    /// Since the layout floor and <see cref="ReadingPreferences.MinContentWidth"/>
    /// are the same number (ApplicateDocumentLayout.MinManualContentWidth = 320.0,
    /// MinContentWidth = 320), a delivered width at or above that floor can only
    /// fall short of the configured width by truncation, never by flooring.
    /// <para>Fail-closed on every degenerate input, because the costly error here
    /// is a FALSE claim that a setting is not in effect: NaN (never reported),
    /// infinite, and any value below <see cref="ReadingPreferences.MinContentWidth"/>
    /// (0 from a pre-layout measure, a negative from an over-subtracted reserve)
    /// all yield false. A report below the persistable floor cannot describe a
    /// column this application would ever render, so it is not a report the panel
    /// will speak from.</para>
    /// </remarks>
    internal static bool IsContentWidthConstrainedAt(int configuredContentWidth, double deliveredContentWidth)
        => double.IsFinite(deliveredContentWidth)
            && deliveredContentWidth >= ReadingPreferences.MinContentWidth
            && deliveredContentWidth < configuredContentWidth;

    /// <summary>
    /// The whole-pixel form of the delivered width. Floor, not round, so the
    /// number shown never overstates what the reader is getting.
    /// </summary>
    internal static int GetWholePixelContentWidth(double deliveredContentWidth)
        => (int)Math.Floor(deliveredContentWidth);

    private void RaiseContentWidthDisclosureChanged(bool wasConstrained, string previousHint)
    {
        if (IsContentWidthConstrained != wasConstrained)
        {
            OnPropertyChanged(nameof(IsContentWidthConstrained));
        }

        if (!string.Equals(ContentWidthConstraintHint, previousHint, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(ContentWidthConstraintHint));
        }
    }

    public string FontSizeLabel => $"{ReadingPreferences.FontSize}px";

    public string LineHeightLabel => ReadingPreferences.LineHeight.ToString("0.00", _localization.Culture);

    public bool IsSerifFontSelected
    {
        get => ReadingPreferences.FontFamily == FontFamilyMode.Serif;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsSerifFontSelected));
                return;
            }

            SelectedFontFamilyMode = FontFamilyMode.Serif;
        }
    }

    public bool IsSansFontSelected
    {
        get => ReadingPreferences.FontFamily == FontFamilyMode.Sans;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsSansFontSelected));
                return;
            }

            SelectedFontFamilyMode = FontFamilyMode.Sans;
        }
    }

    public bool IsMonoFontSelected
    {
        get => ReadingPreferences.FontFamily == FontFamilyMode.Mono;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsMonoFontSelected));
                return;
            }

            SelectedFontFamilyMode = FontFamilyMode.Mono;
        }
    }

    public bool IsNarrowWidthSelected
    {
        get => ReadingPreferences.ContentWidth == ReadingPreferences.NarrowContentWidth;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsNarrowWidthSelected));
                return;
            }

            ContentWidthSetting = ReadingPreferences.NarrowContentWidth;
        }
    }

    public bool IsMediumWidthSelected
    {
        get => ReadingPreferences.ContentWidth == ReadingPreferences.MediumContentWidth;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsMediumWidthSelected));
                return;
            }

            ContentWidthSetting = ReadingPreferences.MediumContentWidth;
        }
    }

    public bool IsWideWidthSelected
    {
        get => ReadingPreferences.ContentWidth == ReadingPreferences.WideContentWidth;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsWideWidthSelected));
                return;
            }

            ContentWidthSetting = ReadingPreferences.WideContentWidth;
        }
    }

    public WidthResizerVisibility SelectedWidthResizerVisibility
    {
        get => ReadingPreferences.WidthResizerVisibility;
        set
        {
            if (ReadingPreferences.WidthResizerVisibility == value)
            {
                return;
            }

            ApplyReadingPreferences(ReadingPreferences with { WidthResizerVisibility = value });
        }
    }

    public bool IsWidthResizerAlwaysSelected
    {
        get => ReadingPreferences.WidthResizerVisibility == WidthResizerVisibility.Always;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsWidthResizerAlwaysSelected));
                return;
            }

            SelectedWidthResizerVisibility = WidthResizerVisibility.Always;
        }
    }

    public bool IsWidthResizerOnHoverSelected
    {
        get => ReadingPreferences.WidthResizerVisibility == WidthResizerVisibility.OnHover;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsWidthResizerOnHoverSelected));
                return;
            }

            SelectedWidthResizerVisibility = WidthResizerVisibility.OnHover;
        }
    }

    public bool IsModeSwitchSmoothEnabled
    {
        get => ReadingPreferences.ModeSwitchSmoothEnabled;
        set
        {
            if (ReadingPreferences.ModeSwitchSmoothEnabled == value)
            {
                return;
            }

            ApplyReadingPreferences(ReadingPreferences with { ModeSwitchSmoothEnabled = value });
        }
    }

    public bool IsModeSwitchSmoothDisabled
    {
        get => !ReadingPreferences.ModeSwitchSmoothEnabled;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsModeSwitchSmoothDisabled));
                return;
            }

            IsModeSwitchSmoothEnabled = false;
        }
    }

    public double ModeSwitchSmoothDurationSetting
    {
        get => ReadingPreferences.ModeSwitchSmoothDurationMs;
        set
        {
            var durationMs = (int)Math.Round(
                value / ReadingPreferences.ModeSwitchSmoothDurationStepMs,
                MidpointRounding.AwayFromZero) * ReadingPreferences.ModeSwitchSmoothDurationStepMs;

            if (ReadingPreferences.ModeSwitchSmoothDurationMs == durationMs)
            {
                return;
            }

            ApplyReadingPreferences(ReadingPreferences with { ModeSwitchSmoothDurationMs = durationMs });
        }
    }

    public string ModeSwitchSmoothDurationLabel => $"{ReadingPreferences.ModeSwitchSmoothDurationMs} ms";

    public DocumentMinimapMode SelectedDocumentMinimapMode
    {
        get => ReadingPreferences.DocumentMinimapMode;
        set
        {
            if (ReadingPreferences.DocumentMinimapMode == value)
            {
                return;
            }

            ApplyReadingPreferences(ReadingPreferences with { DocumentMinimapMode = value });
        }
    }

    public bool IsDocumentMinimapAutoSelected
    {
        get => ReadingPreferences.DocumentMinimapMode == DocumentMinimapMode.Auto;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsDocumentMinimapAutoSelected));
                return;
            }

            SelectedDocumentMinimapMode = DocumentMinimapMode.Auto;
        }
    }

    public bool IsDocumentMinimapOnSelected
    {
        get => ReadingPreferences.DocumentMinimapMode == DocumentMinimapMode.On;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsDocumentMinimapOnSelected));
                return;
            }

            SelectedDocumentMinimapMode = DocumentMinimapMode.On;
        }
    }

    public bool IsDocumentMinimapOffSelected
    {
        get => ReadingPreferences.DocumentMinimapMode == DocumentMinimapMode.Off;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsDocumentMinimapOffSelected));
                return;
            }

            SelectedDocumentMinimapMode = DocumentMinimapMode.Off;
        }
    }

    public MarkdownRendererBackend SelectedRendererBackend
    {
        get => ReadingPreferences.RendererBackend;
        set
        {
            if (ReadingPreferences.RendererBackend == value)
            {
                return;
            }

            ApplyReadingPreferences(ReadingPreferences with { RendererBackend = value });
        }
    }

    public bool IsNativeRendererSelected
    {
        get => ReadingPreferences.RendererBackend == MarkdownRendererBackend.Native;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsNativeRendererSelected));
                return;
            }

            SelectedRendererBackend = MarkdownRendererBackend.Native;
        }
    }

    public bool IsWebViewRendererSelected
    {
        get => ReadingPreferences.RendererBackend == MarkdownRendererBackend.WebView;
        set
        {
            if (!value)
            {
                OnPropertyChanged(nameof(IsWebViewRendererSelected));
                return;
            }

            SelectedRendererBackend = MarkdownRendererBackend.WebView;
        }
    }

    public int WordCount => EditorSession?.WordCount ?? CountWords(Document?.Content);

    public int ReadTimeMinutes => Math.Max(1, (int)Math.Round(WordCount / 220.0));

    public string NextThemeHint => EffectiveTheme != ThemeMode.Dark
        ? _localization["ThemeSwitchToDark"]
        : _localization["ThemeSwitchToLight"];

    public async Task InitializeAsync()
    {
        ReadingPreferences = await _settings.LoadPreferencesAsync().ConfigureAwait(true);
        _selectedLightPalette = ReadingPreferences.LightPalette;

        var savedLanguage = await _settings.LoadLanguageAsync().ConfigureAwait(true);
        ApplyLanguageSelection(savedLanguage, persist: false);

        var savedTheme = await _settings.LoadThemeAsync().ConfigureAwait(true);
        ApplyTheme(savedTheme);

        var path = _commandLine.GetActivationFilePath();
        if (!string.IsNullOrEmpty(path))
        {
            await OpenPathAsync(path).ConfigureAwait(true);
        }

        BeginStartupUpdateCheck();
    }

    [RelayCommand]
    private async Task OpenFileAsync()
    {
        CloseOverlayCore();
        await RunWithDirtyCheckAsync(PendingDirtyActionKind.OpenFile, OpenFileCoreAsync).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task CreateNewDocumentAsync()
    {
        CloseOverlayCore();
        await RunWithDirtyCheckAsync(
                PendingDirtyActionKind.CreateNewDocument,
                CreateNewDocumentCoreAsync)
            .ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanCloseFile))]
    private async Task CloseFileAsync()
    {
        CloseOverlayCore();
        await RunWithDirtyCheckAsync(
                PendingDirtyActionKind.CloseFile,
                CloseFileCoreAsync)
            .ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanReload))]
    private async Task ReloadAsync()
    {
        var path = CurrentDocumentPath;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var preserveEditMode = IsEditMode;
        await RunWithDirtyCheckAsync(
            PendingDirtyActionKind.Reload,
            () => LoadDocumentAsync(path, preserveEditModeAfterLoad: preserveEditMode))
            .ConfigureAwait(true);
    }

    private bool CanReload() => !string.IsNullOrEmpty(CurrentDocumentPath);

    private bool CanCloseFile() => Document is not null || EditorSession is not null;

    [RelayCommand(CanExecute = nameof(CanToggleEditMode))]
    private async Task ToggleEditModeAsync()
    {
        if (IsEditMode)
        {
            await RunWithDirtyCheckAsync(
                PendingDirtyActionKind.LeaveEditMode,
                ExitEditModeCoreAsync)
                .ConfigureAwait(true);
            return;
        }

        EnterEditModeCore();
    }

    private bool CanToggleEditMode() => State == ViewState.Viewing && Document is not null;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        var outcome = await SaveEditorAsync(promptForPathWhenMissing: true, forceSaveAs: false).ConfigureAwait(true);
        if (outcome.Cancelled)
        {
            return;
        }

        if (outcome.Result is not SaveDocumentResult.Success success)
        {
            EditorSession?.SetStatusMessage(GetSaveFailureMessage(outcome.Result));
            return;
        }

        ApplySavedDocument(success.Source);
    }

    // Mode-independent so a reading-mode in-place edit (dirty session, IsEditMode
    // false) can Ctrl+S. Requiring IsDirty also disables the previously-allowed
    // edit-mode save on a clean buffer (nothing to persist) — an accepted change.
    private bool CanSave() => EditorSession is not null && IsDirty;

    [RelayCommand(CanExecute = nameof(CanSaveAs))]
    private async Task SaveAsAsync()
    {
        var outcome = await SaveEditorAsync(promptForPathWhenMissing: true, forceSaveAs: true).ConfigureAwait(true);
        if (outcome.Cancelled)
        {
            return;
        }

        if (outcome.Result is not SaveDocumentResult.Success success)
        {
            EditorSession?.SetStatusMessage(GetSaveFailureMessage(outcome.Result));
            return;
        }

        ApplySavedDocument(success.Source);
    }

    private bool CanSaveAs() => IsEditMode && EditorSession is not null;

    [RelayCommand]
    private async Task ConfirmDirtySaveAsync()
    {
        if (_pendingDirtyAction is null)
        {
            return;
        }

        SetDirtyPromptError(null);

        var outcome = await SaveEditorAsync(promptForPathWhenMissing: true, forceSaveAs: false).ConfigureAwait(true);
        if (outcome.Cancelled)
        {
            return;
        }

        if (outcome.Result is not SaveDocumentResult.Success success)
        {
            SetDirtyPromptError(outcome.Result);
            return;
        }

        ApplySavedDocument(success.Source);
        await ContinuePendingDirtyActionAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task ConfirmDirtyDiscardAsync()
    {
        DiscardEditorChanges();
        await ContinuePendingDirtyActionAsync().ConfigureAwait(true);
    }

    [RelayCommand]
    private void CancelDirtyPrompt()
    {
        var onCancel = _pendingDirtyCancelAction;
        ClearDirtyPrompt();
        onCancel?.Invoke();
    }

    /// <summary>
    /// Route a service-driven document switch (tab click) through the same
    /// unsaved-changes prompt used by close/reload/open. Clean editor: the
    /// switch runs immediately (unchanged behavior). Dirty editor: the switch
    /// is queued behind Save / Discard / Cancel; on Cancel the caller-supplied
    /// callback reverts the tab strip so tabs and editor stay in sync.
    /// </summary>
    public Task RequestDocumentSwitchWithDirtyCheckAsync(Func<Task> switchAction, Action onCancel)
        => RunWithDirtyCheckAsync(PendingDirtyActionKind.OpenFile, switchAction, onCancel);

    /// <summary>
    /// Route a bulk tab close (Close All / Others / To-Right / To-Left) through the same
    /// unsaved-changes prompt used by single close. The dirty document in a bulk set is always the
    /// active one (its editor session owns the buffer), so a clean active tab runs
    /// <paramref name="closeAction"/> immediately (unchanged behavior). A dirty active tab queues the
    /// whole close behind Save / Discard / Cancel — and because the removal lives INSIDE
    /// <paramref name="closeAction"/>, Cancel removes nothing and the session is never persisted empty
    /// before the prompt resolves. Without this, the bulk closes called the service directly, so the
    /// documents were gone (and the session persisted empty via OpenDocuments.CollectionChanged)
    /// before the prompt appeared, and Cancel restored nothing. See BulkCloseDirtyBypassTests.
    /// </summary>
    public Task RequestBulkCloseWithDirtyCheckAsync(Func<Task> closeAction)
        => RunWithDirtyCheckAsync(PendingDirtyActionKind.CloseFile, closeAction);

    [RelayCommand]
    private void CycleTheme()
    {
        var next = EffectiveTheme != ThemeMode.Dark
            ? ThemeMode.Dark
            : ThemeMode.Light;

        ApplyThemeSelection(next);
    }

    [RelayCommand]
    private void ToggleSettings()
    {
        MarkSecondaryFeaturesReady();

        ShellOverlay = IsSettingsOpen
            ? ShellOverlayKind.None
            : ShellOverlayKind.ReadingSettings;
    }

    [RelayCommand]
    private void CloseSettings()
    {
        if (IsSettingsOpen)
        {
            ShellOverlay = ShellOverlayKind.None;
        }
    }

    [RelayCommand]
    private void ToggleAppMenu()
    {
        if (!ShowsAppMenuControl)
        {
            CloseAppOverlayCore();
            return;
        }

        MarkSecondaryFeaturesReady();

        ShellOverlay = IsAppOverlayOpen
            ? ShellOverlayKind.None
            : ShellOverlayKind.AppMenu;
    }

    /// <summary>
    /// Menu entries are toggles: pressing the entry whose panel is already showing
    /// collapses back to the panel that opened it, instead of re-selecting the panel
    /// the user is already looking at. Single owner of that rule — each command keeps
    /// its own guard and only asks which panel it should end up on.
    /// </summary>
    private ShellOverlayKind ToggleAppOverlayPanel(ShellOverlayKind panel, ShellOverlayKind parent)
        => ShellOverlay == panel ? parent : panel;

    [RelayCommand]
    private void OpenAppSettings()
    {
        if (!ShowsAppMenuControl)
        {
            CloseAppOverlayCore();
            return;
        }

        MarkSecondaryFeaturesReady();

        ShellOverlay = ToggleAppOverlayPanel(ShellOverlayKind.AppSettings, ShellOverlayKind.AppMenu);
    }

    [RelayCommand]
    private void OpenAbout()
    {
        if (!ShowsAppMenuControl)
        {
            CloseAppOverlayCore();
            return;
        }

        MarkSecondaryFeaturesReady();

        // About is reached from the settings panel, so its collapse target is that
        // panel, not the menu root.
        ShellOverlay = ToggleAppOverlayPanel(ShellOverlayKind.AppAbout, ShellOverlayKind.AppSettings);
    }

    [RelayCommand]
    private async Task ResetSettingsAsync()
    {
        var defaultPreferences = ReadingPreferences.Default;

        ApplyThemeAndReadingPreferences(DefaultResetTheme, defaultPreferences, persistPreferences: false);
        ApplyLanguageSelection(AppLanguage.System, persist: false);
        IsAlwaysOnTop = false;

        try
        {
            await _settings.ResetAsync().ConfigureAwait(true);
        }
        catch
        {
            // Settings persistence is best-effort; keep the live UI on the
            // requested defaults even when the config file cannot be written.
        }
    }

    [RelayCommand]
    private void OpenAppUpdates()
    {
        if (!ShowsAppMenuControl)
        {
            CloseAppOverlayCore();
            return;
        }

        MarkSecondaryFeaturesReady();

        ShellOverlay = ToggleAppOverlayPanel(ShellOverlayKind.AppUpdates, ShellOverlayKind.AppMenu);
    }

    [RelayCommand]
    private void ReturnToAppMenu()
    {
        if (!ShowsAppMenuControl)
        {
            CloseAppOverlayCore();
            return;
        }

        MarkSecondaryFeaturesReady();

        ShellOverlay = ShellOverlayKind.AppMenu;
    }

    [RelayCommand]
    private void ReturnToAppSettings()
    {
        if (!ShowsAppMenuControl)
        {
            CloseAppOverlayCore();
            return;
        }

        MarkSecondaryFeaturesReady();

        ShellOverlay = ShellOverlayKind.AppSettings;
    }

    [RelayCommand]
    private void CloseOverlay()
    {
        CloseOverlayCore();
    }

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    private Task CheckForUpdatesAsync() => CheckForUpdatesCoreAsync();

    private async Task CheckForUpdatesCoreAsync()
    {
        IsCheckingForUpdates = true;
        IsDownloadingUpdate = false;
        SetUpdateStatus(new UpdateStatusSnapshot.CheckingState());
        UpdateCommandStates();

        try
        {
            // Reveal the result the moment the check completes — no minimum-dwell timer
            // withholds it. A control-flow delay here gated ViewModel state (status text,
            // badge, available-package, header notice) on wall-clock time, which the
            // no-timers law forbids. The busy indicator's minimum-visible fade is a
            // rendering concern owned by AppUpdatesPanelView.axaml (Opacity transitions).
            var result = await _updateService.CheckForUpdatesAsync().ConfigureAwait(true);

            switch (result)
            {
                case UpdateCheckResult.SourceNotConfigured:
                    _availableUpdatePackage = null;
                    DownloadedUpdatePath = null;
                    SetUpdateStatus(new UpdateStatusSnapshot.SourceNotConfiguredState());
                    break;

                case UpdateCheckResult.UnsupportedPlatform unsupportedPlatform:
                    _availableUpdatePackage = null;
                    DownloadedUpdatePath = null;
                    SetUpdateStatus(new UpdateStatusSnapshot.UnsupportedPlatformState(
                        unsupportedPlatform.PlatformName,
                        unsupportedPlatform.ArchitectureName));
                    break;

                case UpdateCheckResult.UpToDate upToDate:
                    _availableUpdatePackage = null;
                    DownloadedUpdatePath = null;
                    SetUpdateStatus(new UpdateStatusSnapshot.UpToDateState(
                        upToDate.CurrentVersion,
                        upToDate.LatestVersion));
                    break;

                case UpdateCheckResult.UpdateAvailable updateAvailable:
                    // A re-check (the periodic 5-min timer, or a manual check) that
                    // returns the SAME release we already downloaded this session must
                    // NOT silently discard the completed download and force a full
                    // re-download. Preserve the downloaded path (and its ready status)
                    // when the tag matches; only a different (newer) release resets it.
                    var sameReleaseAlreadyDownloaded =
                        _availableUpdatePackage is not null
                        && string.Equals(
                            _availableUpdatePackage.ReleaseTag,
                            updateAvailable.Package.ReleaseTag,
                            StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(DownloadedUpdatePath);
                    _availableUpdatePackage = updateAvailable.Package;
                    if (sameReleaseAlreadyDownloaded)
                    {
                        SetUpdateStatus(new UpdateStatusSnapshot.DownloadReadyState(
                            updateAvailable.Package,
                            DownloadedUpdatePath!));
                    }
                    else
                    {
                        DownloadedUpdatePath = null;
                        SetUpdateStatus(new UpdateStatusSnapshot.UpdateAvailableState(updateAvailable.Package));
                    }
                    break;

                case UpdateCheckResult.Failed failed:
                    // Symmetric with the UpdateAvailable same-release preservation above: a
                    // transient check failure (the periodic 5-min timer hitting a network blip)
                    // must NOT discard an update already downloaded this session. Keep the ready
                    // package + path when present; only clear when there is nothing to lose.
                    if (_availableUpdatePackage is not null
                        && !string.IsNullOrWhiteSpace(DownloadedUpdatePath))
                    {
                        // The failure is real but not user-actionable here (the ready package is
                        // still installable); keep it diagnosable instead of dropping it silently.
                        Console.Error.WriteLine(
                            $"[updates] check failed, keeping the downloaded package: {failed.Message}");
                        SetUpdateStatus(new UpdateStatusSnapshot.DownloadReadyState(
                            _availableUpdatePackage,
                            DownloadedUpdatePath!));
                    }
                    else
                    {
                        _availableUpdatePackage = null;
                        DownloadedUpdatePath = null;
                        SetUpdateStatus(new UpdateStatusSnapshot.CheckFailedState(failed.Message));
                    }
                    break;
            }
        }
        finally
        {
            IsCheckingForUpdates = false;
            UpdateCommandStates();
        }
    }

    private void BeginStartupUpdateCheck()
    {
        if (!CanCheckForUpdates)
        {
            return;
        }

        _ = CheckForUpdatesForStartupAsync();
    }

    private async Task CheckForUpdatesForStartupAsync()
    {
        try
        {
            await CheckForUpdatesCoreAsync().ConfigureAwait(true);
        }
        catch (System.Exception ex)
        {
            IsCheckingForUpdates = false;
            SetUpdateStatus(new UpdateStatusSnapshot.CheckFailedState(ex.Message));
            UpdateCommandStates();
        }
    }

    [RelayCommand]
    private void DismissUpdateNotification()
    {
        // Record WHICH release was dismissed so a re-check returning the same one stays hidden.
        _dismissedUpdateReleaseTag = UpdateReleaseTagOf(_updateStatus);
        OnPropertyChanged(nameof(IsUpdateNotificationVisible));
    }

    [RelayCommand(CanExecute = nameof(CanDownloadAvailableUpdate))]
    private async Task DownloadUpdateAsync()
    {
        if (_availableUpdatePackage is null)
        {
            return;
        }

        IsDownloadingUpdate = true;
        DownloadProgressPercent = 0;
        IsUpdateProgressIndeterminate = true;
        SetUpdateStatus(new UpdateStatusSnapshot.DownloadingState(_availableUpdatePackage));
        UpdateCommandStates();

        // Progress<T> captures the current (UI) SynchronizationContext, so the
        // report callback marshals back to the UI thread automatically.
        var downloadProgress = new Progress<UpdateDownloadProgress>(report =>
        {
            if (report.Percent is { } percent)
            {
                IsUpdateProgressIndeterminate = false;
                DownloadProgressPercent = percent;
            }
        });

        try
        {
            var result = await _updateService
                .DownloadUpdateAsync(_availableUpdatePackage, downloadProgress)
                .ConfigureAwait(true);

            switch (result)
            {
                case UpdateDownloadResult.Success success:
                    _availableUpdatePackage = success.Package;
                    DownloadedUpdatePath = success.DownloadedFilePath;
                    SetUpdateStatus(new UpdateStatusSnapshot.DownloadReadyState(success.Package, success.DownloadedFilePath));
                    break;

                case UpdateDownloadResult.Failed failed:
                    DownloadedUpdatePath = null;
                    SetUpdateStatus(new UpdateStatusSnapshot.DownloadFailedState(failed.Message));
                    break;
            }
        }
        finally
        {
            IsDownloadingUpdate = false;
            IsUpdateProgressIndeterminate = true;
            UpdateCommandStates();
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenDownloadedUpdate))]
    private async Task OpenDownloadedUpdateAsync()
    {
        if (_availableUpdatePackage is null || string.IsNullOrWhiteSpace(DownloadedUpdatePath))
        {
            return;
        }

        var result = await _updateService
            .PrepareDownloadedUpdateAsync(_availableUpdatePackage, DownloadedUpdatePath)
            .ConfigureAwait(true);

        switch (result)
        {
            case UpdatePrepareResult.Success:
                SetUpdateStatus(new UpdateStatusSnapshot.NativeFlowStartedState(_availableUpdatePackage));
                break;

            case UpdatePrepareResult.Failed failed:
                SetUpdateStatus(new UpdateStatusSnapshot.OpenDownloadedFailedState(failed.Message));
                break;
        }

        UpdateCommandStates();
    }

    [RelayCommand]
    private void ClearError()
    {
        if (IsDirtyPromptOpen)
        {
            CancelDirtyPrompt();
            return;
        }

        if (HasOpenOverlay)
        {
            CloseOverlayCore();
            return;
        }

        if (State == ViewState.LoadError)
        {
            State = Document is null ? ViewState.NoDocument : ViewState.Viewing;
            ClearLoadError();
            RefreshWindowTitle();
        }
    }

    public async Task OpenDroppedFileAsync(string path)
        => await RunWithDirtyCheckAsync(
            PendingDirtyActionKind.OpenFile,
            () => LoadDocumentAsync(path, preserveEditModeAfterLoad: false))
            .ConfigureAwait(true);

    public async Task OpenPathAsync(string path)
        => await LoadDocumentAsync(path, preserveEditModeAfterLoad: false).ConfigureAwait(true);

    public bool IsOpeningPath(string? path)
    {
        var key = NormalizeOpeningPath(path);
        if (key is null)
        {
            return false;
        }

        lock (_openingPathsGate)
        {
            return _openingPathCounts.ContainsKey(key);
        }
    }

    public bool TryQueueCloseRequest()
    {
        if (IsDirtyPromptOpen)
        {
            return true;
        }

        if (!RequiresDirtyResolution)
        {
            return false;
        }

        QueueDirtyAction(
            PendingDirtyActionKind.CloseWindow,
            () =>
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
                return Task.CompletedTask;
            });

        return true;
    }

    private void OnDocumentChanged(MarkdownSource? value)
    {
        // C3 (atomic transition): clear the TOC only when there is no document
        // (close, or a load failure that nulls Document). On a viewer->viewer
        // switch Document stays non-null, so old headings remain until the new
        // list replaces them atomically (UpdateDocumentHeadings) -- no empty
        // phase, so DocumentHeadings.Count never hits 0 and IsTocVisible never
        // drops to false: the TOC column repaints its rows in place instead of
        // collapsing+re-expanding. A renderer crash mid-render (Document stays
        // non-null) is covered by the airspace compositor's OnRendererFailed clear.
        if (value is null)
        {
            ClearDocumentHeadings();
        }
        else
        {
            _pendingScrollToHeadingId = null;
        }
        // An export-failure notice reports "exporting THIS document failed", so
        // it is retired the moment the active document changes (open / tab
        // switch / close). Event-driven, never a timer.
        SetExportFailure(null);
        RefreshDocumentSummary();
        OnPropertyChanged(nameof(ShowsEditToggle));
        RefreshWindowTitle();
        UpdateCommandStates();
    }

    partial void OnStateChanged(ViewState value)
    {
        OnPropertyChanged(nameof(HasDocumentTitle));
        OnPropertyChanged(nameof(ShowsReadingStatus));
        OnPropertyChanged(nameof(ShowsEditToggle));
        OnPropertyChanged(nameof(CanShowTopLevelUpdateNotification));
        OnPropertyChanged(nameof(IsUpdateNotificationVisible));
        // IsTocVisible depends on IsViewer (= State == Viewing); refresh
        // the composite predicate when State transitions.
        OnPropertyChanged(nameof(IsTocVisible));
        RefreshWindowTitle();
        UpdateCommandStates();
    }

    partial void OnIsEditModeChanged(bool value)
    {
        if (value)
        {
            CloseAppOverlayCore();
        }

        OnPropertyChanged(nameof(EditToggleLabel));
        OnPropertyChanged(nameof(EditShortcutLabel));
        OnPropertyChanged(nameof(ShowsEditPencilIcon));
        OnPropertyChanged(nameof(ShowsReadEyeIcon));
        OnPropertyChanged(nameof(ShowsReadingStatus));
        OnPropertyChanged(nameof(ShowsAppMenuControl));
        OnPropertyChanged(nameof(CanShowTopLevelUpdateNotification));
        OnPropertyChanged(nameof(IsAppMenuOpen));
        OnPropertyChanged(nameof(IsAppExportOpen));
        OnPropertyChanged(nameof(IsAppRecentOpen));
        OnPropertyChanged(nameof(IsAppSettingsOpen));
        OnPropertyChanged(nameof(IsAppAboutOpen));
        OnPropertyChanged(nameof(IsAppUpdatesOpen));
        OnPropertyChanged(nameof(IsAppOverlayOpen));
        OnPropertyChanged(nameof(HasOpenOverlay));
        OnPropertyChanged(nameof(ActiveDocumentContent));
        // IsTocVisible no longer hides edit mode, but mode transitions can
        // still change chrome around the TOC; refresh the composite predicate
        // so bindings stay in sync.
        OnPropertyChanged(nameof(IsTocVisible));
        // The review sheet's recovery sentence names Ctrl+Z in edit mode and closing
        // without saving in reading mode. Both are true only of their own mode, so the
        // sentence has to follow a mode change rather than keep the claim it opened with.
        OnPropertyChanged(nameof(DocumentHealthReviewNoSaveLabel));
        UpdateCommandStates();
    }

    partial void OnEditorSessionChanging(EditorSessionViewModel? oldValue, EditorSessionViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnEditorSessionPropertyChanged;
        }
    }

    partial void OnEditorSessionChanged(EditorSessionViewModel? value)
    {
        // A different session owns the buffer now, so any open review sheet's pin
        // describes a document it is no longer looking at. Harmless when nothing is open,
        // which is the case while OpenDocumentHealthReview materializes the session it is
        // about to pin.
        NoteDocumentHealthReviewSessionReplaced();

        if (value is not null)
        {
            value.PropertyChanged += OnEditorSessionPropertyChanged;
            value.UpdateReadingPreferences(ReadingPreferences);
            _currentPath = value.CurrentPath;
        }

        RefreshDocumentSummary();
        RefreshWindowTitle();
        UpdateCommandStates();
    }

    partial void OnReadingPreferencesChanged(ReadingPreferences value)
    {
        var oldValue = _lastNotifiedReadingPreferences;
        _lastNotifiedReadingPreferences = value;

        // F-03/F-12 fix: propagate ReadingPreferences directly to the
        // editor session. The old _documentReadingPreferences ghost copy
        // (minimap-stripped variant for the deleted native renderer) is
        // gone -- the WebView consumes ReadingPreferences directly.
        if (value != oldValue)
        {
            EditorSession?.UpdateReadingPreferences(value);
        }

        NotifyReadingPreferenceDependentBindings(oldValue, value);
    }

    private void NotifyReadingPreferenceDependentBindings(
        ReadingPreferences oldValue,
        ReadingPreferences value)
    {
        if (oldValue.FontFamily != value.FontFamily)
        {
            OnPropertyChanged(nameof(SelectedFontFamilyMode));
            OnPropertyChanged(nameof(IsSerifFontSelected));
            OnPropertyChanged(nameof(IsSansFontSelected));
            OnPropertyChanged(nameof(IsMonoFontSelected));
        }

        if (Math.Abs(oldValue.FontSize - value.FontSize) > 0.0001)
        {
            OnPropertyChanged(nameof(FontSizeSetting));
            OnPropertyChanged(nameof(FontSizeLabel));
        }

        if (Math.Abs(oldValue.LineHeight - value.LineHeight) > 0.0001)
        {
            OnPropertyChanged(nameof(LineHeightSetting));
            OnPropertyChanged(nameof(LineHeightLabel));
        }

        if (Math.Abs(oldValue.ContentWidth - value.ContentWidth) > 0.0001)
        {
            OnPropertyChanged(nameof(ContentWidthSetting));
            OnPropertyChanged(nameof(DocumentColumnMaxWidth));
            OnPropertyChanged(nameof(IsNarrowWidthSelected));
            OnPropertyChanged(nameof(IsMediumWidthSelected));
            OnPropertyChanged(nameof(IsWideWidthSelected));
            // The disclosure is a function of the configured width too, not only
            // of the reported viewport. Raised unconditionally here (unlike in the
            // AvailableContentWidth setter) because this branch runs on a settings
            // change, which is a user action, not a layout frame.
            OnPropertyChanged(nameof(ContentWidthLabel));
            OnPropertyChanged(nameof(IsContentWidthConstrained));
            OnPropertyChanged(nameof(ContentWidthConstraintHint));

            // A width that arrives from anywhere else — a preset, the width
            // handle, a settings restore, a reset — supersedes whatever is
            // half-typed in the entry, so the draft is dropped rather than left
            // to contradict the setting the row now holds.
            _contentWidthDraft = null;
            OnPropertyChanged(nameof(ContentWidthText));
        }

        // Seed the live TOC-column width from persisted prefs (load / reset /
        // external change). The live TocColumnWidth drives the GridSplitter
        // two-way binding; on the drag-end commit this sets the same value the
        // commit was built from, so [ObservableProperty]'s equality check
        // short-circuits and no feedback loop forms. During a drag prefs are
        // not mutated, so this never fights the splitter.
        if (Math.Abs(oldValue.TocColumnWidth - value.TocColumnWidth) > 0.0001)
        {
            TocColumnWidth = value.TocColumnWidth;
        }

        if (oldValue.WidthResizerVisibility != value.WidthResizerVisibility)
        {
            OnPropertyChanged(nameof(SelectedWidthResizerVisibility));
            OnPropertyChanged(nameof(IsWidthResizerAlwaysSelected));
            OnPropertyChanged(nameof(IsWidthResizerOnHoverSelected));
        }

        if (oldValue.ModeSwitchSmoothEnabled != value.ModeSwitchSmoothEnabled)
        {
            OnPropertyChanged(nameof(IsModeSwitchSmoothEnabled));
            OnPropertyChanged(nameof(IsModeSwitchSmoothDisabled));
        }

        if (oldValue.ModeSwitchSmoothDurationMs != value.ModeSwitchSmoothDurationMs)
        {
            OnPropertyChanged(nameof(ModeSwitchSmoothDurationSetting));
            OnPropertyChanged(nameof(ModeSwitchSmoothDurationLabel));
        }

        if (oldValue.DocumentMinimapMode != value.DocumentMinimapMode)
        {
            OnPropertyChanged(nameof(SelectedDocumentMinimapMode));
            OnPropertyChanged(nameof(IsDocumentMinimapAutoSelected));
            OnPropertyChanged(nameof(IsDocumentMinimapOnSelected));
            OnPropertyChanged(nameof(IsDocumentMinimapOffSelected));
        }

        if (oldValue.RendererBackend != value.RendererBackend)
        {
            OnPropertyChanged(nameof(SelectedRendererBackend));
            OnPropertyChanged(nameof(IsNativeRendererSelected));
            OnPropertyChanged(nameof(IsWebViewRendererSelected));
        }

        if (oldValue.LightPalette != value.LightPalette)
        {
            _selectedLightPalette = value.LightPalette;
            OnPropertyChanged(nameof(IsOriginalPaletteSelected));
            OnPropertyChanged(nameof(IsWhitePaletteSelected));
        }
    }

    private async Task OpenFileCoreAsync()
    {
        var path = await _filePicker.PickMarkdownFileAsync().ConfigureAwait(true);
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        await LoadDocumentAsync(path, preserveEditModeAfterLoad: false).ConfigureAwait(true);
    }

    private Task CreateNewDocumentCoreAsync()
    {
        CreateNewDocumentCore();
        return Task.CompletedTask;
    }

    private void CreateNewDocumentCore()
    {
        // Creating a blank document is a publish of current-document identity, so it invalidates
        // in-flight loads. Runtime-proven (unit, deterministic gate): without this a load still in
        // flight resumes and clobbers the new blank document.
        _documentLoadEpoch++;

        _pendingDeferredRenderedDocument = null;
        Document = null;
        RenderedDocument = RenderedMarkdownDocument.Empty;
        _currentPath = null;
        State = ViewState.Viewing;
        ReadingProgress = 0;
        ClearLoadError();
        CloseOverlayCore();
        EditorSession = new EditorSessionViewModel(
            GetUntitledFileName(),
            string.Empty,
            ReadingPreferences,
            _renderMarkdown,
            _imageSourceResolver,
            _localization);

        if (!_editorActivationMarked)
        {
            _editorActivationMarked = true;
            _startupMetrics.Mark(StartupStage.EditorActivation);
        }

        EditorSession.UpdateReadingPreferences(ReadingPreferences);
        EditorSession.SetStatusMessage(string.Empty);
        IsEditMode = true;
        RefreshWindowTitle();
        UpdateCommandStates();
    }

    private Task CloseFileCoreAsync()
    {
        CloseFileCore();
        return Task.CompletedTask;
    }

    private void CloseFileCore()
    {
        // Same as CreateNewDocumentCore: closing publishes current-document identity (to "none").
        // Runtime-proven (unit, deterministic gate): without this a load still in flight resumes
        // and RESURRECTS the document the user just closed.
        _documentLoadEpoch++;

        CloseOverlayCore();
        IsEditMode = false;
        EditorSession = null;
        _pendingDeferredRenderedDocument = null;
        Document = null;
        RenderedDocument = RenderedMarkdownDocument.Empty;
        _currentPath = null;
        State = ViewState.NoDocument;
        ReadingProgress = 0;
        ClearLoadError();
        RefreshWindowTitle();
        UpdateCommandStates();
    }

    private void EnterEditModeCore()
    {
        if (Document is null)
        {
            return;
        }

        if (EditorSession is null)
        {
            EditorSession = new EditorSessionViewModel(
                Document,
                ReadingPreferences,
                _renderMarkdown,
                _imageSourceResolver,
                _localization);
        }
        else
        {
            // Realtime reading history is deliberately separate from native
            // AvaloniaEdit history. Clear it before preview reconciliation so a
            // subsequent Ctrl+Z in edit mode cannot replay a viewer patch.
            EditorSession.ClearRealtimeInDocumentEditHistory();
            // A reading-mode in-place edit may have materialized the session
            // preview-deferred (Empty preview) or moved its buffer without a
            // parse. The reading surface never binds the preview, but the editor
            // does — rebuild it now so Ctrl+E shows the live buffer, not an empty
            // or stale render. A no-op when the preview is already current.
            EditorSession.EnsurePreviewReconciled();
        }

        if (!_editorActivationMarked)
        {
            _editorActivationMarked = true;
            _startupMetrics.Mark(StartupStage.EditorActivation);
        }

        EditorSession.UpdateReadingPreferences(ReadingPreferences);
        EditorSession.SetStatusMessage(string.Empty);
        IsEditMode = true;
    }

    private Task ExitEditModeCoreAsync()
    {
        IsEditMode = false;
        EditorSession?.SetStatusMessage(string.Empty);
        return Task.CompletedTask;
    }

    private async Task LoadDocumentAsync(string path, bool preserveEditModeAfterLoad)
    {
        // Take a currency ticket BEFORE the cache-hit branch below, so both publish paths are
        // covered. A newer load request, or any publish of current-document identity, moves the
        // epoch past this ticket and this load must then NOT publish -- it lost.
        var ticket = ++_documentLoadEpoch;
        var openingPath = NormalizeOpeningPath(path);
        TrackOpeningPath(openingPath);
        try
        {
            // PE r2 §2 item D — consume the EarlyDocumentCache entry if Program.Main
            // pre-read this path on a thread-pool task. The pre-read starts right
            // after singleInstance.StartListening() and typically completes before
            // the VM async path reaches here, overlapping the file read + parse cost
            // with Avalonia init / window-open (saves ~150-250 ms per PE r2 §1 P2).
            //
            // On hit: skip _openDocument.ExecuteAsync entirely and dispatch the
            // cached source through the existing ApplyOpenResult / ApplyLoadedDocument
            // pipeline so all downstream invariants (state machine, edit-mode
            // preservation, startup metrics, bridge reconcile gating) stay
            // identical to the cold path.
            //
            // On miss: fall through to _openDocument.ExecuteAsync (FileDocumentLoader)
            // which retains the full typed-error handling for I/O / parse failures.
            if (!string.IsNullOrWhiteSpace(path)
                && EarlyDocumentCache.TryConsume(path, out var cached)
                && cached is not null)
            {
                StartupDiag.DiagMs("startup-pre-window", "perf-doc cache-hit", $"path={cached.Path}");

                // Renderer-readiness rendezvous (D-phase race fix). Cache hits
                // complete file I/O in ~0 ms, so edit-preserving loads can
                // publish Document/State before the WebView2 environment and
                // shell HTML are ready. If an edit-mode reconcile then reparents
                // the WebView into the edit slot, it can interrupt the in-flight
                // initial-visible-ready pass and stall first-paint by 10+ s
                // (smoke d_fix_clean3, .scratch/startup-perf/).
                //
                // The previous Dispatcher.UIThread.InvokeAsync(..., Loaded) yield
                // was a layout-rendezvous that incidentally paid for a slice of
                // shell-init on slow paths but did NOT actually gate on shell
                // readiness, so it left the race window open whenever the cache
                // hit fired before EnvironmentRequested. Replacing with the
                // explicit shell-ready signal owned by the WebView host closes
                // both the WebView2-environment race and the in-flight-render
                // reparent race in one rendezvous for edit-preserving loads.
                //
                // Reader startup has no edit reparent to protect after the
                // Applicate shell has installed its sibling slots and startup
                // reveal gate. Publish at that structural-ready point and keep
                // native RenderedDocument construction off the critical path;
                // the WebView render path still waits on its own _shellReady
                // gate before posting load-document.
                //
                // _rendererReadiness is null in test contexts that construct the
                // VM directly without the desktop DI graph; in that case fall back
                // to a single dispatcher yield so behavior matches the previous
                // path closely enough for VM unit tests.
                var waitForRendererBeforePublish = preserveEditModeAfterLoad || IsEditMode;
                if (waitForRendererBeforePublish)
                {
                    StartupDiag.DiagMs("startup-pre-window", "perf-doc cache-hit-wait-renderer", $"path={cached.Path}");
                    if (_rendererReadiness is not null)
                    {
                        await _rendererReadiness.WaitReadyAsync().ConfigureAwait(true);
                    }
                    else
                    {
                        await Dispatcher.UIThread.InvokeAsync(
                            () => { },
                            DispatcherPriority.Background);
                    }
                    StartupDiag.DiagMs("startup-pre-window", "perf-doc cache-hit-renderer-ready", $"path={cached.Path}");
                }
                else
                {
                    StartupDiag.DiagMs("startup-pre-window", "perf-doc cache-hit-wait-startup-publish-gate", $"path={cached.Path}");
                    if (_rendererReadiness is not null)
                    {
                        await _rendererReadiness.WaitStartupDocumentPublishReadyAsync().ConfigureAwait(true);
                    }
                    else
                    {
                        await Dispatcher.UIThread.InvokeAsync(
                            () => { },
                            DispatcherPriority.Background);
                    }
                    StartupDiag.DiagMs("startup-pre-window", "perf-doc cache-hit-startup-publish-ready", $"path={cached.Path}");
                }

                // Currency guard, cache-hit publish path. Dominates every suspension above it
                // (renderer-readiness wait / Background InvokeAsync): the dispatcher is
                // single-threaded and nothing between here and the apply can suspend, so the
                // state checked here is the state applied.
                if (_documentLoadEpoch != ticket)
                {
                    StartupDiag.DiagMs(
                        "startup-pre-window",
                        "load-superseded",
                        $"path={path} at=cache-hit");
                    return;
                }

                ApplyOpenResult(
                    new OpenDocumentResult.Success(cached),
                    preserveEditModeAfterLoad,
                    deferRenderedDocument: !waitForRendererBeforePublish);
                return;
            }

            StartupDiag.DiagMs("startup-pre-window", "perf-doc cache-miss", $"path={path}");
            var result = await _openDocument.ExecuteAsync(path).ConfigureAwait(true);

            // Currency guard, cache-miss publish path — after this path's last suspension, before
            // its first side effect. Runtime-proven: a reload suspended on a 7MB read while a tab
            // switch won, then published over it (.scratch/bug9/PROOF-site4-trace.txt). Suppresses
            // a superseded FailOpenResult too: publishing LoadError for a document the user already
            // left is the same harm as a stale success.
            if (_documentLoadEpoch != ticket)
            {
                StartupDiag.DiagMs(
                    "startup-pre-window",
                    "load-superseded",
                    $"path={path} at=cache-miss");
                return;
            }

            ApplyOpenResult(result, preserveEditModeAfterLoad);
        }
        finally
        {
            UntrackOpeningPath(openingPath);
        }
    }

    private static string? NormalizeOpeningPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private void TrackOpeningPath(string? path)
    {
        if (path is null)
        {
            return;
        }

        lock (_openingPathsGate)
        {
            _openingPathCounts.TryGetValue(path, out var count);
            _openingPathCounts[path] = count + 1;
        }
    }

    private void UntrackOpeningPath(string? path)
    {
        if (path is null)
        {
            return;
        }

        lock (_openingPathsGate)
        {
            if (!_openingPathCounts.TryGetValue(path, out var count))
            {
                return;
            }

            if (count <= 1)
            {
                _openingPathCounts.Remove(path);
                return;
            }

            _openingPathCounts[path] = count - 1;
        }
    }

    private void ApplyOpenResult(
        OpenDocumentResult result,
        bool preserveEditModeAfterLoad,
        bool deferRenderedDocument = false)
    {
        switch (result)
        {
            case OpenDocumentResult.Success success:
                ApplyLoadedDocument(success.Source, preserveEditModeAfterLoad, deferRenderedDocument);
                break;

            case OpenDocumentResult.NotFound:
            case OpenDocumentResult.AccessDenied:
            case OpenDocumentResult.ReadError:
            case OpenDocumentResult.UnsupportedType:
                FailOpenResult(result);
                break;
        }
    }

    /// <summary>
    /// Apply an already-loaded markdown source in place without going through
    /// the async file read pipeline. Use for tab-switch flows where the open-
    /// documents service already cached the source text and we want to refresh
    /// every downstream consumer (Document, RenderedDocument, viewer surface,
    /// edit session) without taking the user out of their current edit-mode
    /// state. Without this entry point the only public path was OpenPathAsync,
    /// which re-reads the file from disk AND forces IsEditMode=false (line
    /// 1335) — that flash dropped the user back into reader mode for one
    /// dispatcher tick before the caller could re-toggle.
    /// </summary>
    public void ApplyOpenedDocumentInPlace(MarkdownSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ApplyLoadedDocument(source, preserveEditModeAfterLoad: IsEditMode);
    }

    private void ApplyLoadedDocument(
        MarkdownSource source,
        bool preserveEditModeAfterLoad,
        bool deferRenderedDocument = false)
    {
        // Every publish of current-document identity invalidates in-flight loads. This bump is
        // what makes the guards catch the RUNTIME-PROVEN case: the load that lost was superseded
        // by a tab switch, and that switch arrives through ApplyOpenedDocumentInPlace -> here,
        // NOT as a load request. Bumping only on load requests would leave the reload's ticket
        // still latest, and it would publish over the switch exactly as it does today — the fix
        // would ship and silently do nothing (.scratch/bug9/PROOF-site4-trace.txt).
        // Safe for the load path itself: its own guard runs BEFORE this, so the bump lands after
        // the check it would otherwise invalidate.
        _documentLoadEpoch++;
        EditorSession?.ClearRealtimeInDocumentEditHistory();

        // PE r2 E1: publish State BEFORE Document so the sibling-mount bridge
        // sees a single Reconcile with viewerVis=true on the Document write,
        // not a cascade of viewerVis=false→true straddling the State flip.
        // The bridge's triple-gate (isViewer && !isEdit && document is not null)
        // makes the intermediate State=Viewing reconcile safe — Document is
        // still the previous value (null on cold load, or old doc on re-open)
        // so viewerVisible evaluates false. The next assignment then flips
        // Document and we land at viewerVis=true in one transition.
        //
        // Close-path symmetry (see CloseFileCore): Document is nulled BEFORE
        // State drops to NoDocument so the same gate hides the viewer cleanly
        // without a stale-document flash. Load-path symmetry mirrors that:
        // Document is set AFTER State rises to Viewing so the viewer becomes
        // visible only when the document is real.
        State = ViewState.Viewing;
        // Cover-first (atomic teardown): raise the transition cover BEFORE the
        // Document swap below, so the WebView document swap happens under the
        // cover instead of as a visible staged teardown. The TOC keeps its old
        // rows until UpdateDocumentHeadings replaces them with the new model.
        DocumentTransitionStarting?.Invoke(this, EventArgs.Empty);
        Document = source;
        _currentPath = source.Path;
        if (deferRenderedDocument)
        {
            RenderedDocument = RenderedMarkdownDocument.Empty;
            _pendingDeferredRenderedDocument = source;
            StartupDiag.DiagMs(
                "startup-pre-window",
                "perf-doc native-render-deferred-pending",
                $"path={source.Path}");
        }
        else
        {
            _pendingDeferredRenderedDocument = null;
            RenderedDocument = _renderMarkdown.Execute(
                source.Content,
                baseDirectory: TryGetDirectory(source.Path));
        }
        ReadingProgress = 0;
        ClearLoadError();

        if (preserveEditModeAfterLoad)
        {
            if (EditorSession is null)
            {
                EditorSession = new EditorSessionViewModel(
                    source,
                    ReadingPreferences,
                    _renderMarkdown,
                    _imageSourceResolver,
                    _localization);
            }
            else
            {
                EditorSession.ApplyLoadedDocument(source);
            }

            IsEditMode = true;
        }
        else
        {
            IsEditMode = false;
            EditorSession = null;
        }

        if (!_documentModelReadyMarked)
        {
            _documentModelReadyMarked = true;
            _startupMetrics.Mark(StartupStage.DocumentModelReady);
        }

        RefreshWindowTitle();
        UpdateCommandStates();
    }

    private void QueueDeferredRenderedDocument(MarkdownSource source)
    {
        var baseDirectory = TryGetDirectory(source.Path);
        StartupDiag.DiagMs(
            "startup-pre-window",
            "perf-doc native-render-deferred-queued",
            $"path={source.Path}");

        _ = Task.Run(() =>
            {
                StartupDiag.DiagMs(
                    "startup-pre-window",
                    "perf-doc native-render-deferred-start",
                    $"path={source.Path}");
                var rendered = _renderMarkdown.Execute(source.Content, baseDirectory);
                StartupDiag.DiagMs(
                    "startup-pre-window",
                    "perf-doc native-render-deferred-end",
                    $"path={source.Path} blocks={rendered.Blocks.Count}");
                return rendered;
            })
            .ContinueWith(
                task =>
                {
                    if (!task.IsCompletedSuccessfully)
                    {
                        var exceptionName = task.Exception?.GetBaseException().GetType().Name
                            ?? (task.IsCanceled ? "Canceled" : "Unknown");
                        StartupDiag.DiagMs(
                            "startup-pre-window",
                            $"perf-doc native-render-deferred-failed path={source.Path} ex={exceptionName}");
                        return;
                    }

                    Dispatcher.UIThread.Post(
                        () =>
                        {
                            if (!ReferenceEquals(Document, source)
                                || !string.Equals(_currentPath, source.Path, StringComparison.Ordinal))
                            {
                                StartupDiag.DiagMs(
                                    "startup-pre-window",
                                    "perf-doc native-render-deferred-stale",
                                    $"path={source.Path}");
                                return;
                            }

                            RenderedDocument = task.Result;
                            StartupDiag.DiagMs(
                                "startup-pre-window",
                                "perf-doc native-render-deferred-applied",
                                $"path={source.Path} blocks={task.Result.Blocks.Count}");
                        },
                        DispatcherPriority.Background);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
    }

    private void MarkSecondaryFeaturesReady()
    {
        if (_secondaryFeaturesMarked)
        {
            return;
        }

        _secondaryFeaturesMarked = true;
        _startupMetrics.Mark(StartupStage.SecondaryFeatures);
    }

    public void MarkReadableDocumentRendered()
    {
        StartPendingDeferredRenderedDocument();

        if (_readableDocumentMarked || State != ViewState.Viewing || Document is null)
        {
            return;
        }

        _readableDocumentMarked = true;
        _startupMetrics.Mark(StartupStage.ReadableDocument);
    }

    private void StartPendingDeferredRenderedDocument()
    {
        var pending = _pendingDeferredRenderedDocument;
        if (pending is null
            || !ReferenceEquals(Document, pending)
            || !string.Equals(_currentPath, pending.Path, StringComparison.Ordinal))
        {
            return;
        }

        _pendingDeferredRenderedDocument = null;
        QueueDeferredRenderedDocument(pending);
    }

    private void ApplySavedDocument(MarkdownSource source)
    {
        _pendingDeferredRenderedDocument = null;

        // P2 scroll-preservation: a reading-mode Ctrl+S persists content the
        // viewer ALREADY shows (the in-place edit patched _document to the buffer),
        // so re-publishing Document (reference identity -> cold re-render) and
        // re-running _renderMarkdown.Execute (a synchronous whole-document parse)
        // would reset the scroll for no visible change. Skip both when the saved
        // bytes and path already match the live document; the baseline advance
        // below still clears the dirty marker. Edit-mode saves keep _document at
        // disk content, so they never match here and re-publish as before.
        var alreadyRendered = _document is { } current
            && string.Equals(current.Content, source.Content, StringComparison.Ordinal)
            && string.Equals(current.Path, source.Path, StringComparison.Ordinal);
        if (!alreadyRendered)
        {
            Document = source;
            RenderedDocument = _renderMarkdown.Execute(
                source.Content,
                baseDirectory: TryGetDirectory(source.Path));
        }

        _currentPath = source.Path;

        if (EditorSession is null)
        {
            EditorSession = new EditorSessionViewModel(
                source,
                ReadingPreferences,
                _renderMarkdown,
                _imageSourceResolver,
                _localization);
        }
        else
        {
            EditorSession.ApplySavedDocument(source);
        }

        RefreshWindowTitle();
        UpdateCommandStates();
    }

    private void FailOpenResult(OpenDocumentResult result)
    {
        CloseOverlayCore();
        IsEditMode = false;
        EditorSession = null;
        _pendingDeferredRenderedDocument = null;
        SetLoadError(result);
        RefreshWindowTitle();
        UpdateCommandStates();
    }

    private async Task RunWithDirtyCheckAsync(PendingDirtyActionKind kind, Func<Task> action, Action? onCancel = null)
    {
        if (IsDirtyPromptOpen)
        {
            return;
        }

        if (!RequiresDirtyResolution)
        {
            await action().ConfigureAwait(true);
            return;
        }

        QueueDirtyAction(kind, action, onCancel);
    }

    // Mode-independent: a reading-mode in-place edit now dirties the session, so
    // close / reload / open / bulk-close must prompt for it too (not only edit
    // mode). Widening this one predicate automatically extends the existing
    // dirty-resolution machinery (RunWithDirtyCheckAsync, TryQueueCloseRequest,
    // RequestBulkCloseWithDirtyCheckAsync) to reading-mode dirty.
    private bool RequiresDirtyResolution => EditorSession?.IsDirty == true;

    private void QueueDirtyAction(PendingDirtyActionKind kind, Func<Task> action, Action? onCancel = null)
    {
        if (IsDirtyPromptOpen)
        {
            return;
        }

        _pendingDirtyAction = action;
        _pendingDirtyCancelAction = onCancel;
        SetDirtyPrompt(kind);
    }

    private async Task ContinuePendingDirtyActionAsync()
    {
        var pendingAction = _pendingDirtyAction;
        ClearDirtyPrompt();
        if (pendingAction is null)
        {
            return;
        }

        await pendingAction().ConfigureAwait(true);
    }

    private void ClearDirtyPrompt()
    {
        ClearDirtyPromptState();
    }

    private async Task<SaveExecutionOutcome> SaveEditorAsync(bool promptForPathWhenMissing, bool forceSaveAs)
    {
        if (EditorSession is null)
        {
            return new SaveExecutionOutcome(false, new SaveDocumentResult.InvalidPath(string.Empty));
        }

        var targetPath = forceSaveAs ? null : EditorSession.CurrentPath;
        if (string.IsNullOrWhiteSpace(targetPath) && promptForPathWhenMissing)
        {
            targetPath = await PickSavePathAsync(EditorSession.FileName).ConfigureAwait(true);
        }
        else if (forceSaveAs)
        {
            targetPath = await PickSavePathAsync(EditorSession.FileName).ConfigureAwait(true);
        }

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return new SaveExecutionOutcome(true, null);
        }

        var result = await _saveDocument.ExecuteAsync(targetPath, EditorSession.SourceText).ConfigureAwait(true);
        return new SaveExecutionOutcome(false, result);
    }

    private async Task<string?> PickSavePathAsync(string? currentFileName)
        => await _filePicker
            .PickSaveMarkdownFileAsync(NormalizeSuggestedFileName(currentFileName))
            .ConfigureAwait(true);

    private void DiscardEditorChanges()
    {
        if (EditorSession is null)
        {
            return;
        }

        // Capture the persisted baseline BEFORE the revert (DiscardChanges moves
        // SourceText back to it; LastPersistedSource itself is unchanged).
        var persisted = EditorSession.LastPersistedSource;

        EditorSession.ClearRealtimeInDocumentEditHistory();
        EditorSession.DiscardChanges();

        // R2 (data-loss): a reading-mode in-place edit patched _document, both
        // shared WebView hosts, and openDocs.SourceText to UNSAVED content (dirty,
        // never written to disk). Reverting only the session buffer would leave the
        // discarded edit on those surfaces, and a tab switch-back (IsLoaded skips
        // the disk re-read) would then render it as truth. When _document still
        // holds the divergent content, republish from the persisted baseline: the
        // Document setter drives a full viewer re-render and the Document->openDocs
        // mirror re-syncs the tab text + clears its dirty marker (a full re-render
        // is fine — discard is rare). Suppress the one-shot reveal cover so the
        // in-place revert does not flash a document-switch cover. Edit-mode discard
        // leaves _document at disk content, so this branch is skipped there.
        if (_document is { } current
            && !string.Equals(current.Content, persisted, StringComparison.Ordinal))
        {
            _pendingDeferredRenderedDocument = null;
            SuppressNextDocumentReveal?.Invoke(this, EventArgs.Empty);
            var restoredSource = new MarkdownSource(current.Path, current.FileName, persisted);
            Document = restoredSource;
            RenderedDocument = _renderMarkdown.Execute(
                persisted,
                baseDirectory: TryGetDirectory(current.Path));
            InPlaceEditDiscarded?.Invoke(this, restoredSource);
        }

        RefreshDocumentSummary();
        RefreshWindowTitle();
        UpdateCommandStates();
    }

    private void ApplyTheme(ThemeMode mode)
    {
        Theme = mode;
        _themeService.Apply(mode, ReadingPreferences.LightPalette);
        EffectiveTheme = _themeService.GetEffectiveTheme();
    }

    private void ApplyLightPalette(LightPaletteMode palette)
    {
        RaiseThemeTransitionStartingIfEffectiveThemeWillChange(Theme, palette);
        _selectedLightPalette = palette;
        ApplyReadingPreferences(ReadingPreferences with { LightPalette = palette });
        _themeService.Apply(Theme, palette);
        EffectiveTheme = _themeService.GetEffectiveTheme();
        OnPropertyChanged(nameof(IsOriginalPaletteSelected));
        OnPropertyChanged(nameof(IsWhitePaletteSelected));
    }

    private void ApplyThemeAndReadingPreferences(
        ThemeMode theme,
        ReadingPreferences preferences,
        bool persistPreferences = true)
    {
        var normalizedTheme = NormalizeTheme(theme);
        var normalizedPreferences = ReadingPreferences.Normalize(preferences);

        RaiseThemeTransitionStartingIfEffectiveThemeWillChange(
            normalizedTheme,
            normalizedPreferences.LightPalette);
        ApplyReadingPreferences(normalizedPreferences, persistPreferences);
        ApplyTheme(normalizedTheme);
    }

    private void RaiseThemeTransitionStartingIfEffectiveThemeWillChange(
        ThemeMode theme,
        LightPaletteMode lightPalette)
    {
        var target = ResolveEffectiveTheme(theme, lightPalette);
        if (target == ThemeMode.System || target == EffectiveTheme)
        {
            return;
        }

        ThemeTransitionStarting?.Invoke(this, new ThemeTransitionStartingEventArgs(target));
    }

    private static ThemeMode ResolveEffectiveTheme(ThemeMode theme, LightPaletteMode lightPalette)
        => theme switch
        {
            ThemeMode.Dark => ThemeMode.Dark,
            ThemeMode.Light => lightPalette == LightPaletteMode.White
                ? ThemeMode.ClassicWhite
                : ThemeMode.Light,
            ThemeMode.ClassicWhite => ThemeMode.ClassicWhite,
            _ => ThemeMode.System
        };

    private void ApplyReadingPreferences(ReadingPreferences preferences, bool persist = true)
    {
        var normalized = ReadingPreferences.Normalize(preferences);
        if (normalized == ReadingPreferences)
        {
            return;
        }

        ReadingPreferences = normalized;
        if (persist)
        {
            PersistReadingPreferences(normalized);
        }
    }

    private void PersistReadingPreferences(ReadingPreferences preferences)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _settings.SavePreferencesAsync(preferences).ConfigureAwait(false);
            }
            catch
            {
                // Persistence remains best-effort; failed saving of reading
                // preferences must never interrupt the viewer or editor loop.
            }
        });
    }

    private void OnEditorSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (EditorSession is null)
        {
            return;
        }

        if (e.PropertyName == nameof(EditorSessionViewModel.CurrentPath))
        {
            _currentPath = EditorSession.CurrentPath;
        }

        if (e.PropertyName == nameof(EditorSessionViewModel.SourceText))
        {
            // The delimiter review sheet pins this buffer, so a move away from the pin
            // must reach it — through THIS subscription, the one that already exists, not
            // a second one with its own lifetime to get wrong.
            NoteDocumentHealthReviewBufferMoved();
        }

        if (e.PropertyName is nameof(EditorSessionViewModel.SourceText)
            or nameof(EditorSessionViewModel.LastPersistedSource)
            or nameof(EditorSessionViewModel.FileName)
            or nameof(EditorSessionViewModel.CurrentPath))
        {
            RefreshDocumentSummary();
            RefreshWindowTitle();
            UpdateCommandStates();
        }
        else if (e.PropertyName is nameof(EditorSessionViewModel.CanUndoRealtimeEdits)
            or nameof(EditorSessionViewModel.CanRedoRealtimeEdits))
        {
            UpdateCommandStates();
        }
    }

    private void RefreshDocumentSummary()
    {
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(TitleFileDisplayName));
        OnPropertyChanged(nameof(HasDocumentTitle));
        OnPropertyChanged(nameof(WordCount));
        OnPropertyChanged(nameof(ReadTimeMinutes));
        OnPropertyChanged(nameof(WordCountStatusLabel));
        OnPropertyChanged(nameof(ReadTimeStatusLabel));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(ShowsDirtySaveButton));
    }

    private void RefreshWindowTitle()
    {
        if (State != ViewState.Viewing)
        {
            WindowTitle = "MarkMello";
            return;
        }

        WindowTitle = string.IsNullOrWhiteSpace(FileName)
            ? "MarkMello"
            : $"{TitleFileDisplayName} — MarkMello";
    }

    private void UpdateCommandStates()
    {
        ReloadCommand.NotifyCanExecuteChanged();
        CloseFileCommand.NotifyCanExecuteChanged();
        ToggleEditModeCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        SaveAsCommand.NotifyCanExecuteChanged();
        UndoRealtimeInDocumentEditCommand.NotifyCanExecuteChanged();
        RedoRealtimeInDocumentEditCommand.NotifyCanExecuteChanged();
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
        DownloadUpdateCommand.NotifyCanExecuteChanged();
        OpenDownloadedUpdateCommand.NotifyCanExecuteChanged();
        OpenAppExportCommand.NotifyCanExecuteChanged();
        ExportPdfCommand.NotifyCanExecuteChanged();
        ExportHtmlCommand.NotifyCanExecuteChanged();
        PrintCommand.NotifyCanExecuteChanged();
        CancelExportCommand.NotifyCanExecuteChanged();

        OnPropertyChanged(nameof(CanCheckForUpdates));
        OnPropertyChanged(nameof(CanDownloadAvailableUpdate));
        OnPropertyChanged(nameof(CanOpenDownloadedUpdate));
        OnPropertyChanged(nameof(IsUpdateBusy));
        OnPropertyChanged(nameof(UpdateBusyIndicatorOpacity));
        OnPropertyChanged(nameof(DownloadUpdateActionOpacity));
        OnPropertyChanged(nameof(OpenDownloadedUpdateActionOpacity));
        OnPropertyChanged(nameof(CheckForUpdatesLabel));
        OnPropertyChanged(nameof(CheckForUpdatesIdleLabel));
        OnPropertyChanged(nameof(CheckForUpdatesBusyLabel));
        OnPropertyChanged(nameof(DownloadUpdateLabel));
        OnPropertyChanged(nameof(DownloadUpdateIdleLabel));
        OnPropertyChanged(nameof(DownloadUpdateBusyLabel));
        OnPropertyChanged(nameof(DownloadedUpdateActionLabel));
        OnPropertyChanged(nameof(UpdateStateBadge));
        OnPropertyChanged(nameof(AppMenuUpdateStateBadge));
    }

    private static string GetProductVersion()
    {
        var assembly = GetProductAssembly();

        var informationalVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            var buildMetadataIndex = informationalVersion.IndexOf('+');
            return buildMetadataIndex >= 0
                ? informationalVersion[..buildMetadataIndex]
                : informationalVersion;
        }

        var version = assembly.GetName().Version;
        return version is null
            ? "1.0.0"
            : $"{version.Major}.{Math.Max(version.Minor, 0)}.{Math.Max(version.Build, 0)}";
    }

    private static string GetRepositoryUrl()
    {
        var explicitUrl = GetAssemblyMetadata("MarkMelloRepositoryUrl");
        if (!string.IsNullOrWhiteSpace(explicitUrl))
        {
            return explicitUrl;
        }

        var owner = GetAssemblyMetadata("MarkMelloReleaseOwner");
        var repo = GetAssemblyMetadata("MarkMelloReleaseRepo");
        return string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo)
            ? "https://github.com/applicate2628/MarkMello"
            : $"https://github.com/{owner}/{repo}";
    }

    private static string? GetAssemblyMetadata(string key)
        => GetProductAssembly()
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key.Equals(key, StringComparison.Ordinal))
            ?.Value;

    private static Assembly GetProductAssembly()
        => Assembly.GetEntryAssembly() ?? typeof(MainWindowViewModel).Assembly;

    private void CloseOverlayCore()
    {
        ShellOverlay = ShellOverlayKind.None;
    }

    private void CloseAppOverlayCore()
    {
        if (ShellOverlay is
            ShellOverlayKind.AppMenu
            or ShellOverlayKind.AppExport
            or ShellOverlayKind.AppRecent
            or ShellOverlayKind.AppSettings
            or ShellOverlayKind.AppAbout
            or ShellOverlayKind.AppUpdates)
        {
            ShellOverlay = ShellOverlayKind.None;
        }
    }

    private string? CurrentDocumentPath => EditorSession?.CurrentPath ?? _currentPath ?? Document?.Path;

    private static int CountWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        var trimmed = text.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            return 0;
        }

        var count = 0;
        var inWord = false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }

        return count;
    }

    private static string? TryGetDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetDirectoryName(path);
        }
        catch
        {
            return null;
        }
    }

    private enum PendingDirtyActionKind
    {
        OpenFile,
        CreateNewDocument,
        CloseFile,
        Reload,
        LeaveEditMode,
        CloseWindow
    }

    private readonly record struct SaveExecutionOutcome(bool Cancelled, SaveDocumentResult? Result);
}
