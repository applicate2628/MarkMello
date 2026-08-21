using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using MarkMello.Domain;

namespace MarkMello.Presentation.Localization;

public sealed class LocalizationService : ObservableObject, ILocalizationService
{
    private static readonly Dictionary<string, string> English = new(StringComparer.Ordinal)
    {
        ["WelcomeTagline"] = "A quiet place to read Markdown.",
        ["WelcomeCreateMd"] = "Create MD",
        ["WelcomeRecentHeader"] = "Recent",
        ["AppMenuRecentHeader"] = "Recent",
        ["AppMenuRecentHint"] = "Reopen a document you viewed recently",
        ["RecentClearLabel"] = "Clear recent files",
        ["RecentClearHint"] = "Forget every remembered document",
        ["RecentRemoveEntryTooltip"] = "Remove from recent",
        ["WelcomeOpenFile"] = "Open file...",
        ["WelcomeDropHint"] = "or drop a .md file anywhere",
        ["TitleBarMinimize"] = "Minimize",
        ["TitleBarMaximize"] = "Maximize",
        ["TitleBarRestore"] = "Restore",
        ["TitleBarClose"] = "Close",
        ["AppMenuTooltip"] = "App menu",
        ["ThemeSwitchToDark"] = "Switch to dark theme",
        ["ThemeSwitchToLight"] = "Switch to original theme",
        ["EditToggleTooltip"] = "Toggle edit mode (Ctrl+E)",
        ["SaveTooltip"] = "Save (Ctrl+S)",
        ["SaveAsTooltip"] = "Save as (Ctrl+Shift+S)",
        ["ReadingSettingsTooltip"] = "Reading preferences (Ctrl+,)",
        ["OverlayCloseMenu"] = "Close menu",
        ["OverlayBackToMenu"] = "Back to menu",
        ["OverlayCloseExport"] = "Close export",
        ["OverlayCloseRecent"] = "Close recent",
        ["OverlayCloseSettings"] = "Close settings",
        ["OverlayBackToSettings"] = "Back to settings",
        ["OverlayCloseAbout"] = "Close about",
        ["OverlayCloseUpdates"] = "Close updates",
        ["AppMenuHeader"] = "MENU",
        ["AppMenuOpenFileLabel"] = "Open file",
        ["AppMenuOpenFileHint"] = "Pick a Markdown document",
        ["AppMenuCloseFileLabel"] = "Close file",
        ["AppMenuCloseFileHint"] = "Return to the welcome screen",
        ["AppMenuExportLabel"] = "Export",
        ["AppMenuExportHint"] = "Save the current document as PDF or HTML",
        ["AppMenuPrintLabel"] = "Print",
        ["AppMenuPrintHint"] = "Open the system print dialog",
        ["AppMenuSettingsLabel"] = "Settings",
        ["AppMenuSettingsHint"] = "Language and app preferences",
        ["AppMenuTocLabel"] = "Table of contents",
        ["AppMenuTocHint"] = "Show or hide the document outline",
        ["AppExportHeader"] = "EXPORT",
        ["AppRecentHeader"] = "RECENT",
        ["ExportCancelLabel"] = "Cancel export",
        ["ExportCancelHint"] = "Stop waiting for the current export",
        ["ExportPdfLabel"] = "PDF",
        ["ExportPdfHint"] = "Save a fully rendered PDF document",
        ["ExportHtmlLabel"] = "HTML",
        ["ExportHtmlHint"] = "Save a self-contained HTML document",
        ["ExportPdfDialogTitle"] = "Export PDF",
        ["ExportHtmlDialogTitle"] = "Export HTML",
        ["PdfDocuments"] = "PDF documents",
        ["HtmlDocuments"] = "HTML documents",
        ["ExportFailedTitle"] = "Export failed",
        ["ExportFailureDetailsFormat"] = "Export status: {0}. {1}",
        ["ExportFailureDismiss"] = "Dismiss",
        // Per-status guidance: what the user can DO. Each line may only assert a
        // cause the code actually knows. PrintReturnedFalse in particular is a
        // GENERIC failure signal from CoreWebView2.PrintToPdfAsync — the API does
        // not distinguish "another job running" from "destination not writable" —
        // so its copy offers both as things to check and diagnoses neither.
        ["ExportFailureGuidancePrintReturnedFalse"] =
            "The PDF could not be saved. Check whether that file is already open in another program — close it or save under a different name. An earlier export or print job may also still be finishing.",
        ["ExportFailureGuidanceWriteFailed"] =
            "The file could not be written. It may be open in another program, write-protected, or the disk may be out of space. The exact reason is in the details below.",
        ["ExportFailureGuidanceRenderIncomplete"] =
            "The document had not finished rendering, so the export would have been incomplete. Wait until the document is fully displayed, then export again.",
        ["ExportFailureGuidanceCaptureFailed"] =
            "The document could not be prepared for export. This is an internal failure — please report the code below.",
        ["ExportFailureGuidanceProcessCrashed"] =
            "The document renderer stopped unexpectedly. Reopen the document, then try the export again.",
        ["ExportFailureGuidanceNoDocument"] = "There is no open document to export.",
        ["ExportFailureGuidanceFaulted"] =
            "The export stopped with an unexpected error. Please report the code below.",
        ["ExportFailureGuidanceDeferred"] = "This export format is not available yet.",
        ["ExportFailureGuidanceCancelled"] = "The export was cancelled, so nothing was saved.",
        ["ExportFailureGuidanceDefault"] =
            "The export did not complete. Please report the code below.",
        ["ExportFailureDiagnosticLabel"] = "Details for a bug report",
        ["TocPanelHeader"] = "Contents",
        ["TocPanelEmpty"] = "No headings in this document.",
        ["FindBarTooltip"] = "Find in document (Ctrl+F)",
        ["MetaCurrent"] = "Current",
        ["MetaOpen"] = "Open",
        ["MetaReset"] = "Reset",
        ["MetaToggle"] = "Toggle",
        ["AppSettingsHeader"] = "SETTINGS",
        ["LanguageLabel"] = "Language",
        ["LanguageHint"] = "Shell and dialogs",
        ["LanguageSystem"] = "System",
        ["LanguageEnglish"] = "English",
        ["LanguageRussian"] = "Russian",
        ["AlwaysOnTopLabel"] = "Always on top",
        ["AlwaysOnTopHint"] = "Pin this window",
        ["AlwaysOnTopOn"] = "On",
        ["AlwaysOnTopOff"] = "Off",
        ["ResetSettingsLabel"] = "Reset settings",
        ["ResetSettingsHint"] = "Restore defaults",
        ["UpdatesHeader"] = "UPDATES",
        ["UpdatesLabel"] = "Updates",
        ["UpdatesHint"] = "GitHub release checks",
        ["UpdateNotificationDismiss"] = "Dismiss update notification",
        ["AboutLabel"] = "About",
        ["AboutHint"] = "Version and product info",
        ["AboutHeader"] = "ABOUT",
        ["AboutVersionLabel"] = "Version",
        ["AboutVersionHint"] = "Current product build",
        ["AboutLicenseLabel"] = "License",
        ["AboutLicenseHint"] = "Project license",
        ["AboutForkLabel"] = "Fork",
        ["AboutRepositoryLabel"] = "Repository",
        ["AboutNoticeLabel"] = "Notices",
        ["AboutNoticeHint"] = "Copyright and attribution details are kept in NOTICE.md.",
        ["AboutCreditsLabel"] = "Credits",
        ["AboutCreatedByPrefix"] = "Created by ",
        ["AboutCreditsPeriod"] = ".",
        ["ReadingHeader"] = "READING",
        ["ReadingPaletteLabel"] = "Palette",
        ["ReadingPaletteHint"] = "Light mode",
        ["ReadingPaletteOriginal"] = "Orig",
        ["ReadingPaletteWhite"] = "White",
        ["ReadingFontLabel"] = "Font",
        ["ReadingFontHint"] = "Document typeface",
        ["ReadingFontSerif"] = "Serif",
        ["ReadingFontSans"] = "Sans",
        ["ReadingFontMono"] = "Mono",
        ["ReadingSizeLabel"] = "Size",
        ["ReadingSizeHint"] = "Base font size",
        ["ReadingLineHeightLabel"] = "Line height",
        ["ReadingLineHeightHint"] = "Reading comfort",
        ["ReadingWidthLabel"] = "Width",
        ["ReadingWidthHint"] = "Measure of a line",
        ["ReadingWidthNarrow"] = "Narrow",
        ["ReadingWidthMedium"] = "Medium",
        ["ReadingWidthWide"] = "Wide",
        ["ReadingWidthConstrainedHint"] = "This window is too narrow — showing {0}px. Your setting is kept and returns when there is room.",
        ["ReadingResizerLabel"] = "Resizer",
        ["ReadingResizerHint"] = "Width handle",
        ["ReadingResizerAlways"] = "Always",
        ["ReadingResizerOnHover"] = "On hover",
        ["ReadingMinimapLabel"] = "Minimap",
        ["ReadingMinimapHint"] = "Document overview",
        ["ReadingMinimapAuto"] = "Auto",
        ["ReadingMinimapOn"] = "On",
        ["ReadingMinimapOff"] = "Off",
        ["ReadingModeSmoothLabel"] = "Smooth",
        ["ReadingModeSmoothHint"] = "Mode switch",
        ["ReadingModeSmoothOn"] = "On",
        ["ReadingModeSmoothOff"] = "Off",
        ["ReadingModeSmoothDurationLabel"] = "Duration",
        ["ReadingModeSmoothDurationHint"] = "Milliseconds",
        ["ReadingRendererLabel"] = "Renderer",
        ["ReadingRendererHint"] = "Markdown surface",
        ["ReadingRendererNative"] = "Native",
        ["ReadingRendererWebView"] = "WebView",
        ["StatusWordCount"] = "Words: {0:N0}",
        ["StatusReadTime"] = "Read time: {0} min",
        ["StatusOpen"] = "open",
        ["StatusPrefs"] = "prefs",
        ["DragDropHint"] = "Drop your Markdown file to open",
        ["DirtyPromptCancel"] = "Cancel",
        ["DirtyPromptDiscard"] = "Discard",
        ["DirtyPromptSave"] = "Save",
        ["LoadErrorOpenAnotherFile"] = "Open another file",
        ["LoadErrorTryAgain"] = "Try again",
        ["LoadErrorPress"] = "Press ",
        ["LoadErrorToDismiss"] = " to dismiss",
        ["MmRendererFailureRetry"] = "Retry",
        ["MmRendererFailureCopyDiagnostics"] = "Copy diagnostics",
        ["MmRendererFailureTitle"] = "Could not display the document",
        ["MmRendererFailureTitleRuntime"] = "WebView2 Runtime is unavailable",
        ["MmRendererFailureTitleStaleNavigation"] = "Loading canceled",
        ["MmRendererFailureDetailRuntime"] = "Microsoft Edge WebView2 Runtime is required to display the document. Install it and restart the application.",
        ["MmRendererFailureDetailStaleNavigation"] = "Opening the document was interrupted by a newer navigation.",
        ["MmRendererFailureDetailRender"] = "An error occurred while preparing the preview. Try again or copy the diagnostics for a report.",
        ["EditorBoldTooltip"] = "Bold",
        ["EditorItalicTooltip"] = "Italic",
        ["EditorCodeTooltip"] = "Code",
        ["EditorLinkTooltip"] = "Link",
        ["EditorListTooltip"] = "List",
        ["EditorQuoteTooltip"] = "Quote",
        ["EditorSourceLabel"] = "SOURCE",
        ["ModeReading"] = "Reading",
        ["ModeEdit"] = "Edit",
        ["ModeReadShortcut"] = "read",
        ["ModeEditShortcut"] = "edit",
        ["UpdateCheckNow"] = "Check now",
        ["UpdateChecking"] = "Checking...",
        ["UpdateDownload"] = "Download update",
        ["UpdateDownloading"] = "Downloading...",
        ["UpdateOpenDownloaded"] = "Open update",
        ["UpdateLaunchInstaller"] = "Launch installer",
        ["UpdateOpenDmg"] = "Open DMG",
        ["UpdateRevealAppImage"] = "Reveal AppImage",
        ["UpdateBadgeManual"] = "Manual",
        ["UpdateBadgeAvailable"] = "Available",
        ["UpdateBadgeReady"] = "Ready",
        ["UpdateBadgeChecking"] = "Checking",
        ["UpdateBadgeDownloading"] = "Downloading",
        ["UpdateDefaultTitle"] = "Updates",
        ["UpdateDefaultMessage"] = "MarkMello checks GitHub Releases quietly after startup.",
        ["UpdateCheckingTitle"] = "Checking GitHub Releases",
        ["UpdateCheckingMessage"] = "Looking for a newer packaged build for this device.",
        ["UpdateUnavailableTitle"] = "Updates unavailable",
        ["UpdateUnavailableMessage"] = "This build has no GitHub Releases source configured yet.",
        ["UpdateUnsupportedPlatformTitle"] = "No packaged update for this runtime",
        ["UpdateUnsupportedPlatformMessage"] = "{0} {1} is not in the current release matrix.",
        ["UpdateUpToDateTitle"] = "You're up to date",
        ["UpdateUpToDateMessage"] = "Current build {0} already matches the latest published release ({1}).",
        ["UpdateAvailableTitle"] = "Update {0} available",
        ["HeaderUpdateAvailable"] = "Update available!",
        ["TabCloseToLeft"] = "Close to the Left",
        ["TabCloseToRight"] = "Close to the Right",
        ["TabClose"] = "Close",
        ["TabCloseOthers"] = "Close Others",
        ["TabCloseAll"] = "Close All",
        ["TabCopyPath"] = "Copy Path",
        ["TabRevealInExplorer"] = "Reveal in File Explorer",
        ["TabScrollLeft"] = "Scroll tabs left",
        ["TabScrollRight"] = "Scroll tabs right",
        ["TabListAll"] = "All open tabs",
        ["TocToggleHide"] = "Hide table of contents (Ctrl+T)",
        ["TocToggleShow"] = "Show table of contents (Ctrl+T)",
        ["EditorPreviewLabel"] = "PREVIEW",
        ["EditorScrollSyncTooltip"] = "Editor ↔ preview scroll sync",
        ["SplashPreparingDocument"] = "Preparing document...",
        ["SplashPreparingNamedDocument"] = "Preparing {0}...",
        ["TabLoadFailed"] = "Could not load \"{0}\" — keeping your current document.",
        ["HeaderUpdateNoticeTooltip"] = "Open updates",
        ["UpdateAvailableMessage"] = "{0} is ready for {1} {2}.",
        ["UpdateCheckFailedTitle"] = "Couldn't check for updates",
        ["UpdateDownloadTitle"] = "Downloading {0}",
        ["UpdateDownloadMessage"] = "Saving {0} from GitHub Releases.",
        ["UpdateReadyTitle"] = "Update ready",
        ["UpdateReadyLaunchInstaller"] = "{0} downloaded. Launch the installer to continue the native Windows upgrade flow.",
        ["UpdateReadyOpenDmg"] = "{0} downloaded. Open the DMG to continue with the native macOS install flow.",
        ["UpdateReadyRevealAppImage"] = "{0} downloaded. Reveal the AppImage, then replace your previous binary when you're ready.",
        ["UpdateReadyGeneric"] = "{0} downloaded.",
        ["UpdateDownloadFailedTitle"] = "Download failed",
        ["UpdateNativeFlowStartedTitle"] = "Native update flow started",
        ["UpdateNativeFlowStartedLaunchInstaller"] = "Installer launched. Follow the native upgrade flow.",
        ["UpdateNativeFlowStartedOpenDmg"] = "DMG opened. Continue with the native macOS install flow.",
        ["UpdateNativeFlowStartedRevealAppImage"] = "The AppImage was revealed in your file manager.",
        ["UpdateOpenDownloadedFailedTitle"] = "Couldn't open the downloaded update",
        // Report-only document-health banner. Deliberately count-free: the remedy is
        // one find-and-replace across the document, so a number would change nothing
        // the reader does, and a number is what forces per-language plural agreement.
        // The literal delimiters are the useful token — they must survive translation
        // untranslated. "broken", "fix", "repair" and "defect" appear in no
        // user-visible string on this surface: the check finds a format mismatch, not
        // a proven defect.
        ["DocumentHealthBannerNotice"] =
            @"This document uses \[ … \] for display formulas instead of $$ … $$.",
        ["DocumentHealthBannerTooltip"] =
            @"MarkMello renders display math written as $$ … $$. Formulas written with \[ … \] appear as plain text instead. Replacing the delimiters in the source will render them.",
        ["DocumentHealthDismiss"] = "Dismiss",
        // Delimiter review sheet. Same vocabulary as the banner above and the same
        // count-free rule: the noun is "display formula", never "defect"; the verb is
        // "replace", taken from the banner tooltip's own final clause; and the literal
        // delimiters survive translation untranslated. EXACTLY ONE string here takes a
        // count -- the elided-body line -- which is why it is the only one carrying the
        // three Russian forms below. Every other number reaches the reader as a numeral
        // OUTSIDE a sentence, e.g. "Replace (12)", where neither language asks for
        // grammatical agreement.
        ["DocumentHealthReview"] = "Review changes…",
        ["DocumentHealthReviewTitle"] = @"Display formulas written \[ … \]",
        ["DocumentHealthReviewLede"] =
            "Replacing the delimiters lets MarkMello render them. The formula itself is not changed.",
        ["DocumentHealthReviewRowLine"] = "Line",
        ["DocumentHealthReviewRowAction"] =
            "Replace the delimiters around this formula. The formula itself is not changed.",
        ["DocumentHealthReviewUnchanged"] = "unchanged",
        ["DocumentHealthReviewMoreLinesOne"] = "+ {0} more line, unchanged",
        ["DocumentHealthReviewMoreLinesFew"] = "+ {0} more lines, unchanged",
        ["DocumentHealthReviewMoreLinesMany"] = "+ {0} more lines, unchanged",
        ["DocumentHealthReviewResidue"] = "The formulas you unchecked will be left as they are.",
        ["DocumentHealthReviewApply"] = "Replace",
        ["DocumentHealthReviewApplyNoneSelected"] = "Replace — no formulas selected.",
        ["DocumentHealthReviewCancel"] = "Cancel",
        ["DocumentHealthReviewClose"] = "Close",
        ["DocumentHealthReviewStale"] =
            "This document changed while these formulas were open for review. Nothing was changed.",
        ["DocumentHealthReviewRecheck"] = "Re-check",
        ["DocumentHealthReviewEmpty"] = "No formulas need changing.",
        ["DocumentHealthReviewNoSaveEdit"] = "Nothing is saved to disk. Ctrl+Z undoes this.",
        ["DocumentHealthReviewNoSaveReading"] =
            "Nothing is saved to disk. Close the document and choose Discard to undo it.",
        ["ErrorFileNotFoundTitle"] = "Couldn't find that file",
        ["ErrorAccessDeniedTitle"] = "Access denied",
        ["ErrorReadFailureTitle"] = "Couldn't read the file",
        ["ErrorUnsupportedTypeTitle"] = "Unsupported file type",
        ["ErrorSupportedExtensions"] = "{0}{1}{1}Supported extensions: {2}",
        ["DirtyPromptTitle"] = "Unsaved changes",
        ["DirtyPromptOpenFile"] = "Save your changes before opening another document?",
        ["DirtyPromptCreateNewDocument"] = "Save your changes before creating a new document?",
        ["DirtyPromptCloseFile"] = "Save your changes before closing the current document?",
        ["DirtyPromptReload"] = "Save your changes before reloading the current document?",
        ["DirtyPromptLeaveEditMode"] = "Save your changes before returning to reading mode?",
        ["DirtyPromptCloseWindow"] = "Save your changes before closing MarkMello?",
        ["DirtyPromptContinue"] = "Save your changes before continuing?",
        ["SaveInvalidPath"] = "Couldn't save to this path: {0}",
        ["SaveAccessDenied"] = "Access denied: {0}",
        ["SaveWriteFailure"] = "Couldn't save the document: {0}",
        ["SaveGenericFailure"] = "Couldn't save the document.",
        ["OpenDialogTitle"] = "Open Markdown file",
        ["SaveDialogTitle"] = "Save Markdown file",
        ["MarkdownDocuments"] = "Markdown documents",
        ["UntitledFileName"] = "Untitled.md"
    };

    private static readonly Dictionary<string, string> Russian = new(StringComparer.Ordinal)
    {
        ["WelcomeTagline"] = "Тихое место для чтения Markdown.",
        ["WelcomeCreateMd"] = "Создать MD",
        ["WelcomeRecentHeader"] = "Недавние",
        ["AppMenuRecentHeader"] = "Недавние",
        ["AppMenuRecentHint"] = "Открыть недавно просмотренный документ",
        ["RecentClearLabel"] = "Очистить недавние",
        ["RecentClearHint"] = "Забыть все запомненные документы",
        ["RecentRemoveEntryTooltip"] = "Убрать из недавних",
        ["WelcomeOpenFile"] = "Открыть файл...",
        ["WelcomeDropHint"] = "или перетащите сюда .md файл",
        ["TitleBarMinimize"] = "Свернуть",
        ["TitleBarMaximize"] = "Развернуть",
        ["TitleBarRestore"] = "Восстановить",
        ["TitleBarClose"] = "Закрыть",
        ["AppMenuTooltip"] = "Меню приложения",
        ["ThemeSwitchToDark"] = "Переключить на тёмную тему",
        ["ThemeSwitchToLight"] = "Переключить на Original",
        ["EditToggleTooltip"] = "Переключить режим редактирования (Ctrl+E)",
        ["SaveTooltip"] = "Сохранить (Ctrl+S)",
        ["SaveAsTooltip"] = "Сохранить как (Ctrl+Shift+S)",
        ["ReadingSettingsTooltip"] = "Параметры чтения (Ctrl+,)",
        ["OverlayCloseMenu"] = "Закрыть меню",
        ["OverlayBackToMenu"] = "Назад в меню",
        ["OverlayCloseExport"] = "Закрыть экспорт",
        ["OverlayCloseRecent"] = "Закрыть недавние",
        ["OverlayCloseSettings"] = "Закрыть настройки",
        ["OverlayBackToSettings"] = "Назад к настройкам",
        ["OverlayCloseAbout"] = "Закрыть раздел «О приложении»",
        ["OverlayCloseUpdates"] = "Закрыть обновления",
        ["AppMenuHeader"] = "МЕНЮ",
        ["AppMenuOpenFileLabel"] = "Открыть файл",
        ["AppMenuOpenFileHint"] = "Выбрать Markdown-документ",
        ["AppMenuCloseFileLabel"] = "Закрыть файл",
        ["AppMenuCloseFileHint"] = "Вернуться на экран приветствия",
        ["AppMenuExportLabel"] = "Экспорт",
        ["AppMenuExportHint"] = "Сохранить текущий документ как PDF или HTML",
        ["AppMenuPrintLabel"] = "Печать",
        ["AppMenuPrintHint"] = "Открыть системный диалог печати",
        ["AppMenuSettingsLabel"] = "Настройки",
        ["AppMenuSettingsHint"] = "Язык и параметры приложения",
        ["AppMenuTocLabel"] = "Оглавление",
        ["AppMenuTocHint"] = "Показать или скрыть оглавление документа",
        ["AppExportHeader"] = "ЭКСПОРТ",
        ["AppRecentHeader"] = "НЕДАВНИЕ",
        ["ExportCancelLabel"] = "Отменить экспорт",
        ["ExportCancelHint"] = "Прекратить ожидание текущего экспорта",
        ["ExportPdfLabel"] = "PDF",
        ["ExportPdfHint"] = "Сохранить полностью отрисованный PDF-документ",
        ["ExportHtmlLabel"] = "HTML",
        ["ExportHtmlHint"] = "Сохранить автономный HTML-документ",
        ["ExportPdfDialogTitle"] = "Экспорт PDF",
        ["ExportHtmlDialogTitle"] = "Экспорт HTML",
        ["PdfDocuments"] = "PDF-документы",
        ["HtmlDocuments"] = "HTML-документы",
        ["ExportFailedTitle"] = "Ошибка экспорта",
        ["ExportFailureDetailsFormat"] = "Статус экспорта: {0}. {1}",
        ["ExportFailureDismiss"] = "Скрыть",
        ["ExportFailureGuidancePrintReturnedFalse"] =
            "Не удалось сохранить PDF. Проверьте, не открыт ли этот файл в другой программе — закройте его или сохраните под другим именем. Возможно также, что предыдущий экспорт или печать ещё не завершились.",
        ["ExportFailureGuidanceWriteFailed"] =
            "Не удалось записать файл. Возможно, он открыт в другой программе, защищён от записи или на диске нет свободного места. Точная причина — в подробностях ниже.",
        ["ExportFailureGuidanceRenderIncomplete"] =
            "Документ не успел полностью отрисоваться, поэтому экспорт получился бы неполным. Дождитесь полной отрисовки документа и повторите экспорт.",
        ["ExportFailureGuidanceCaptureFailed"] =
            "Не удалось подготовить документ к экспорту. Это внутренняя ошибка — пожалуйста, сообщите код, указанный ниже.",
        ["ExportFailureGuidanceProcessCrashed"] =
            "Обработчик документа аварийно завершился. Переоткройте документ и повторите экспорт.",
        ["ExportFailureGuidanceNoDocument"] = "Нет открытого документа для экспорта.",
        ["ExportFailureGuidanceFaulted"] =
            "Экспорт прервался из-за непредвиденной ошибки. Пожалуйста, сообщите код, указанный ниже.",
        ["ExportFailureGuidanceDeferred"] = "Этот формат экспорта пока недоступен.",
        ["ExportFailureGuidanceCancelled"] = "Экспорт отменён, файл не сохранён.",
        ["ExportFailureGuidanceDefault"] =
            "Экспорт не завершился. Пожалуйста, сообщите код, указанный ниже.",
        ["ExportFailureDiagnosticLabel"] = "Данные для сообщения об ошибке",
        ["TocPanelHeader"] = "Оглавление",
        ["TocPanelEmpty"] = "В документе нет заголовков.",
        ["FindBarTooltip"] = "Поиск по документу (Ctrl+F)",
        ["MetaCurrent"] = "Текущий",
        ["MetaOpen"] = "Открыть",
        ["MetaReset"] = "Сброс",
        ["MetaToggle"] = "Вкл/Выкл",
        ["AppSettingsHeader"] = "НАСТРОЙКИ",
        ["LanguageLabel"] = "Язык",
        ["LanguageHint"] = "Оболочка и диалоги",
        ["LanguageSystem"] = "Системный",
        ["LanguageEnglish"] = "Английский",
        ["LanguageRussian"] = "Русский",
        ["AlwaysOnTopLabel"] = "Поверх окон",
        ["AlwaysOnTopHint"] = "Закрепить окно сверху",
        ["AlwaysOnTopOn"] = "Вкл",
        ["AlwaysOnTopOff"] = "Выкл",
        ["ResetSettingsLabel"] = "Сбросить настройки",
        ["ResetSettingsHint"] = "Вернуть значения по умолчанию",
        ["UpdatesHeader"] = "ОБНОВЛЕНИЯ",
        ["UpdatesLabel"] = "Обновления",
        ["UpdatesHint"] = "Проверка GitHub Releases",
        ["UpdateNotificationDismiss"] = "Закрыть уведомление об обновлении",
        ["AboutLabel"] = "О приложении",
        ["AboutHint"] = "Версия и сведения о продукте",
        ["AboutHeader"] = "О ПРИЛОЖЕНИИ",
        ["AboutVersionLabel"] = "Версия",
        ["AboutVersionHint"] = "Текущая сборка продукта",
        ["AboutLicenseLabel"] = "Лицензия",
        ["AboutLicenseHint"] = "Лицензия проекта",
        ["AboutForkLabel"] = "Форк",
        ["AboutRepositoryLabel"] = "Репозиторий",
        ["AboutNoticeLabel"] = "Уведомления",
        ["AboutNoticeHint"] = "Сведения об авторских правах и атрибуции находятся в NOTICE.md.",
        ["AboutCreditsLabel"] = "Авторы",
        ["AboutCreatedByPrefix"] = "Создано ",
        ["AboutCreditsPeriod"] = ".",
        ["ReadingHeader"] = "ЧТЕНИЕ",
        ["ReadingPaletteLabel"] = "Палитра",
        ["ReadingPaletteHint"] = "Светлая тема",
        ["ReadingPaletteOriginal"] = "Orig",
        ["ReadingPaletteWhite"] = "White",
        ["ReadingFontLabel"] = "Шрифт",
        ["ReadingFontHint"] = "Гарнитура документа",
        ["ReadingFontSerif"] = "Сериф",
        ["ReadingFontSans"] = "Гротеск",
        ["ReadingFontMono"] = "Моно",
        ["ReadingSizeLabel"] = "Размер",
        ["ReadingSizeHint"] = "Базовый размер шрифта",
        ["ReadingLineHeightLabel"] = "Высота строки",
        ["ReadingLineHeightHint"] = "Комфорт чтения",
        ["ReadingWidthLabel"] = "Ширина",
        ["ReadingWidthHint"] = "Длина строки",
        ["ReadingWidthNarrow"] = "Узкая",
        ["ReadingWidthMedium"] = "Средняя",
        ["ReadingWidthWide"] = "Широкая",
        ["ReadingWidthConstrainedHint"] = "Окно слишком узкое — показано {0}px. Настройка сохранена и вернётся, когда появится место.",
        ["ReadingResizerLabel"] = "Ресайзер",
        ["ReadingResizerHint"] = "Ручка ширины",
        ["ReadingResizerAlways"] = "Всегда",
        ["ReadingResizerOnHover"] = "При наведении",
        ["ReadingMinimapLabel"] = "Миникарта",
        ["ReadingMinimapHint"] = "Обзор документа",
        ["ReadingMinimapAuto"] = "Авто",
        ["ReadingMinimapOn"] = "Вкл",
        ["ReadingMinimapOff"] = "Выкл",
        ["ReadingModeSmoothLabel"] = "Плавность",
        ["ReadingModeSmoothHint"] = "Смена режима",
        ["ReadingModeSmoothOn"] = "Вкл",
        ["ReadingModeSmoothOff"] = "Выкл",
        ["ReadingModeSmoothDurationLabel"] = "Длительность",
        ["ReadingModeSmoothDurationHint"] = "Миллисекунды",
        ["ReadingRendererLabel"] = "Рендерер",
        ["ReadingRendererHint"] = "Поверхность Markdown",
        ["ReadingRendererNative"] = "Native",
        ["ReadingRendererWebView"] = "WebView",
        ["StatusWordCount"] = "Слов: {0:N0}",
        ["StatusReadTime"] = "Чтение: {0} мин",
        ["StatusOpen"] = "открыть",
        ["StatusPrefs"] = "настройки",
        ["DragDropHint"] = "Перетащите Markdown-файл, чтобы открыть его",
        ["DirtyPromptCancel"] = "Отмена",
        ["DirtyPromptDiscard"] = "Не сохранять",
        ["DirtyPromptSave"] = "Сохранить",
        ["LoadErrorOpenAnotherFile"] = "Открыть другой файл",
        ["LoadErrorTryAgain"] = "Повторить",
        ["LoadErrorPress"] = "Нажмите ",
        ["LoadErrorToDismiss"] = " чтобы закрыть",
        ["MmRendererFailureRetry"] = "Повторить",
        ["MmRendererFailureCopyDiagnostics"] = "Скопировать диагностику",
        ["MmRendererFailureTitle"] = "Не удалось отобразить документ",
        ["MmRendererFailureTitleRuntime"] = "Среда WebView2 недоступна",
        ["MmRendererFailureTitleStaleNavigation"] = "Загрузка отменена",
        ["MmRendererFailureDetailRuntime"] = "Для отображения документа требуется Microsoft Edge WebView2 Runtime. Установите его и перезапустите приложение.",
        ["MmRendererFailureDetailStaleNavigation"] = "Открытие документа было прервано более новой навигацией.",
        ["MmRendererFailureDetailRender"] = "Произошла ошибка при подготовке предпросмотра. Попробуйте повторить или скопируйте диагностику для отчёта.",
        ["EditorBoldTooltip"] = "Жирный",
        ["EditorItalicTooltip"] = "Курсив",
        ["EditorCodeTooltip"] = "Код",
        ["EditorLinkTooltip"] = "Ссылка",
        ["EditorListTooltip"] = "Список",
        ["EditorQuoteTooltip"] = "Цитата",
        ["EditorSourceLabel"] = "ИСХОДНИК",
        ["ModeReading"] = "Чтение",
        ["ModeEdit"] = "Редактирование",
        ["ModeReadShortcut"] = "читать",
        ["ModeEditShortcut"] = "править",
        ["UpdateCheckNow"] = "Проверить",
        ["UpdateChecking"] = "Проверка...",
        ["UpdateDownload"] = "Скачать обновление",
        ["UpdateDownloading"] = "Загрузка...",
        ["UpdateOpenDownloaded"] = "Открыть обновление",
        ["UpdateLaunchInstaller"] = "Запустить установщик",
        ["UpdateOpenDmg"] = "Открыть DMG",
        ["UpdateRevealAppImage"] = "Показать AppImage",
        ["UpdateBadgeManual"] = "Вручную",
        ["UpdateBadgeAvailable"] = "Доступно",
        ["UpdateBadgeReady"] = "Готово",
        ["UpdateBadgeChecking"] = "Проверка",
        ["UpdateBadgeDownloading"] = "Загрузка",
        ["UpdateDefaultTitle"] = "Обновления",
        ["UpdateDefaultMessage"] = "MarkMello тихо проверяет GitHub Releases после запуска.",
        ["UpdateCheckingTitle"] = "Проверка GitHub Releases",
        ["UpdateCheckingMessage"] = "Ищем более новую сборку для этого устройства.",
        ["UpdateUnavailableTitle"] = "Обновления недоступны",
        ["UpdateUnavailableMessage"] = "Для этой сборки пока не настроен источник GitHub Releases.",
        ["UpdateUnsupportedPlatformTitle"] = "Для этой среды нет пакетного обновления",
        ["UpdateUnsupportedPlatformMessage"] = "{0} {1} отсутствует в текущей матрице релизов.",
        ["UpdateUpToDateTitle"] = "У вас актуальная версия",
        ["UpdateUpToDateMessage"] = "Текущая сборка {0} уже совпадает с последним опубликованным релизом ({1}).",
        ["UpdateAvailableTitle"] = "Доступно обновление {0}",
        ["HeaderUpdateAvailable"] = "Доступно обновление!",
        ["TabCloseToLeft"] = "Закрыть слева",
        ["TabCloseToRight"] = "Закрыть справа",
        ["TabClose"] = "Закрыть",
        ["TabCloseOthers"] = "Закрыть остальные",
        ["TabCloseAll"] = "Закрыть все",
        ["TabCopyPath"] = "Копировать путь",
        ["TabRevealInExplorer"] = "Показать в проводнике",
        ["TabScrollLeft"] = "Прокрутить вкладки влево",
        ["TabScrollRight"] = "Прокрутить вкладки вправо",
        ["TabListAll"] = "Все открытые вкладки",
        ["TocToggleHide"] = "Скрыть оглавление (Ctrl+T)",
        ["TocToggleShow"] = "Показать оглавление (Ctrl+T)",
        ["EditorPreviewLabel"] = "ПРЕДПРОСМОТР",
        ["EditorScrollSyncTooltip"] = "Синхронизация прокрутки редактора и предпросмотра",
        ["SplashPreparingDocument"] = "Подготовка документа...",
        ["SplashPreparingNamedDocument"] = "Подготовка «{0}»...",
        ["TabLoadFailed"] = "Не удалось загрузить \"{0}\" — текущий документ сохранён.",
        ["HeaderUpdateNoticeTooltip"] = "Открыть обновления",
        ["UpdateAvailableMessage"] = "{0} готов для {1} {2}.",
        ["UpdateCheckFailedTitle"] = "Не удалось проверить обновления",
        ["UpdateDownloadTitle"] = "Загрузка {0}",
        ["UpdateDownloadMessage"] = "Сохраняем {0} из GitHub Releases.",
        ["UpdateReadyTitle"] = "Обновление готово",
        ["UpdateReadyLaunchInstaller"] = "{0} загружен. Запустите установщик, чтобы продолжить нативное обновление Windows.",
        ["UpdateReadyOpenDmg"] = "{0} загружен. Откройте DMG, чтобы продолжить нативную установку на macOS.",
        ["UpdateReadyRevealAppImage"] = "{0} загружен. Покажите AppImage и замените предыдущий бинарник, когда будете готовы.",
        ["UpdateReadyGeneric"] = "{0} загружен.",
        ["UpdateDownloadFailedTitle"] = "Ошибка загрузки",
        ["UpdateNativeFlowStartedTitle"] = "Запущен нативный сценарий обновления",
        ["UpdateNativeFlowStartedLaunchInstaller"] = "Установщик запущен. Продолжайте обновление через нативный сценарий.",
        ["UpdateNativeFlowStartedOpenDmg"] = "DMG открыт. Продолжайте установку через нативный сценарий macOS.",
        ["UpdateNativeFlowStartedRevealAppImage"] = "AppImage показан в файловом менеджере.",
        ["UpdateOpenDownloadedFailedTitle"] = "Не удалось открыть загруженное обновление",
        // Count-free by design (see the English entries): without a numeral there is
        // no plural-agreement problem to solve, so Russian needs one string here
        // rather than the три формы («1 формула» / «2 формулы» / «5 формул») a
        // "{0}"-substitution string cannot express.
        ["DocumentHealthBannerNotice"] =
            @"В этом документе формулы записаны как \[ … \], а не $$ … $$.",
        ["DocumentHealthBannerTooltip"] =
            @"MarkMello отображает формулы, записанные как $$ … $$. Формулы с \[ … \] показываются обычным текстом. Замените разделители в исходном файле — и они отобразятся.",
        ["DocumentHealthDismiss"] = "Скрыть",
        // Follows the English entries' rule. The one counted string is the elided-body
        // line, and it carries the three forms «1 строка» / «2 строки» / «5 строк» that a
        // single "{0}"-substitution string cannot express; LocalizedPluralForm picks
        // between them. The Discard label below quotes the shipped DirtyPromptDiscard
        // button word for word, because naming a control the reader cannot find is worse
        // than naming none.
        ["DocumentHealthReview"] = "Посмотреть замены…",
        ["DocumentHealthReviewTitle"] = @"Формулы, записанные как \[ … \]",
        ["DocumentHealthReviewLede"] =
            "Замена разделителей позволит MarkMello их отобразить. Сама формула не меняется.",
        ["DocumentHealthReviewRowLine"] = "Строка",
        ["DocumentHealthReviewRowAction"] =
            "Заменить разделители вокруг этой формулы. Сама формула не меняется.",
        ["DocumentHealthReviewUnchanged"] = "без изменений",
        ["DocumentHealthReviewMoreLinesOne"] = "+ ещё {0} строка, без изменений",
        ["DocumentHealthReviewMoreLinesFew"] = "+ ещё {0} строки, без изменений",
        ["DocumentHealthReviewMoreLinesMany"] = "+ ещё {0} строк, без изменений",
        ["DocumentHealthReviewResidue"] = "Формулы, с которых вы сняли отметку, останутся как есть.",
        ["DocumentHealthReviewApply"] = "Заменить",
        ["DocumentHealthReviewApplyNoneSelected"] = "Заменить — ни одна формула не отмечена.",
        ["DocumentHealthReviewCancel"] = "Отмена",
        ["DocumentHealthReviewClose"] = "Закрыть",
        ["DocumentHealthReviewStale"] =
            "Документ изменился, пока эти формулы были открыты для просмотра. Ничего не заменено.",
        ["DocumentHealthReviewRecheck"] = "Проверить заново",
        ["DocumentHealthReviewEmpty"] = "Менять нечего.",
        ["DocumentHealthReviewNoSaveEdit"] = "На диск ничего не сохраняется. Ctrl+Z отменит замену.",
        ["DocumentHealthReviewNoSaveReading"] =
            "На диск ничего не сохраняется. Закройте документ и выберите «Не сохранять», чтобы отменить.",
        ["ErrorFileNotFoundTitle"] = "Не удалось найти файл",
        ["ErrorAccessDeniedTitle"] = "Доступ запрещён",
        ["ErrorReadFailureTitle"] = "Не удалось прочитать файл",
        ["ErrorUnsupportedTypeTitle"] = "Неподдерживаемый тип файла",
        ["ErrorSupportedExtensions"] = "{0}{1}{1}Поддерживаемые расширения: {2}",
        ["DirtyPromptTitle"] = "Есть несохранённые изменения",
        ["DirtyPromptOpenFile"] = "Сохранить изменения перед открытием другого документа?",
        ["DirtyPromptCreateNewDocument"] = "Сохранить изменения перед созданием нового документа?",
        ["DirtyPromptCloseFile"] = "Сохранить изменения перед закрытием текущего документа?",
        ["DirtyPromptReload"] = "Сохранить изменения перед перезагрузкой текущего документа?",
        ["DirtyPromptLeaveEditMode"] = "Сохранить изменения перед возвратом в режим чтения?",
        ["DirtyPromptCloseWindow"] = "Сохранить изменения перед закрытием MarkMello?",
        ["DirtyPromptContinue"] = "Сохранить изменения перед продолжением?",
        ["SaveInvalidPath"] = "Не удалось сохранить по этому пути: {0}",
        ["SaveAccessDenied"] = "Доступ запрещён: {0}",
        ["SaveWriteFailure"] = "Не удалось сохранить документ: {0}",
        ["SaveGenericFailure"] = "Не удалось сохранить документ.",
        ["OpenDialogTitle"] = "Открыть Markdown-файл",
        ["SaveDialogTitle"] = "Сохранить Markdown-файл",
        ["MarkdownDocuments"] = "Markdown-документы",
        ["UntitledFileName"] = "Безымянный.md"
    };

    private static readonly CultureInfo EnglishCulture = CultureInfo.GetCultureInfo("en-US");
    private static readonly CultureInfo RussianCulture = CultureInfo.GetCultureInfo("ru-RU");

    private AppLanguage _selectedLanguage;
    private AppLanguage _effectiveLanguage;
    private CultureInfo _culture = EnglishCulture;

    public LocalizationService()
        : this(AppLanguage.System)
    {
    }

    public LocalizationService(AppLanguage initialLanguage)
    {
        SetLanguage(initialLanguage);
    }

    public AppLanguage SelectedLanguage => _selectedLanguage;

    public AppLanguage EffectiveLanguage => _effectiveLanguage;

    public CultureInfo Culture => _culture;

    public string this[string key] => ResolveString(key);

    public string Format(string key, params object?[] args)
        => string.Format(_culture, ResolveString(key), args);

    public void SetLanguage(AppLanguage language)
    {
        var normalized = NormalizeLanguage(language);
        var effective = ResolveEffectiveLanguage(normalized);
        var culture = ResolveCulture(effective);

        var selectedChanged = _selectedLanguage != normalized;
        var effectiveChanged = _effectiveLanguage != effective;
        var cultureChanged = !_culture.Equals(culture);
        if (!selectedChanged && !effectiveChanged && !cultureChanged)
        {
            return;
        }

        _selectedLanguage = normalized;
        _effectiveLanguage = effective;
        _culture = culture;

        OnPropertyChanged(nameof(SelectedLanguage));
        OnPropertyChanged(nameof(EffectiveLanguage));
        OnPropertyChanged(nameof(Culture));
        NotifyLocalizedTextChanged();
    }

    private void NotifyLocalizedTextChanged()
    {
        // Avalonia indexer bindings may subscribe to either the CLR indexer
        // property name (Item) or the common WPF-style indexer marker (Item[]).
        // Raising both keeps every active shell/view binding refreshed when the
        // language changes. The empty name is the standard full-refresh signal.
        OnPropertyChanged("Item");
        OnPropertyChanged("Item[]");
        OnPropertyChanged(string.Empty);
    }

    private string ResolveString(string key)
    {
        var primary = _effectiveLanguage == AppLanguage.Russian ? Russian : English;
        if (primary.TryGetValue(key, out var value))
        {
            return value;
        }

        if (English.TryGetValue(key, out value))
        {
            return value;
        }

        return $"[[{key}]]";
    }

    private static AppLanguage NormalizeLanguage(AppLanguage language)
        => language switch
        {
            AppLanguage.English => AppLanguage.English,
            AppLanguage.Russian => AppLanguage.Russian,
            _ => AppLanguage.System
        };

    private static AppLanguage ResolveEffectiveLanguage(AppLanguage selectedLanguage)
    {
        if (selectedLanguage is AppLanguage.English or AppLanguage.Russian)
        {
            return selectedLanguage;
        }

        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ru", StringComparison.OrdinalIgnoreCase)
            ? AppLanguage.Russian
            : AppLanguage.English;
    }

    private static CultureInfo ResolveCulture(AppLanguage language)
        => language == AppLanguage.Russian ? RussianCulture : EnglishCulture;
}
