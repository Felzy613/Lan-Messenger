using LanMessenger.Core.Persistence;
using LanMessenger.UI;
using LanMessenger.UI.Chat;
using LanMessenger.UI.Settings;
using LanMessenger.UI.Sidebar;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Input;
using WinRT.Interop;

namespace LanMessenger;

public sealed partial class MainWindow : Window
{
    public AppModel Model { get; }

    // Cached so we don't blow away scroll position / TextBox focus every time the
    // user clicks a conversation or a peer goes online/offline.
    private ChatPage?       _chatPage;
    private ArchivedPage?   _archivedPage;
    private ContentDialog?  _activeDialog;

    // True after the user has explicitly requested Quit (tray menu or AppDelegate); causes
    // closing the window to actually exit the process rather than hide.
    private bool _allowExit;
    private bool _quitting;
    // Tracks tray-hide separately so the minimized-state handler doesn't clobber it.
    private bool _isHiddenToTray;

    public ICommand ShowFromTrayCommand { get; }
    public ICommand OpenFromTrayCommand { get; }
    public ICommand QuitFromTrayCommand { get; }

    public MainWindow()
    {
        ShowFromTrayCommand = new DelegateCommand(() => ShowWindowFromTray());
        OpenFromTrayCommand = new DelegateCommand(() => ShowWindowFromTray());
        QuitFromTrayCommand = new DelegateCommand(() => QuitFromTray());

        InitializeComponent();
        Title = "LAN Messenger";
        ApplyBackdrop();
        // Draw our own title bar on the Mica (see MainWindow.xaml, row 0).
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        // The "select a conversation" placeholder sits under ContentFrame and
        // is hidden whenever a page is showing. Being covered is not enough:
        // the Archived page is translucent glass, and the placeholder's title
        // and line of text showed through it, on top of its own empty state.
        ContentFrame.RegisterPropertyChangedCallback(ContentControl.ContentProperty, (_, _) =>
        {
            NoConversationState.Visibility = ContentFrame.Content is null ? Visibility.Visible : Visibility.Collapsed;
            Model.IsChatShown = ContentFrame.Content is ChatPage;
            Model.MarkShownConversationRead();
        });

        // Point the code-behind palette (bubbles, dots, check marks) at the
        // light or dark colors. XAML colors follow ThemeDictionaries on their
        // own; brushes assigned from C# need this explicit sync — without it,
        // dark-mode users got white bubbles with dark-on-dark hover states.
        // Transparency effects matter too: with them off, acrylic falls back to
        // its FallbackColor by itself, and the translucent bubbles have to be
        // told to use their opaque -fallback tokens.
        if (Content is FrameworkElement root)
        {
            ApplyTheme(root);
            root.ActualThemeChanged += (fe, _) => ApplyTheme(fe);
            // Raised on a background thread; Theme's brushes are UI objects.
            _uiSettings.AdvancedEffectsEnabledChanged += (_, _) =>
                DispatcherQueue.TryEnqueue(() => ApplyTheme(root));
        }

        // Before the model, whose constructor registers for toasts: a click that
        // started the app is delivered straight after that. It is queued, so it
        // runs once this constructor has finished.
        Core.Services.NotificationService.Shared.Activated += id =>
            DispatcherQueue.TryEnqueue(() => OpenFromNotification(id));

        Model = new AppModel(DispatcherQueue.GetForCurrentThread());

        var appWindow = AppWindow;
        appWindow.Resize(new Windows.Graphics.SizeInt32(960, 700));

        Sidebar.Model = Model;
        Sidebar.ConversationSelected += id =>
        {
            Model.SelectedConversationId = id;
            ShowChatPage();
        };
        Sidebar.SettingsRequested += ShowSettingsPage;
        Sidebar.ArchivedRequested += ShowArchivedPage;

        Model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(AppModel.ShowMigrationPrompt) &&
                Model.ShowMigrationPrompt)
                ShowMigrationDialog();

            // The open conversation was archived or deleted. The chat page has
            // nobody to write to now, and left on screen it took whatever was
            // typed and threw it away.
            if (e.PropertyName == nameof(AppModel.SelectedConversationId) &&
                Model.SelectedConversationId is null && ContentFrame.Content is ChatPage)
                ContentFrame.Content = null;

            if (e.PropertyName == nameof(AppModel.TotalUnreadCount))
            {
                UpdateTaskbarOverlay(Model.TotalUnreadCount);
                UpdateTrayIcon(Model.TotalUnreadCount);
            }
        };
        // The offer is made while the model is being built, before the handler
        // above was listening. A dialog needs the content loaded.
        if (Model.ShowMigrationPrompt && Content is FrameworkElement content)
        {
            void Ask(object sender, RoutedEventArgs e)
            {
                content.Loaded -= Ask;
                ShowMigrationDialog();
            }
            content.Loaded += Ask;
        }

        // Intercept window close so we hide-to-tray instead of exiting (unless the
        // user has explicitly asked to quit). Hooking AppWindow.Closing is the
        // unpackaged-WinUI3 way to do this — the regular Window.Closed event fires
        // too late to cancel.
        appWindow.Closing += OnAppWindowClosing;
        // WinUI keeps the process alive until its last window closes, so an open
        // image preview or remote screen would leave a copy running with no chat
        // window.
        Closed += (_, _) => Application.Current.Exit();
        appWindow.Changed += OnAppWindowChanged;
        Activated += OnWindowActivated;
    }

    // Kept for the life of the window: AdvancedEffectsEnabledChanged is only
    // raised while the UISettings instance that subscribed is still alive.
    private readonly Windows.UI.ViewManagement.UISettings _uiSettings = new();

    private void ApplyTheme(FrameworkElement root)
    {
        var transparency = true;
        try { transparency = _uiSettings.AdvancedEffectsEnabled; }
        catch (Exception) { /* keep translucent; acrylic still falls back by itself */ }
        UI.Theme.Initialize(root.ActualTheme == ElementTheme.Dark, transparency);
        ApplyCaptionButtonColors();
    }

    // The system still draws the minimise, maximise and close buttons over
    // the right of our title bar. Their colours are per-window state rather
    // than theme resources, so they are set again whenever the theme changes:
    // transparent over the Mica, ink glyphs, and the same hover and pressed
    // layers as every other glass control. High Contrast keeps the system's.
    private void ApplyCaptionButtonColors()
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var highContrast = false;
        try { highContrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast; }
        catch (Exception) { /* treat as not high contrast */ }
        var bar = AppWindow.TitleBar;
        if (highContrast)
        {
            bar.ButtonBackgroundColor = null;
            bar.ButtonInactiveBackgroundColor = null;
            bar.ButtonForegroundColor = null;
            bar.ButtonInactiveForegroundColor = null;
            bar.ButtonHoverBackgroundColor = null;
            bar.ButtonHoverForegroundColor = null;
            bar.ButtonPressedBackgroundColor = null;
            bar.ButtonPressedForegroundColor = null;
            return;
        }
        var ink = GlassTokens.Pick(GlassTokens.InkLight, GlassTokens.InkDark);
        bar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonForegroundColor = ink;
        bar.ButtonInactiveForegroundColor = GlassTokens.Pick(GlassTokens.InkSecondaryLight, GlassTokens.InkSecondaryDark);
        bar.ButtonHoverBackgroundColor = GlassTokens.Pick(GlassTokens.GlassHoverLight, GlassTokens.GlassHoverDark);
        bar.ButtonHoverForegroundColor = ink;
        bar.ButtonPressedBackgroundColor = GlassTokens.Pick(GlassTokens.GlassPressedLight, GlassTokens.GlassPressedDark);
        bar.ButtonPressedForegroundColor = ink;
    }

    // Gives the whole window a translucent, wallpaper-tinted backdrop — the
    // Windows equivalent of the vibrancy macOS gets for free from
    // `.listStyle(.sidebar)`. The sidebar panel floats on it as translucent
    // glass; the chat pane paints its own wallpaper, with the header and
    // composer as acrylic over the thread. BaseAlt is the more strongly
    // wallpaper-tinted Mica, and sits closer to glass-regular than Base.
    // MicaKind is in Microsoft.UI.Composition.SystemBackdrops, not beside
    // MicaBackdrop in Microsoft.UI.Xaml.Media.
    private void ApplyBackdrop()
    {
        if (MicaController.IsSupported())
        {
            SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
        }
        else if (DesktopAcrylicController.IsSupported())
        {
            SystemBackdrop = new DesktopAcrylicBackdrop();
        }
    }

    // Tracks focus so notifications only suppress while the window is both
    // open and the active foreground window (see AppModel.IsWindowFocused).
    // The title dims while another window is active, as the system's own
    // title bar does.
    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        var active = args.WindowActivationState != WindowActivationState.Deactivated;
        Model.IsWindowFocused = active;
        // Whatever arrived while another app was in front is on screen now.
        if (active) Model.MarkShownConversationRead();
        AppTitleText.Opacity = active ? 1.0 : 0.6;
    }

    // Reuse a single ChatPage instance — re-binding `Model` would also re-fire OnPropertyChanged,
    // so we only assign it once. ChatPage observes SelectedConversationId itself.
    private void ShowChatPage()
    {
        if (_chatPage is null)
        {
            _chatPage = new ChatPage { Model = Model };
        }
        if (!ReferenceEquals(ContentFrame.Content, _chatPage))
            ContentFrame.Content = _chatPage;
    }

    // Contacts, Find Contacts, Name/Edit/Delete are all states of one
    // persistent ContactsDialog instance — see ContactsDialog.cs for why
    // (WinUI 3 only allows one ContentDialog open per XamlRoot at a time;
    // this used to be four separate dialogs hidden/reopened around each
    // other, which was a recurring source of crashes and refresh bugs).
    private async void ShowContactsPage()
    {
        if (_activeDialog is not null) return;
        var dialog = new ContactsDialog(Model) { XamlRoot = Content.XamlRoot };
        _activeDialog = dialog;
        try { await dialog.ShowAsync(); }
        finally { if (ReferenceEquals(_activeDialog, dialog)) _activeDialog = null; }
    }

    private async void ShowSettingsPage()
    {
        if (_activeDialog is not null) return;
        var dialog = new ContentDialog
        {
            Title           = "Settings",
            CloseButtonText = "Done",
            Content         = new SettingsPage { Model = Model },
            XamlRoot        = Content.XamlRoot,
        };
        // The one sheet whose whole body scrolls: an opaque ground, so its
        // rows can dissolve into it at the edges (SheetScrollEdges).
        GlassDialog.Apply(dialog, scrollingBody: true);
        // Wider than Fluent's 548: a settings row is a label and a control side
        // by side, and at 548 a text field left its label two words a line.
        // The sheet template reads this from the dialog's own resources.
        dialog.Resources["ContentDialogMaxWidth"] = 640.0;
        _activeDialog = dialog;
        try { await dialog.ShowAsync(); }
        finally { _activeDialog = null; }
    }

    private void ShowArchivedPage()
    {
        if (_archivedPage is null)
        {
            _archivedPage = new ArchivedPage { Model = Model };
            _archivedPage.BackRequested += () =>
            {
                // Restore the previous view — the chat page if a peer is selected, otherwise blank.
                if (Model.SelectedConversationId is not null) ShowChatPage();
                else ContentFrame.Content = null;
            };
            _archivedPage.ConversationOpened += _ => ShowChatPage();
        }
        if (!ReferenceEquals(ContentFrame.Content, _archivedPage))
            ContentFrame.Content = _archivedPage;
    }

    private async void ShowMigrationDialog()
    {
        var dialog = new Microsoft.UI.Xaml.Controls.ContentDialog
        {
            Title = "Import Existing Account?",
            PrimaryButtonText = "Import Key",
            SecondaryButtonText = "Start Fresh",
            Content = new TextBlock
            {
                Text = "A LAN Messenger account was found. Import your existing key and chat " +
                       "history, or start with a fresh identity?",
                TextWrapping = TextWrapping.Wrap
            },
            XamlRoot = Content.XamlRoot
        };
        GlassDialog.Apply(dialog);
        var result = await dialog.ShowAsync();
        if (result == Microsoft.UI.Xaml.Controls.ContentDialogResult.Primary)
            Model.AcceptMigrationWithExistingKey();
        else if (result == Microsoft.UI.Xaml.Controls.ContentDialogResult.Secondary)
            Model.AcceptMigrationWithFreshKey();
        // Closed with Escape: no answer, so it is asked again at the next launch.
    }

    private void ContactsBtn_Click(object sender, RoutedEventArgs e) => ShowContactsPage();
    private void SettingsBtn_Click(object sender, RoutedEventArgs e) => ShowSettingsPage();
    private async void NewMessageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDialog is not null) return;
        var dialog = new NewMessageDialog(Model) { XamlRoot = Content.XamlRoot };
        var wantsContacts = false;
        dialog.AddContactRequested += () => wantsContacts = true;
        _activeDialog = dialog;
        try
        {
            var result = await dialog.ShowAsync();
            // Primary = the footer "Add Contact" button; wantsContacts = the
            // empty state's inline button (see NewMessageDialog.AddContactRequested).
            // Either way, open the contacts dialog for adding a peer.
            if (result == ContentDialogResult.Primary || wantsContacts)
            {
                _activeDialog = null;
                ShowContactsPage();
                return;
            }
            // Selecting a contact within the dialog sets SelectedConversationId; show the chat view.
            if (Model.SelectedConversationId is not null) ShowChatPage();
        }
        finally
        {
            if (ReferenceEquals(_activeDialog, dialog)) _activeDialog = null;
        }
    }

    // MARK: - Tray / background lifecycle

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        // Ignore presenter changes while hidden to tray — that state is managed
        // explicitly by HideWindow/ShowWindowFromTray.
        if (_isHiddenToTray) return;
        if (sender.Presenter is OverlappedPresenter op)
        {
            var nowVisible = op.State != OverlappedPresenterState.Minimized;
            if (Model.IsWindowVisible == nowVisible) return;
            Model.IsWindowVisible = nowVisible;
            // Catch up on any unread messages that arrived while minimized. Here
            // as well as in OnWindowActivated, because which of the two comes
            // first is not fixed and it takes both to say the window is in front.
            if (nowVisible) Model.MarkShownConversationRead();
            // …and land on them. The page is never unloaded while minimized,
            // so nothing else re-runs the scroll.
            if (nowVisible) _chatPage?.OnWindowShown();
        }
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_allowExit && ConfigStore.Shared.Config.CloseToTray)
        {
            // Cancel the close, hide the window. The TaskbarIcon keeps the app alive.
            args.Cancel = true;
            HideWindow();
            return;
        }
        BeginQuit();
    }

    // Everything a real quit owes the network, whichever way it started.
    private void BeginQuit()
    {
        _allowExit = true;
        if (_quitting) return;
        _quitting = true;
        // Announce departure so peers flip us offline instantly instead of
        // waiting out the silence timeout. The send is a non-blocking UDP sendto
        // handed to the kernel, so it survives the sockets closing below.
        Model.Coordinator.SendGoodbye();
        // Give up the port before the name. The other way round, a copy started
        // in between shares the port with this one and misses messages.
        Model.Coordinator.Stop();
        App.ReleaseInstance();
    }

    private void HideWindow()
    {
        _isHiddenToTray = true;
        Model.IsWindowVisible = false;
        AppWindow.Hide();
    }

    // A clicked toast opens the conversation it was about. Selected before the
    // window comes to the front, because that marks the selected conversation read.
    private void OpenFromNotification(string? conversationId)
    {
        if (conversationId is not null && Model.OpenConversation(conversationId)) ShowChatPage();
        ShowWindowFromTray();
    }

    // Also how a second launch and a clicked toast bring this window forward,
    // so it may already be on screen.
    public void ShowWindowFromTray()
    {
        _isHiddenToTray = false;
        var aw = AppWindow;
        aw.Show();
        // Bring to foreground. Restore only from minimised: on a maximised
        // window SW_RESTORE would shrink it.
        var hwnd = WindowNative.GetWindowHandle(this);
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        SetForegroundWindow(hwnd);
        // Mark the current conversation read now that the user can see it.
        // This catches messages that arrived while the window was hidden. If
        // Windows did not let us take the foreground, OnWindowActivated does it
        // when the user gets here.
        Model.IsWindowVisible = true;
        Model.MarkShownConversationRead();
        // Messages that arrived while hidden are below the fold; put the
        // thread back on the newest one.
        _chatPage?.OnWindowShown();
    }

    private void QuitFromTray()
    {
        // Application.Exit() may not raise AppWindow.Closing, so do this here too.
        BeginQuit();
        Application.Current.Exit();
    }

    // P/Invoke wrappers for restoring a minimized/hidden window.
    private const int SW_RESTORE = 9;
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);

    // MARK: - Taskbar unread badge (ITaskbarList3 overlay icon)

    private ITaskbarList3?      _taskbarList;
    private IntPtr               _badgeIconHandle = IntPtr.Zero;
    private bool                 _badgeOverlayShown;

    // Shows a small red-dot overlay on the taskbar button when there are unread
    // messages in any active conversation, and clears it when the count is zero.
    private void UpdateTaskbarOverlay(int unreadCount)
    {
        try
        {
            var hwnd = WindowNative.GetWindowHandle(this);
            if (hwnd == IntPtr.Zero) return;

            _taskbarList ??= CreateTaskbarList();
            if (_taskbarList is null) return;

            var hasUnread = unreadCount > 0;
            if (hasUnread == _badgeOverlayShown) return;

            if (hasUnread)
            {
                if (_badgeIconHandle == IntPtr.Zero)
                    _badgeIconHandle = LoadBadgeIcon();
                _taskbarList.SetOverlayIcon(hwnd, _badgeIconHandle, "New messages");
            }
            else
            {
                _taskbarList.SetOverlayIcon(hwnd, IntPtr.Zero, null);
            }
            _badgeOverlayShown = hasUnread;
        }
        catch (Exception ex)
        {
            LanMessenger.Core.Services.LanLogger.Warn("Taskbar", $"overlay icon update failed: {ex.Message}");
        }
    }

    private static IntPtr LoadBadgeIcon()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "BadgeDot.ico");
        // LR_LOADFROMFILE | LR_DEFAULTSIZE — loads the icon at its natural small size.
        return LoadImage(IntPtr.Zero, path, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
    }

    // MARK: - System tray icon unread badge

    private bool _trayBadgeShown;

    // Swaps the notification-area icon to a red-dot-badged variant when there are
    // unread messages. Unlike the taskbar overlay, TaskbarIcon has no separate
    // overlay slot, so the badge is baked into a second .ico asset (icon_unread.ico)
    // and IconSource is swapped between it and the plain icon.ico.
    private void UpdateTrayIcon(int unreadCount)
    {
        var hasUnread = unreadCount > 0;
        if (hasUnread == _trayBadgeShown) return;
        var iconFile = hasUnread ? "icon_unread.ico" : "icon.ico";
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", iconFile);
        TrayIcon.IconSource = new BitmapImage(new Uri(path));
        _trayBadgeShown = hasUnread;
    }

    private static ITaskbarList3? CreateTaskbarList()
    {
        try
        {
            var clsid = new Guid("56FDF344-FD6D-11d0-958A-006008961FAC"); // CLSID_TaskbarList
            var iid   = new Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF"); // IID_ITaskbarList3
            var hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out var obj);
            if (hr != 0 || obj == IntPtr.Zero) return null;
            var taskbarList = (ITaskbarList3)Marshal.GetObjectForIUnknown(obj);
            Marshal.Release(obj);
            taskbarList.HrInit();
            return taskbarList;
        }
        catch (Exception ex)
        {
            LanMessenger.Core.Services.LanLogger.Warn("Taskbar", $"CoCreateInstance(TaskbarList) failed: {ex.Message}");
            return null;
        }
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid clsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    private const uint CLSCTX_INPROC_SERVER = 0x1;

    private const uint IMAGE_ICON       = 1;
    private const uint LR_LOADFROMFILE  = 0x00000010;
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr hinst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    // Minimal COM interface declaration for ITaskbarList3 — only the members we use.
    [ComImport]
    [Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        // ITaskbarList
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);

        // ITaskbarList2
        void MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);

        // ITaskbarList3 (only the members used here — others omitted but the vtable
        // order below must still match the real interface up to SetOverlayIcon).
        void SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
        void SetProgressState(IntPtr hwnd, int tbpFlags);
        void RegisterTab(IntPtr hwndTab, IntPtr hwndMDI);
        void UnregisterTab(IntPtr hwndTab);
        void SetTabOrder(IntPtr hwndTab, IntPtr hwndInsertBefore);
        void SetTabActive(IntPtr hwndTab, IntPtr hwndMDI, uint tbatFlags);
        [PreserveSig]
        int ThumbBarAddButtons(IntPtr hwnd, uint cButtons, IntPtr pButtons);
        [PreserveSig]
        int ThumbBarUpdateButtons(IntPtr hwnd, uint cButtons, IntPtr pButtons);
        void ThumbBarSetImageList(IntPtr hwnd, IntPtr himl);
        void SetOverlayIcon(IntPtr hwnd, IntPtr hIcon, [MarshalAs(UnmanagedType.LPWStr)] string? pszDescription);
        void SetThumbnailTooltip(IntPtr hwnd, [MarshalAs(UnmanagedType.LPWStr)] string? pszTip);
        void SetThumbnailClip(IntPtr hwnd, IntPtr prcClip);
    }

    // Minimal ICommand for the tray icon left-click binding.
    private sealed class DelegateCommand : ICommand
    {
        private readonly Action _action;
        public DelegateCommand(Action action) => _action = action;
        public event System.EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _action();
    }
}
