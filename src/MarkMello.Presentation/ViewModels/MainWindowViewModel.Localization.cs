using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MarkMello.Application.Updates;
using MarkMello.Application.UseCases;
using MarkMello.Domain;
using MarkMello.Presentation.Localization;
using System.ComponentModel;

namespace MarkMello.Presentation.ViewModels;

public partial class MainWindowViewModel
{
    private PendingDirtyActionKind? _dirtyPromptKind;
    private SaveDocumentResult? _dirtyPromptErrorResult;
    private OpenDocumentResult? _loadErrorResult;
    private UpdateStatusSnapshot _updateStatus = UpdateStatusSnapshot.Default;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSystemLanguageSelected))]
    [NotifyPropertyChangedFor(nameof(IsEnglishLanguageSelected))]
    [NotifyPropertyChangedFor(nameof(IsRussianLanguageSelected))]
    private AppLanguage _language = AppLanguage.System;

    public bool IsSystemLanguageSelected => Language == AppLanguage.System;

    public bool IsEnglishLanguageSelected => Language == AppLanguage.English;

    public bool IsRussianLanguageSelected => Language == AppLanguage.Russian;

    private IReadOnlyList<LanguageSelectionItem>? _languageOptions;

    public IReadOnlyList<LanguageSelectionItem> LanguageOptions =>
        _languageOptions ??= CreateLanguageOptions();

    public LanguageSelectionItem? SelectedLanguageOption
    {
        get => LanguageOptions.FirstOrDefault(option => option.Language == Language);
        set
        {
            if (value is not null)
            {
                ApplyLanguageSelection(value.Language);
            }
        }
    }

    private static readonly string[] LocalizedBindingPropertyNames =
    [
        nameof(AboutCreatedByPrefix),
        nameof(AboutCreditsLabel),
        nameof(AboutCreditsPeriod),
        nameof(AboutForkLabel),
        nameof(AboutHeader),
        nameof(AboutHint),
        nameof(AboutLabel),
        nameof(AboutLicenseHint),
        nameof(AboutLicenseLabel),
        nameof(AboutNoticeHint),
        nameof(AboutNoticeLabel),
        nameof(AboutRepositoryLabel),
        nameof(AboutVersionHint),
        nameof(AboutVersionLabel),
        nameof(AlwaysOnTopHint),
        nameof(AlwaysOnTopLabel),
        nameof(AlwaysOnTopOff),
        nameof(AlwaysOnTopOn),
        nameof(AppMenuCloseFileHint),
        nameof(AppMenuCloseFileLabel),
        nameof(AppMenuExportHint),
        nameof(AppMenuExportLabel),
        nameof(AppMenuHeader),
        nameof(AppMenuOpenFileHint),
        nameof(AppMenuOpenFileLabel),
        nameof(AppMenuPrintHint),
        nameof(AppMenuPrintLabel),
        nameof(AppMenuRecentHeader),
        nameof(AppMenuRecentHint),
        nameof(AppMenuSettingsHint),
        nameof(AppMenuSettingsLabel),
        nameof(AppMenuTocHint),
        nameof(AppMenuTocLabel),
        nameof(AppMenuTooltip),
        nameof(FindBarTooltip),
        nameof(TocPanelEmpty),
        nameof(TocPanelHeader),
        nameof(MetaToggle),
        nameof(AppSettingsHeader),
        nameof(AppExportHeader),
        nameof(AppRecentHeader),
        nameof(DirtyPromptCancel),
        nameof(DirtyPromptDiscard),
        nameof(DirtyPromptSave),
        nameof(DragDropHint),
        nameof(EditToggleTooltip),
        nameof(SaveAsTooltip),
        nameof(SaveTooltip),
        nameof(LanguageHint),
        nameof(LanguageLabel),
        nameof(LoadErrorOpenAnotherFile),
        nameof(LoadErrorPress),
        nameof(LoadErrorToDismiss),
        nameof(LoadErrorTryAgain),
        nameof(MetaCurrent),
        nameof(MetaOpen),
        nameof(MetaReset),
        nameof(OverlayBackToMenu),
        nameof(OverlayCloseExport),
        nameof(OverlayCloseRecent),
        nameof(OverlayBackToSettings),
        nameof(OverlayCloseAbout),
        nameof(OverlayCloseMenu),
        nameof(OverlayCloseSettings),
        nameof(OverlayCloseUpdates),
        nameof(ExportCancelLabel),
        nameof(ExportCancelHint),
        nameof(ExportPdfLabel),
        nameof(ExportPdfHint),
        nameof(ExportHtmlLabel),
        nameof(ExportHtmlHint),
        nameof(ExportPdfDialogTitle),
        nameof(ExportHtmlDialogTitle),
        nameof(PdfDocuments),
        nameof(HtmlDocuments),
        nameof(ExportFailedTitle),
        nameof(ExportFailureDetailsFormat),
        nameof(ExportFailureNoticeTitle),
        nameof(ExportFailureNoticeGuidance),
        nameof(ExportFailureNoticeDetails),
        nameof(ExportFailureNoticeDiagnosticLabel),
        nameof(ExportFailureNoticeDismissLabel),
        nameof(ReadingFontHint),
        nameof(ReadingFontLabel),
        nameof(ReadingFontMono),
        nameof(ReadingFontSans),
        nameof(ReadingFontSerif),
        nameof(ReadingHeader),
        nameof(ReadingLineHeightHint),
        nameof(ReadingLineHeightLabel),
        nameof(ReadingMinimapAuto),
        nameof(ReadingMinimapHint),
        nameof(ReadingMinimapLabel),
        nameof(ReadingMinimapOff),
        nameof(ReadingMinimapOn),
        nameof(ReadingModeSmoothDurationHint),
        nameof(ReadingModeSmoothDurationLabel),
        nameof(ReadingModeSmoothHint),
        nameof(ReadingModeSmoothLabel),
        nameof(ReadingModeSmoothOff),
        nameof(ReadingModeSmoothOn),
        nameof(ReadingPaletteHint),
        nameof(ReadingPaletteLabel),
        nameof(ReadingPaletteOriginal),
        nameof(ReadingPaletteWhite),
        nameof(ReadingRendererHint),
        nameof(ReadingRendererLabel),
        nameof(ReadingRendererNative),
        nameof(ReadingRendererWebView),
        nameof(ReadingResizerAlways),
        nameof(ReadingResizerHint),
        nameof(ReadingResizerLabel),
        nameof(ReadingResizerOnHover),
        nameof(ReadingSettingsTooltip),
        nameof(ReadingSizeHint),
        nameof(ReadingSizeLabel),
        // The width row's constraint sentence. ContentWidthLabel is deliberately
        // NOT here: it is bare digits plus "px", exactly like FontSizeLabel, and
        // carries no localized text to refresh.
        nameof(ContentWidthConstraintHint),
        nameof(ReadingWidthHint),
        nameof(ReadingWidthLabel),
        nameof(ReadingWidthMedium),
        nameof(ReadingWidthNarrow),
        nameof(ReadingWidthWide),
        nameof(RecentClearHint),
        nameof(RecentClearLabel),
        nameof(RecentRemoveEntryTooltip),
        nameof(ResetSettingsHint),
        nameof(ResetSettingsLabel),
        nameof(StatusOpen),
        nameof(StatusPrefs),
        nameof(TitleBarClose),
        nameof(TitleBarMaximize),
        nameof(TitleBarMinimize),
        nameof(TitleBarRestore),
        nameof(UpdatesHeader),
        nameof(UpdatesHint),
        nameof(UpdatesLabel),
        nameof(UpdateNotificationDismiss),
        nameof(WelcomeCreateMd),
        nameof(WelcomeDropHint),
        nameof(WelcomeOpenFile),
        nameof(WelcomeTagline),
    ];

    public string AboutCreatedByPrefix => _localization["AboutCreatedByPrefix"];
    public string AboutCreditsLabel => _localization["AboutCreditsLabel"];
    public string AboutCreditsPeriod => _localization["AboutCreditsPeriod"];
    public string AboutForkLabel => _localization["AboutForkLabel"];
    public string AboutHeader => _localization["AboutHeader"];
    public string AboutHint => _localization["AboutHint"];
    public string AboutLabel => _localization["AboutLabel"];
    public string AboutLicenseHint => _localization["AboutLicenseHint"];
    public string AboutLicenseLabel => _localization["AboutLicenseLabel"];
    public string AboutNoticeHint => _localization["AboutNoticeHint"];
    public string AboutNoticeLabel => _localization["AboutNoticeLabel"];
    public string AboutRepositoryLabel => _localization["AboutRepositoryLabel"];
    public string AboutVersionHint => _localization["AboutVersionHint"];
    public string AboutVersionLabel => _localization["AboutVersionLabel"];
    public string AlwaysOnTopHint => _localization["AlwaysOnTopHint"];
    public string AlwaysOnTopLabel => _localization["AlwaysOnTopLabel"];
    public string AlwaysOnTopOff => _localization["AlwaysOnTopOff"];
    public string AlwaysOnTopOn => _localization["AlwaysOnTopOn"];
    public string AppMenuCloseFileHint => _localization["AppMenuCloseFileHint"];
    public string AppMenuCloseFileLabel => _localization["AppMenuCloseFileLabel"];
    public string AppMenuExportHint => _localization["AppMenuExportHint"];
    public string AppMenuExportLabel => _localization["AppMenuExportLabel"];
    public string AppMenuHeader => _localization["AppMenuHeader"];
    public string AppMenuOpenFileHint => _localization["AppMenuOpenFileHint"];
    public string AppMenuOpenFileLabel => _localization["AppMenuOpenFileLabel"];
    public string AppMenuPrintHint => _localization["AppMenuPrintHint"];
    public string AppMenuPrintLabel => _localization["AppMenuPrintLabel"];
    public string AppMenuRecentHeader => _localization["AppMenuRecentHeader"];
    public string AppMenuRecentHint => _localization["AppMenuRecentHint"];
    public string AppMenuSettingsHint => _localization["AppMenuSettingsHint"];
    public string AppMenuSettingsLabel => _localization["AppMenuSettingsLabel"];
    public string AppMenuTocHint => _localization["AppMenuTocHint"];
    public string AppMenuTocLabel => _localization["AppMenuTocLabel"];
    public string AppMenuTooltip => _localization["AppMenuTooltip"];
    public string FindBarTooltip => _localization["FindBarTooltip"];
    public string TocPanelEmpty => _localization["TocPanelEmpty"];
    public string TocPanelHeader => _localization["TocPanelHeader"];
    public string MetaToggle => _localization["MetaToggle"];
    public string AppSettingsHeader => _localization["AppSettingsHeader"];
    public string AppExportHeader => _localization["AppExportHeader"];
    public string AppRecentHeader => _localization["AppRecentHeader"];
    public string DirtyPromptCancel => _localization["DirtyPromptCancel"];
    public string DirtyPromptDiscard => _localization["DirtyPromptDiscard"];
    public string DirtyPromptSave => _localization["DirtyPromptSave"];
    public string DragDropHint => _localization["DragDropHint"];
    public string EditToggleTooltip => _localization["EditToggleTooltip"];
    public string SaveAsTooltip => _localization["SaveAsTooltip"];
    public string SaveTooltip => _localization["SaveTooltip"];
    public string LanguageHint => _localization["LanguageHint"];
    public string LanguageLabel => _localization["LanguageLabel"];
    public string LoadErrorOpenAnotherFile => _localization["LoadErrorOpenAnotherFile"];
    public string LoadErrorPress => _localization["LoadErrorPress"];
    public string LoadErrorToDismiss => _localization["LoadErrorToDismiss"];
    public string LoadErrorTryAgain => _localization["LoadErrorTryAgain"];
    public string MetaCurrent => _localization["MetaCurrent"];
    public string MetaOpen => _localization["MetaOpen"];
    public string MetaReset => _localization["MetaReset"];
    public string OverlayBackToMenu => _localization["OverlayBackToMenu"];
    public string OverlayCloseExport => _localization["OverlayCloseExport"];
    public string OverlayCloseRecent => _localization["OverlayCloseRecent"];
    public string OverlayBackToSettings => _localization["OverlayBackToSettings"];
    public string OverlayCloseAbout => _localization["OverlayCloseAbout"];
    public string OverlayCloseMenu => _localization["OverlayCloseMenu"];
    public string OverlayCloseSettings => _localization["OverlayCloseSettings"];
    public string OverlayCloseUpdates => _localization["OverlayCloseUpdates"];
    public string ExportCancelLabel => _localization["ExportCancelLabel"];
    public string ExportCancelHint => _localization["ExportCancelHint"];
    public string ExportPdfLabel => _localization["ExportPdfLabel"];
    public string ExportPdfHint => _localization["ExportPdfHint"];
    public string ExportHtmlLabel => _localization["ExportHtmlLabel"];
    public string ExportHtmlHint => _localization["ExportHtmlHint"];
    public string ExportPdfDialogTitle => _localization["ExportPdfDialogTitle"];
    public string ExportHtmlDialogTitle => _localization["ExportHtmlDialogTitle"];
    public string PdfDocuments => _localization["PdfDocuments"];
    public string HtmlDocuments => _localization["HtmlDocuments"];
    public string ExportFailedTitle => _localization["ExportFailedTitle"];
    public string ExportFailureDetailsFormat => _localization["ExportFailureDetailsFormat"];
    public string ReadingFontHint => _localization["ReadingFontHint"];
    public string ReadingFontLabel => _localization["ReadingFontLabel"];
    public string ReadingFontMono => _localization["ReadingFontMono"];
    public string ReadingFontSans => _localization["ReadingFontSans"];
    public string ReadingFontSerif => _localization["ReadingFontSerif"];
    public string ReadingHeader => _localization["ReadingHeader"];
    public string ReadingLineHeightHint => _localization["ReadingLineHeightHint"];
    public string ReadingLineHeightLabel => _localization["ReadingLineHeightLabel"];
    public string ReadingMinimapAuto => _localization["ReadingMinimapAuto"];
    public string ReadingMinimapHint => _localization["ReadingMinimapHint"];
    public string ReadingMinimapLabel => _localization["ReadingMinimapLabel"];
    public string ReadingMinimapOff => _localization["ReadingMinimapOff"];
    public string ReadingMinimapOn => _localization["ReadingMinimapOn"];
    public string ReadingModeSmoothDurationHint => _localization["ReadingModeSmoothDurationHint"];
    public string ReadingModeSmoothDurationLabel => _localization["ReadingModeSmoothDurationLabel"];
    public string ReadingModeSmoothHint => _localization["ReadingModeSmoothHint"];
    public string ReadingModeSmoothLabel => _localization["ReadingModeSmoothLabel"];
    public string ReadingModeSmoothOff => _localization["ReadingModeSmoothOff"];
    public string ReadingModeSmoothOn => _localization["ReadingModeSmoothOn"];
    public string ReadingPaletteHint => _localization["ReadingPaletteHint"];
    public string ReadingPaletteLabel => _localization["ReadingPaletteLabel"];
    public string ReadingPaletteOriginal => _localization["ReadingPaletteOriginal"];
    public string ReadingPaletteWhite => _localization["ReadingPaletteWhite"];
    public string ReadingRendererHint => _localization["ReadingRendererHint"];
    public string ReadingRendererLabel => _localization["ReadingRendererLabel"];
    public string ReadingRendererNative => _localization["ReadingRendererNative"];
    public string ReadingRendererWebView => _localization["ReadingRendererWebView"];
    public string ReadingResizerAlways => _localization["ReadingResizerAlways"];
    public string ReadingResizerHint => _localization["ReadingResizerHint"];
    public string ReadingResizerLabel => _localization["ReadingResizerLabel"];
    public string ReadingResizerOnHover => _localization["ReadingResizerOnHover"];
    public string ReadingSettingsTooltip => _localization["ReadingSettingsTooltip"];
    public string ReadingSizeHint => _localization["ReadingSizeHint"];
    public string ReadingSizeLabel => _localization["ReadingSizeLabel"];
    public string ReadingWidthHint => _localization["ReadingWidthHint"];
    public string ReadingWidthLabel => _localization["ReadingWidthLabel"];
    public string ReadingWidthMedium => _localization["ReadingWidthMedium"];
    public string ReadingWidthNarrow => _localization["ReadingWidthNarrow"];
    public string ReadingWidthWide => _localization["ReadingWidthWide"];
    public string RecentClearHint => _localization["RecentClearHint"];
    public string RecentClearLabel => _localization["RecentClearLabel"];
    public string RecentRemoveEntryTooltip => _localization["RecentRemoveEntryTooltip"];
    public string ResetSettingsHint => _localization["ResetSettingsHint"];
    public string ResetSettingsLabel => _localization["ResetSettingsLabel"];
    public string StatusOpen => _localization["StatusOpen"];
    public string StatusPrefs => _localization["StatusPrefs"];
    public string TitleBarClose => _localization["TitleBarClose"];
    public string TitleBarMaximize => _localization["TitleBarMaximize"];
    public string TitleBarMinimize => _localization["TitleBarMinimize"];
    public string TitleBarRestore => _localization["TitleBarRestore"];
    public string UpdatesHeader => _localization["UpdatesHeader"];
    public string UpdatesHint => _localization["UpdatesHint"];
    public string UpdatesLabel => _localization["UpdatesLabel"];
    public string UpdateNotificationDismiss => _localization["UpdateNotificationDismiss"];
    public string WelcomeCreateMd => _localization["WelcomeCreateMd"];
    public string WelcomeDropHint => _localization["WelcomeDropHint"];
    public string WelcomeOpenFile => _localization["WelcomeOpenFile"];
    public string WelcomeTagline => _localization["WelcomeTagline"];

    public string WordCountStatusLabel => _localization.Format("StatusWordCount", WordCount);

    public string ReadTimeStatusLabel => _localization.Format("StatusReadTime", ReadTimeMinutes);

    [RelayCommand]
    private void SelectSystemLanguage() => ApplyLanguageSelection(AppLanguage.System);

    [RelayCommand]
    private void SelectEnglishLanguage() => ApplyLanguageSelection(AppLanguage.English);

    [RelayCommand]
    private void SelectRussianLanguage() => ApplyLanguageSelection(AppLanguage.Russian);

    private void OnLocalizationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsLocalizationChangeNotification(e.PropertyName))
        {
            return;
        }

        RefreshLocalizedProperties();
    }

    partial void OnLanguageChanged(AppLanguage value)
    {
        OnPropertyChanged(nameof(SelectedLanguageOption));
    }

    partial void OnThemeChanged(ThemeMode value)
    {
        OnPropertyChanged(nameof(IsOriginalPaletteSelected));
        OnPropertyChanged(nameof(IsWhitePaletteSelected));
    }

    private static bool IsLocalizationChangeNotification(string? propertyName)
        => string.IsNullOrEmpty(propertyName)
           || propertyName == nameof(ILocalizationService.SelectedLanguage)
           || propertyName == nameof(ILocalizationService.EffectiveLanguage)
           || propertyName == nameof(ILocalizationService.Culture)
           || propertyName == "Item"
           || propertyName == "Item[]";

    private void ApplyLanguageSelection(AppLanguage language, bool persist = true)
    {
        var normalized = NormalizeLanguage(language);
        if (Language == normalized && _localization.SelectedLanguage == normalized)
        {
            return;
        }

        Language = normalized;
        _localization.SetLanguage(normalized);
        UpdateDraftFileName();

        if (persist)
        {
            PersistLanguage(normalized);
        }
    }

    private void ApplyThemeSelection(ThemeMode theme, bool persist = true)
    {
        var normalized = NormalizeTheme(theme);
        if (Theme == normalized)
        {
            return;
        }

        RaiseThemeTransitionStartingIfEffectiveThemeWillChange(normalized, ReadingPreferences.LightPalette);
        ApplyTheme(normalized);

        if (persist)
        {
            PersistTheme(normalized);
        }
    }

    private void PersistTheme(ThemeMode theme)
    {
        try
        {
            _settings.SaveThemeAsync(theme).AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            // Theme persistence remains best-effort for the same reason
            // as the rest of the lightweight app settings.
        }
    }

    private void PersistLanguage(AppLanguage language)
    {
        try
        {
            _settings.SaveLanguageAsync(language).AsTask().GetAwaiter().GetResult();
        }
        catch
        {
            // Language persistence remains best-effort for the same reason
            // as the rest of the lightweight app settings.
        }
    }

    private void RefreshLocalizedProperties()
    {
        _languageOptions = CreateLanguageOptions();

        NotifyLocalizedBindingPropertiesChanged();
        EditorSession?.RefreshLocalizedProperties();

        OnPropertyChanged(nameof(EditToggleLabel));
        OnPropertyChanged(nameof(EditShortcutLabel));
        OnPropertyChanged(nameof(NextThemeHint));
        OnPropertyChanged(nameof(CheckForUpdatesLabel));
        OnPropertyChanged(nameof(CheckForUpdatesIdleLabel));
        OnPropertyChanged(nameof(CheckForUpdatesBusyLabel));
        OnPropertyChanged(nameof(DownloadUpdateLabel));
        OnPropertyChanged(nameof(DownloadUpdateIdleLabel));
        OnPropertyChanged(nameof(DownloadUpdateBusyLabel));
        OnPropertyChanged(nameof(DownloadedUpdateActionLabel));
        OnPropertyChanged(nameof(UpdateStateBadge));
        OnPropertyChanged(nameof(AppMenuUpdateStateBadge));
        OnPropertyChanged(nameof(HeaderUpdateNoticeText));
        OnPropertyChanged(nameof(HeaderUpdateNoticeTooltip));
        OnPropertyChanged(nameof(DocumentHealthBannerText));
        OnPropertyChanged(nameof(DocumentHealthBannerTooltip));
        OnPropertyChanged(nameof(DocumentHealthDismissLabel));
        RefreshDocumentHealthReviewTexts();
        OnPropertyChanged(nameof(IsSystemLanguageSelected));
        OnPropertyChanged(nameof(IsEnglishLanguageSelected));
        OnPropertyChanged(nameof(IsRussianLanguageSelected));
        OnPropertyChanged(nameof(LanguageOptions));
        OnPropertyChanged(nameof(SelectedLanguageOption));
        OnPropertyChanged(nameof(WordCountStatusLabel));
        OnPropertyChanged(nameof(ReadTimeStatusLabel));
        OnPropertyChanged(nameof(FontSizeLabel));
        OnPropertyChanged(nameof(LineHeightLabel));

        RefreshDirtyPromptTexts();
        RefreshLoadErrorTexts();
        RefreshUpdateStatusTexts();
    }

    private void NotifyLocalizedBindingPropertiesChanged()
    {
        foreach (var propertyName in LocalizedBindingPropertyNames)
        {
            OnPropertyChanged(propertyName);
        }
    }

    private IReadOnlyList<LanguageSelectionItem> CreateLanguageOptions() =>
    [
        new(AppLanguage.System, _localization["LanguageSystem"]),
        new(AppLanguage.English, _localization["LanguageEnglish"]),
        new(AppLanguage.Russian, _localization["LanguageRussian"])
    ];

    private void SetDirtyPrompt(PendingDirtyActionKind kind)
    {
        _dirtyPromptKind = kind;
        _dirtyPromptErrorResult = null;
        RefreshDirtyPromptTexts();
        IsDirtyPromptOpen = true;
    }

    private void SetDirtyPromptError(SaveDocumentResult? result)
    {
        _dirtyPromptErrorResult = result;
        RefreshDirtyPromptTexts();
    }

    private void RefreshDirtyPromptTexts()
    {
        DirtyPromptTitle = _dirtyPromptKind is null
            ? string.Empty
            : _localization["DirtyPromptTitle"];

        DirtyPromptMessage = _dirtyPromptKind switch
        {
            PendingDirtyActionKind.OpenFile => _localization["DirtyPromptOpenFile"],
            PendingDirtyActionKind.CreateNewDocument => _localization["DirtyPromptCreateNewDocument"],
            PendingDirtyActionKind.CloseFile => _localization["DirtyPromptCloseFile"],
            PendingDirtyActionKind.Reload => _localization["DirtyPromptReload"],
            PendingDirtyActionKind.LeaveEditMode => _localization["DirtyPromptLeaveEditMode"],
            PendingDirtyActionKind.CloseWindow => _localization["DirtyPromptCloseWindow"],
            _ => string.Empty
        };

        DirtyPromptErrorMessage = GetSaveFailureMessage(_dirtyPromptErrorResult);
    }

    private void ClearDirtyPromptState()
    {
        _pendingDirtyAction = null;
        _pendingDirtyCancelAction = null;
        _dirtyPromptKind = null;
        _dirtyPromptErrorResult = null;
        IsDirtyPromptOpen = false;
        DirtyPromptTitle = string.Empty;
        DirtyPromptMessage = string.Empty;
        DirtyPromptErrorMessage = string.Empty;
    }

    private void SetLoadError(OpenDocumentResult result)
    {
        _loadErrorResult = result;
        RefreshLoadErrorTexts();
        State = ViewState.LoadError;
    }

    private void RefreshLoadErrorTexts()
    {
        ErrorTitle = _loadErrorResult switch
        {
            OpenDocumentResult.NotFound => _localization["ErrorFileNotFoundTitle"],
            OpenDocumentResult.AccessDenied => _localization["ErrorAccessDeniedTitle"],
            OpenDocumentResult.ReadError => _localization["ErrorReadFailureTitle"],
            OpenDocumentResult.UnsupportedType => _localization["ErrorUnsupportedTypeTitle"],
            _ => string.Empty
        };

        ErrorDetails = _loadErrorResult switch
        {
            OpenDocumentResult.NotFound notFound => notFound.Path,
            OpenDocumentResult.AccessDenied denied => denied.Path,
            OpenDocumentResult.ReadError read => string.Concat(read.Path, Environment.NewLine, Environment.NewLine, read.Message),
            OpenDocumentResult.UnsupportedType unsupported => _localization.Format(
                "ErrorSupportedExtensions",
                unsupported.Path,
                Environment.NewLine,
                string.Join(", ", SupportedDocumentTypes.Extensions)),
            _ => string.Empty
        };
    }

    private void ClearLoadError()
    {
        _loadErrorResult = null;
        ErrorTitle = string.Empty;
        ErrorDetails = string.Empty;
    }

    private static string? UpdateReleaseTagOf(UpdateStatusSnapshot status) => status switch
    {
        UpdateStatusSnapshot.UpdateAvailableState available => available.Package.ReleaseTag,
        UpdateStatusSnapshot.DownloadReadyState ready => ready.Package.ReleaseTag,
        _ => null,
    };

    private void SetUpdateStatus(UpdateStatusSnapshot status)
    {
        var wasNotificationVisible = IsUpdateNotificationVisible;
        _updateStatus = status;
        // Dismissal is per-RELEASE (see _dismissedUpdateReleaseTag), never recomputed from the
        // status here: this method is re-entered by the periodic re-check with the SAME release,
        // and blindly clearing the flag here is what resurrected a dismissed banner.
        RefreshUpdateStatusTexts();
        if (wasNotificationVisible != IsUpdateNotificationVisible)
        {
            OnPropertyChanged(nameof(IsUpdateNotificationVisible));
        }

        // The unobtrusive header notice tracks the same available/ready states
        // (but is not welcome-screen-gated); re-raise it on every status change.
        OnPropertyChanged(nameof(IsHeaderUpdateNoticeVisible));
        OnPropertyChanged(nameof(HeaderUpdateNoticeText));
    }

    private void RefreshUpdateStatusTexts()
    {
        UpdateStatusTitle = _updateStatus switch
        {
            UpdateStatusSnapshot.DefaultState => _localization["UpdateDefaultTitle"],
            UpdateStatusSnapshot.CheckingState => _localization["UpdateCheckingTitle"],
            UpdateStatusSnapshot.SourceNotConfiguredState => _localization["UpdateUnavailableTitle"],
            UpdateStatusSnapshot.UnsupportedPlatformState => _localization["UpdateUnsupportedPlatformTitle"],
            UpdateStatusSnapshot.UpToDateState => _localization["UpdateUpToDateTitle"],
            UpdateStatusSnapshot.UpdateAvailableState available => _localization.Format("UpdateAvailableTitle", available.Package.ReleaseVersion),
            UpdateStatusSnapshot.CheckFailedState => _localization["UpdateCheckFailedTitle"],
            UpdateStatusSnapshot.DownloadingState downloading => _localization.Format("UpdateDownloadTitle", downloading.Package.ReleaseVersion),
            UpdateStatusSnapshot.DownloadReadyState => _localization["UpdateReadyTitle"],
            UpdateStatusSnapshot.DownloadFailedState => _localization["UpdateDownloadFailedTitle"],
            UpdateStatusSnapshot.NativeFlowStartedState => _localization["UpdateNativeFlowStartedTitle"],
            UpdateStatusSnapshot.OpenDownloadedFailedState => _localization["UpdateOpenDownloadedFailedTitle"],
            _ => _localization["UpdateDefaultTitle"]
        };

        UpdateStatusMessage = _updateStatus switch
        {
            UpdateStatusSnapshot.DefaultState => _localization["UpdateDefaultMessage"],
            UpdateStatusSnapshot.CheckingState => _localization["UpdateCheckingMessage"],
            UpdateStatusSnapshot.SourceNotConfiguredState => _localization["UpdateUnavailableMessage"],
            UpdateStatusSnapshot.UnsupportedPlatformState unsupported => _localization.Format(
                "UpdateUnsupportedPlatformMessage",
                unsupported.PlatformName,
                unsupported.ArchitectureName),
            UpdateStatusSnapshot.UpToDateState upToDate => _localization.Format(
                "UpdateUpToDateMessage",
                upToDate.CurrentVersion,
                upToDate.LatestVersion),
            UpdateStatusSnapshot.UpdateAvailableState available => _localization.Format(
                "UpdateAvailableMessage",
                available.Package.AssetName,
                available.Package.PlatformName,
                available.Package.ArchitectureName),
            UpdateStatusSnapshot.CheckFailedState failed => failed.Details,
            UpdateStatusSnapshot.DownloadingState downloading => _localization.Format(
                "UpdateDownloadMessage",
                downloading.Package.AssetName),
            UpdateStatusSnapshot.DownloadReadyState ready => GetUpdateReadyMessage(ready.Package, ready.DownloadedFilePath),
            UpdateStatusSnapshot.DownloadFailedState failed => failed.Details,
            UpdateStatusSnapshot.NativeFlowStartedState started => GetNativeFlowStartedMessage(started.Package),
            UpdateStatusSnapshot.OpenDownloadedFailedState failed => failed.Details,
            _ => _localization["UpdateDefaultMessage"]
        };
    }

    private void UpdateDraftFileName()
    {
        if (EditorSession is null || !string.IsNullOrWhiteSpace(EditorSession.CurrentPath))
        {
            return;
        }

        EditorSession.UpdateDraftFileName(GetUntitledFileName());
        RefreshDocumentSummary();
        RefreshWindowTitle();
    }

    private string GetUntitledFileName() => _localization["UntitledFileName"];

    private string GetSaveFailureMessage(SaveDocumentResult? result)
        => result switch
        {
            SaveDocumentResult.InvalidPath invalidPath => _localization.Format("SaveInvalidPath", invalidPath.Path),
            SaveDocumentResult.AccessDenied accessDenied => _localization.Format("SaveAccessDenied", accessDenied.Path),
            SaveDocumentResult.WriteError writeError => _localization.Format("SaveWriteFailure", writeError.Message),
            null => string.Empty,
            _ => _localization["SaveGenericFailure"]
        };

    private string GetUpdateReadyMessage(AppUpdatePackage package, string downloadedFilePath)
    {
        var downloadedFileName = Path.GetFileName(downloadedFilePath);

        return package.InstallAction switch
        {
            AppUpdateInstallAction.LaunchInstaller => _localization.Format("UpdateReadyLaunchInstaller", downloadedFileName),
            AppUpdateInstallAction.OpenDiskImage => _localization.Format("UpdateReadyOpenDmg", downloadedFileName),
            AppUpdateInstallAction.RevealFile => _localization.Format("UpdateReadyRevealAppImage", downloadedFileName),
            _ => _localization.Format("UpdateReadyGeneric", downloadedFileName)
        };
    }

    private string GetNativeFlowStartedMessage(AppUpdatePackage package)
        => package.InstallAction switch
        {
            AppUpdateInstallAction.LaunchInstaller => _localization["UpdateNativeFlowStartedLaunchInstaller"],
            AppUpdateInstallAction.OpenDiskImage => _localization["UpdateNativeFlowStartedOpenDmg"],
            AppUpdateInstallAction.RevealFile => _localization["UpdateNativeFlowStartedRevealAppImage"],
            _ => _localization["UpdateOpenDownloaded"]
        };

    private string NormalizeSuggestedFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return GetUntitledFileName();
        }

        return SupportedDocumentTypes.IsSupportedPath(fileName)
            ? fileName
            : $"{fileName}.md";
    }

    private static AppLanguage NormalizeLanguage(AppLanguage language)
        => language switch
        {
            AppLanguage.English => AppLanguage.English,
            AppLanguage.Russian => AppLanguage.Russian,
            _ => AppLanguage.System
        };

    private static ThemeMode NormalizeTheme(ThemeMode theme)
        => theme switch
        {
            ThemeMode.Light => ThemeMode.Light,
            ThemeMode.Dark => ThemeMode.Dark,
            ThemeMode.ClassicWhite => ThemeMode.Light,
            _ => ThemeMode.System
        };

    private abstract record UpdateStatusSnapshot
    {
        public static readonly UpdateStatusSnapshot Default = new DefaultState();

        public sealed record DefaultState : UpdateStatusSnapshot;

        public sealed record CheckingState : UpdateStatusSnapshot;

        public sealed record SourceNotConfiguredState : UpdateStatusSnapshot;

        public sealed record UnsupportedPlatformState(string PlatformName, string ArchitectureName) : UpdateStatusSnapshot;

        public sealed record UpToDateState(string CurrentVersion, string LatestVersion) : UpdateStatusSnapshot;

        public sealed record UpdateAvailableState(AppUpdatePackage Package) : UpdateStatusSnapshot;

        public sealed record CheckFailedState(string Details) : UpdateStatusSnapshot;

        public sealed record DownloadingState(AppUpdatePackage Package) : UpdateStatusSnapshot;

        public sealed record DownloadReadyState(AppUpdatePackage Package, string DownloadedFilePath) : UpdateStatusSnapshot;

        public sealed record DownloadFailedState(string Details) : UpdateStatusSnapshot;

        public sealed record NativeFlowStartedState(AppUpdatePackage Package) : UpdateStatusSnapshot;

        public sealed record OpenDownloadedFailedState(string Details) : UpdateStatusSnapshot;
    }
}

public sealed record LanguageSelectionItem(AppLanguage Language, string Label)
{
    public override string ToString() => Label;
}
