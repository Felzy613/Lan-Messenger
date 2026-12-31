using LanMessenger.Core.Networking.Media;
using LanMessenger.Core.Persistence;
using LanMessenger.Core.Services;
using LanMessenger.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace LanMessenger.UI.Settings;

public sealed partial class SettingsPage : Page
{
    private AppModel? _model;
    public AppModel? Model
    {
        get => _model;
        set
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = value;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            RefreshUpdateUI();
        }
    }

    public SettingsPage()
    {
        InitializeComponent();
        // Rows dissolve into the sheet under its title and above Done rather
        // than being sliced by the edge of the scroll area. Needs the opaque
        // ground MainWindow asks for with GlassDialog.Apply(scrollingBody: true);
        // on any other ground the edges stay hard, as before.
        SheetScrollEdges.Attach(SettingsScroll, SettingsContent, TopScrollEdge, BottomScrollEdge);
        Loaded   += (_, _) => Refresh();
        // The text fields save when they lose focus. Escape closes this sheet
        // with a field still focused, and taking a focused element out of the
        // tree is not guaranteed to raise LostFocus, so an edit made just
        // before Escape could be dropped. Save them on the way out too; the
        // handlers write what the boxes already show, so a repeat is harmless.
        Unloaded += (_, _) => CommitFields();
    }

    private void CommitFields()
    {
        UsernameBox_LostFocus(UsernameBox, new RoutedEventArgs());
        UpdateRepoBox_LostFocus(UpdateRepoBox, new RoutedEventArgs());
        RelayUrlBox_LostFocus(RelayUrlBox, new RoutedEventArgs());
    }

    private void Refresh()
    {
        var cfg = ConfigStore.Shared.Config;
        UsernameBox.Text   = cfg.Username;
        ShowPath(InboxPath, ConfigStore.Shared.InboxDirectory);
        ShowPath(ScreenshotDirPath, ConfigStore.Shared.ScreenshotDirectory);
        ResetScreenshotDirBtn.Visibility = string.IsNullOrEmpty(cfg.ScreenshotDir)
            ? Visibility.Collapsed : Visibility.Visible;
        UpdateRepoBox.Text = cfg.UpdateRepo;
        CloseToTrayToggle.IsOn = cfg.CloseToTray;
        RemoteDesktopToggle.IsOn = cfg.RemoteDesktopMode.IsEnabled();
        RemoteDesktopStopHint.Visibility = cfg.RemoteDesktopMode.IsEnabled()
            ? Visibility.Visible : Visibility.Collapsed;
        RelayEnabledToggle.IsOn = cfg.RelayEnabled;
        RelayUrlBox.Text = cfg.RelayWorkerUrl;
        RelayUrlBox.IsEnabled = cfg.RelayEnabled;
        ShowRelayUrlProblem();
        VersionText.Text   = $"You have version {UpdateService.Shared.CurrentVersion}.";
        ShowStatus(UpdateStatusText, "");
        RefreshUpdateUI();
    }

    // A folder is shown as its path in the code face, trimmed with an
    // ellipsis when the row is narrow; the tooltip keeps the whole of it.
    private static void ShowPath(TextBlock block, string path)
    {
        block.Text = path;
        ToolTipService.SetToolTip(block, path);
    }

    // An empty status line would still take a line's height under its label.
    private static void ShowStatus(TextBlock block, string text)
    {
        block.Text = text;
        block.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnModelChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AppModel.AvailableUpdate) or nameof(AppModel.UpdateProgress))
            DispatcherQueue.TryEnqueue(RefreshUpdateUI);
    }

    private bool _notesExpanded;

    private void RefreshUpdateUI()
    {
        if (_model is null) return;
        var info = _model.AvailableUpdate;
        if (info is null)
        {
            UpdatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        UpdatePanel.Visibility    = Visibility.Visible;
        UpdateAvailableText.Text  = $"Version {info.Version} available";

        // Populate the RichTextBlock with Markdown-rendered release notes.
        // Info.Notes arrives ready to render: UpdateService has already
        // stripped the release-page sections and merged every version between
        // the installed build and the offered one, so there is nothing to trim
        // here.
        if (!string.IsNullOrWhiteSpace(info.Notes))
        {
            MarkdownHelper.PopulateBlocks(UpdateNotesBlock, info.Notes);
            UpdateNotesScroll.Visibility = Visibility.Visible;
            _notesExpanded = false;
            UpdateNotesScroll.MaxHeight = 120;

            var isLong = info.Notes.Split('\n').Length > 8;
            NotesToggleBtn.Visibility = isLong ? Visibility.Visible : Visibility.Collapsed;
            NotesToggleBtn.Content    = "Show more";
        }
        else
        {
            UpdateNotesBlock.Blocks.Clear();
            UpdateNotesScroll.Visibility = Visibility.Collapsed;
            NotesToggleBtn.Visibility    = Visibility.Collapsed;
        }

        var progress = _model.UpdateProgress;
        switch (progress.State)
        {
            case UpdateProgressState.Idle:
                InstallNowBtn.IsEnabled = true;
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                UpdateProgressText.Visibility = Visibility.Collapsed;
                break;
            case UpdateProgressState.Downloading:
                InstallNowBtn.IsEnabled = false;
                UpdateProgressBar.Visibility = Visibility.Visible;
                UpdateProgressBar.Value = progress.Fraction;
                UpdateProgressText.Visibility = Visibility.Visible;
                UpdateProgressText.Text = $"Downloading… {(int)(progress.Fraction * 100)}%";
                break;
            case UpdateProgressState.Verifying:
                InstallNowBtn.IsEnabled = false;
                UpdateProgressBar.Visibility = Visibility.Visible;
                UpdateProgressBar.Value = progress.Fraction;
                UpdateProgressText.Visibility = Visibility.Visible;
                UpdateProgressText.Text = "Verifying integrity…";
                break;
            case UpdateProgressState.Installing:
                InstallNowBtn.IsEnabled = false;
                UpdateProgressBar.Visibility = Visibility.Visible;
                UpdateProgressBar.Value = 1;
                UpdateProgressText.Visibility = Visibility.Visible;
                UpdateProgressText.Text = "Installing — the app will restart when complete.";
                break;
            case UpdateProgressState.Failed:
                InstallNowBtn.IsEnabled = true;
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                UpdateProgressText.Visibility = Visibility.Visible;
                UpdateProgressText.Text = $"Failed: {progress.Message}";
                break;
        }
    }

    private void NotesToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _notesExpanded = !_notesExpanded;
        UpdateNotesScroll.MaxHeight    = _notesExpanded ? 360 : 120;
        // Reveal scrollbar in expanded state so the user can scroll long notes.
        UpdateNotesScroll.VerticalScrollBarVisibility = _notesExpanded
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Hidden;
        NotesToggleBtn.Content = _notesExpanded ? "Show less" : "Show more";
    }

    private void UsernameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var v = UsernameBox.Text.Trim();
        if (v.Length == 0) { UsernameBox.Text = ConfigStore.Shared.Config.Username; return; }
        ConfigStore.Shared.Config.Username = v;
        ConfigStore.Shared.Save();
    }

    private void UpdateRepoBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var v = UpdateRepoBox.Text.Trim();
        if (string.IsNullOrEmpty(v)) v = "felzy613/lan-messenger";
        ConfigStore.Shared.Config.UpdateRepo = v;
        ConfigStore.Shared.Save();
    }

    private void CloseToTrayToggle_Toggled(object sender, RoutedEventArgs e)
    {
        ConfigStore.Shared.Config.CloseToTray = CloseToTrayToggle.IsOn;
        ConfigStore.Shared.Save();
    }

    private void BrowseInbox_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolderOrNull("Choose where received files are saved");
        if (folder is null) return;

        ConfigStore.Shared.Config.InboxDir = folder;
        ConfigStore.Shared.Save();
        ShowPath(InboxPath, folder);
    }

    private void BrowseScreenshotDir_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolderOrNull("Choose where screenshots are saved");
        if (folder is null) return;

        ConfigStore.Shared.Config.ScreenshotDir = folder;
        ConfigStore.Shared.Save();
        ShowPath(ScreenshotDirPath, folder);
        ResetScreenshotDirBtn.Visibility = Visibility.Visible;
    }

    /// Shared folder-browse wrapper.  Win32 rather than the WinRT FolderPicker,
    /// which throws E_FAIL in this unpackaged process; the try/catch is a second
    /// belt so a dialog failure can never escape a click handler and crash the app.
    private static string? PickFolderOrNull(string title)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(((App)Application.Current).MainWindow);
            return Core.Services.Win32FileDialog.PickFolder(hwnd, title);
        }
        catch (Exception ex)
        {
            LanLogger.Warn("Settings", $"folder dialog failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private void ResetScreenshotDir_Click(object sender, RoutedEventArgs e)
    {
        ConfigStore.Shared.Config.ScreenshotDir = "";
        ConfigStore.Shared.Save();
        ShowPath(ScreenshotDirPath, ConfigStore.Shared.ScreenshotDirectory);
        ResetScreenshotDirBtn.Visibility = Visibility.Collapsed;
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        ShowStatus(UpdateStatusText, "Checking…");
        CheckUpdatesBtn.IsEnabled = false;
        try
        {
            var check = _model is not null
                ? await _model.CheckForUpdatesAsync(silent: false)
                : await UpdateService.Shared.CheckAsync(ConfigStore.Shared.Config.UpdateRepo);
            ShowStatus(UpdateStatusText,
                check.Error is { } error           ? $"Couldn't check for updates: {error}"
                : check.Available is { } available ? $"Update available: v{available.Version}"
                                                   : "You're up to date.");
            RefreshUpdateUI();
        }
        finally { CheckUpdatesBtn.IsEnabled = true; }
    }

    private void InstallNow_Click(object sender, RoutedEventArgs e)
    {
        _model?.InstallUpdate();
        RefreshUpdateUI();
    }

    private void RemoteDesktopToggle_Toggled(object sender, RoutedEventArgs e)
    {
        // One switch for the whole feature in both directions: a host that will
        // not be viewed also does not offer to view. Stored through the enum so
        // an unrecognised value in a config written elsewhere fails closed.
        ConfigStore.Shared.Config.RemoteDesktopMode =
            RemoteDesktopToggle.IsOn ? RemoteDesktopMode.On : RemoteDesktopMode.Off;
        ConfigStore.Shared.Save();
        RemoteDesktopStopHint.Visibility =
            RemoteDesktopToggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RelayEnabledToggle_Toggled(object sender, RoutedEventArgs e)
    {
        ConfigStore.Shared.Config.RelayEnabled = RelayEnabledToggle.IsOn;
        ConfigStore.Shared.Save();
        RelayUrlBox.IsEnabled = RelayEnabledToggle.IsOn;
        ShowRelayUrlProblem();
    }

    // As it is typed, because leaving the field may be what closes the sheet.
    private void RelayUrlBox_TextChanged(object sender, TextChangedEventArgs e) => ShowRelayUrlProblem();

    private void ShowRelayUrlProblem() =>
        ShowStatus(RelayUrlProblem, RelayEnabledToggle.IsOn && RelayEndpoint.Problem(RelayUrlBox.Text) is { } problem
            ? $"Not saved. {problem}" : "");

    private void RelayUrlBox_LostFocus(object sender, RoutedEventArgs e)
    {
        // An empty field is saved too: that is how the relay is taken away.
        if (RelayEndpoint.Problem(RelayUrlBox.Text) is not null) return;
        ConfigStore.Shared.Config.RelayWorkerUrl = RelayUrlBox.Text.Trim();
        ConfigStore.Shared.Save();
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = LanLogger.LogsDirectory;
            Directory.CreateDirectory(dir);
            // Open in Explorer.  UseShellExecute lets us hand off the folder path.
            Process.Start(new ProcessStartInfo
            {
                FileName        = dir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            LogExportStatus.Text = $"Couldn't open folder: {ex.Message}";
        }
    }

    private void ExportLogs_Click(object sender, RoutedEventArgs e)
    {
        LogExportStatus.Text = "";

        // Win32 "Save As" rather than the WinRT FileSavePicker: the picker's
        // shell broker throws COMException 0x80004005 in this unpackaged
        // process, and from an async void handler that unhandled throw killed
        // the app with the crash dialog every time Export Logs was clicked —
        // exactly when a user is trying to collect a bug report.
        string? path;
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(((App)Application.Current).MainWindow);
            path = Core.Services.Win32FileDialog.SaveFile(
                hwnd,
                suggestedFileName: $"LanMessenger-Logs-{DateTime.Now:yyyy-MM-dd_HHmmss}.zip",
                filterLabel:       "Zip archive",
                extension:         ".zip",
                initialDir:        Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
                title:             "Export Logs");
        }
        catch (Exception ex)
        {
            LanLogger.Warn("Settings", $"save dialog failed: {ex.GetType().Name}: {ex.Message}");
            LogExportStatus.Text = "Couldn't open the save dialog.";
            return;
        }

        if (path is null) return;   // cancelled

        // ExportLogBundle deletes any existing file before writing the archive.
        var ok = LanLogger.ExportLogBundle(path);
        LogExportStatus.Text = ok ? "Exported ✓" : "Export failed.";
    }
}
