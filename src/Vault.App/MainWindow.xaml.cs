using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media.Animation;
using Vault.App.Pages;
using Vault.App.Services;
using Vault.Library;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;

namespace Vault.App;

/// <summary>A page that takes controller commands.</summary>
public interface INavPage
{
    /// <summary>Handles a command. Returns false to let the window handle it (Back goes back a page).</summary>
    bool Handle(NavCommand command);

    /// <summary>One line for the test pipe's state: what is focused, in words.</summary>
    string Describe();
}

/// <summary>A page that takes typing from a physical keyboard (master search; the hub opens search on a key).</summary>
public interface ITextEntryPage
{
    /// <summary>Adds typed letters, digits or a space.</summary>
    void TypeText(string text);

    /// <summary>Deletes the last character. False when there is nothing to delete (Backspace then goes back).</summary>
    bool Backspace();

    /// <summary>False while the page takes no typing (Customize outside a rename): letters are then keys (X, Y).</summary>
    bool TakesTyping => true;
}

public sealed partial class MainWindow : Window
{
    public const double ReferenceHeight = 1080;

    private readonly GamepadInput _gamepad;
    private readonly PhoneInput _phone;
    private IncomingWatcher? _incoming;
    private Vault.Master.DriveWatcher? _driveWatcher;
    private Vault.Master.RemoteWatcher? _remoteWatcher;
    private Vault.Master.TvServer? _tv;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _toastTimer;

    public MainWindow()
    {
        InitializeComponent();
        Instance = this;
        ExtendsContentIntoTitleBar = true;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        SplashLogo.Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "Logo.png"))) { DecodePixelWidth = 520 };

        PlaceWindow();
        Root.SizeChanged += (_, _) => FitStage();
        Root.PreviewKeyDown += OnPreviewKeyDown;
        Root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse)
            {
                FocusRows.NotePointerMoved();
                ShowMouseButtons(true);
            }
        }), handledEventsToo: true);
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), handledEventsToo: true);

        _gamepad = new GamepadInput(DispatcherQueue, Dispatch);
        // Only the window in front takes controller input: Windows.Gaming.Input reads pads for every app at once.
        Activated += (_, e) => _gamepad.Enabled = e.WindowActivationState != WindowActivationState.Deactivated;
        _gamepad.ControllersChanged += count => ShowToast(count > 0 ? "Controller connected" : "Controller disconnected");
        Closed += (_, _) =>
        {
            _gamepad.Dispose();
            _incoming?.Dispose();
            _driveWatcher?.Dispose();
            _remoteWatcher?.Dispose();
        };

        Pages.Navigated += (_, e) =>
        {
            UpdateMasterPill(e.Content);
            UpdateMouseButtons();
        };
        BlackScreen.PointerPressed += (_, _) => WakeScreen();

        _phone = new PhoneInput(DispatcherQueue, Dispatch);
        _phone.PhoneConnected += _ => ShowToast("Phone connected");
        Closed += (_, _) => _phone.Dispose();
        Closed += (_, _) => _tv?.Dispose();

        if (App.Options.TestPipe is { } pipe)
            new TestPipe(pipe, DispatcherQueue, HandleTestCommandAsync).Start();

        _ = OpenVaultAsync();
    }

    public static MainWindow Instance { get; private set; } = null!;

    public void Navigate(Type page, object? parameter, bool slide = true) =>
        Pages.Navigate(page, parameter, slide
            ? new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight }
            : new DrillInNavigationTransitionInfo());

    public void ShowToast(string message)
    {
        ToastText.Text = message;
        // In the player the bottom belongs to the seek bar and buttons, so messages go to the top.
        bool player = Pages.Content is PlayerPage;
        Toast.VerticalAlignment = player ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        Toast.Margin = player ? new Thickness(0, 60, 0, 0) : new Thickness(0, 0, 0, 60);
        Toast.Opacity = 1;
        if (_toastTimer is null)
        {
            _toastTimer = DispatcherQueue.CreateTimer();
            _toastTimer.Interval = TimeSpan.FromSeconds(2.4);
            _toastTimer.IsRepeating = false;
            _toastTimer.Tick += (_, _) => Toast.Opacity = 0;
        }
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // --- phase 123: the mouse ----------------------------------------------------------------------

    private bool _mouseInput, _mouseInUse;

    /// <summary>Runs a mouse action after the click's own event (rows may be rebuilt by it); its Dispatch keeps the corner buttons.</summary>
    private void DispatchQueueMouse(Action action) => DispatcherQueue.TryEnqueue(() =>
    {
        _mouseInput = true;
        try
        {
            action();
        }
        finally
        {
            _mouseInput = false;
        }
    });

    /// <summary>A command from a click (the corner buttons, a page's button pill): the corner buttons stay.</summary>
    public void DispatchFromMouse(NavCommand command) => DispatchQueueMouse(() => Dispatch(command));

    /// <summary>The mouse moved (true) or a key or controller was pressed (false): shows or hides the corner buttons.</summary>
    private void ShowMouseButtons(bool inUse)
    {
        if (_mouseInUse == inUse)
            return;
        _mouseInUse = inUse;
        UpdateMouseButtons();
    }

    /// <summary>The Menu and Guide buttons: while the mouse is in use, except in the player (it has its own controls).</summary>
    private void UpdateMouseButtons()
    {
        bool show = _mouseInUse && Splash.Visibility == Visibility.Collapsed && Pages.Content is not null and not PlayerPage;
        if (show)
        {
            MouseButtons.Visibility = Visibility.Visible;
            MouseButtons.Opacity = 1;
        }
        else
        {
            MouseButtons.Opacity = 0;
            MouseButtons.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Right-click is Menu; the mouse's Back side button is Back.</summary>
    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse)
            return;
        var properties = e.GetCurrentPoint(Root).Properties;
        if (properties.IsRightButtonPressed)
            DispatchFromMouse(NavCommand.Menu);
        else if (properties.IsXButton1Pressed)
            DispatchFromMouse(NavCommand.Back);
    }

    private void OnMouseMenuClick(object sender, RoutedEventArgs e) => DispatchFromMouse(NavCommand.Menu);

    private void OnMouseGuideClick(object sender, RoutedEventArgs e) => DispatchFromMouse(NavCommand.Guide);

    /// <summary>The gold "ALL VAULTS" pill in a wing: B, back to the hub.</summary>
    private void OnMasterPillTapped(object sender, TappedRoutedEventArgs e) => DispatchFromMouse(NavCommand.Back);

    /// <summary>A click on the dimmed space around a panel (not on the panel itself) closes it.</summary>
    private void OnPanelBackgroundTapped(object sender, TappedRoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
            DispatchQueueMouse(ClosePanelByClick);
    }

    private void ClosePanelByClick()
    {
        if (GuidePanel.Visibility == Visibility.Visible)
            CloseGuide();
        else
            PhonePanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>Every input ends up here: controller, keyboard, mouse and the test pipe.</summary>
    public void Dispatch(NavCommand command)
    {
        if (!_mouseInput)
            ShowMouseButtons(false); // a key or controller press: the mouse is put down
        if (BlackScreen.Visibility == Visibility.Visible)
        {
            WakeScreen(); // any button wakes the screen, and does nothing else
            return;
        }
        if (GuidePanel.Visibility == Visibility.Visible)
        {
            if (_vaultMenu is not null && command == NavCommand.Guide)
            {
                CloseGuide();
                OpenGuide(); // Guide over the vault menu: the Guide menu takes its place
            }
            else if (_vaultMenu is not null)
                HandleVaultMenu(command);
            else
                HandleGuide(command);
            return;
        }
        if (Splash.Visibility == Visibility.Visible || WingCurtain.Visibility == Visibility.Visible)
            return;
        if (command == NavCommand.Guide)
        {
            PhonePanel.Visibility = Visibility.Collapsed;
            OpenGuide();
            return;
        }
        if (PhonePanel.Visibility == Visibility.Visible)
        {
            if (command is NavCommand.Back or NavCommand.Select or NavCommand.Menu)
                PhonePanel.Visibility = Visibility.Collapsed;
            else
                HandleTvDevices(command);
            return;
        }
        if (command == NavCommand.View)
        {
            ToggleFullScreen();
            return;
        }
        if (Pages.Content is INavPage page && page.Handle(command))
            return;
        if (command == NavCommand.Back && Pages.CanGoBack)
        {
            NavigationTransitionInfo transition = App.IsMaster && Pages.Content is HomePage
                ? new DrillInNavigationTransitionInfo() // leaving a wing: drill back out to the hub
                : new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromLeft };
            Pages.GoBack(transition);
        }
    }

    /// <summary>Master mode: the vault whose wing was opened last (its saved catalog is refreshed on the way back).</summary>
    public string? OpenWingId { get; private set; }

    /// <summary>
    /// Master mode: shows the hub at once from the saved catalogs, then looks for the drives in the background and
    /// updates the hub when they are found.
    /// </summary>
    private async Task OpenMasterAsync()
    {
        Vault.Master.MasterLibrary master = App.Master!;
        // A fresh copy (no master.json yet) asks first: hold the vaults here, or show another computer's (phase 104).
        if (!await Task.Run(() => File.Exists(master.Paths.SettingsPath)))
        {
            Splash.Visibility = Visibility.Collapsed;
            Pages.Navigate(typeof(ConnectPage));
            return;
        }
        await StartMasterAsync();
    }

    /// <summary>
    /// After the first-start choice (or straight away): shows the hub from the saved catalogs, then refreshes it
    /// from the drives, or, on a client, from the server.
    /// </summary>
    public async Task StartMasterAsync()
    {
        Vault.Master.MasterLibrary master = App.Master!;
        _remoteWatcher?.Dispose(); // starting again after pairing anew
        _remoteWatcher = null;
        await Task.Run(master.LoadSaved);
        Splash.Visibility = Visibility.Collapsed;
        Pages.Navigate(typeof(MasterHubPage));
        Pages.BackStack.Clear(); // nothing behind the hub (not the Connect page)
        var hub = Pages.Content as MasterHubPage;
        hub?.SetRefreshing(true);
        try
        {
            await master.RefreshAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            CrashLog.Write(ex);
        }
        hub?.SetRefreshing(false);
        if (master.Problems.Count > 0)
            ShowToast(master.Problems[0]);

        if (master.IsClient)
        {
            // A client: the server is watched instead of drives, and this computer serves no TV.
            _remoteWatcher = new Vault.Master.RemoteWatcher(master);
            _remoteWatcher.Refreshed += change => DispatcherQueue.TryEnqueue(() =>
            {
                OnDrivesChanged(change);
                ShowPairAgainIfRemoved(master);
            });
            _remoteWatcher.Failed += ex => CrashLog.Write(ex);
            _remoteWatcher.Start();
            ShowPairAgainIfRemoved(master);
            // Paired before phase 121 (or the shortcut was lost): start at sign-in from now on.
            if (master.Remote is { Unpaired: false } && !File.Exists(ClientStartup.ShortcutPath))
                ClientStartup.Enable(master.Paths.Root);
            if (master.Settings.PhoneRemote && _phone.Start(master.Settings.PhoneRemotePort) is { } clientPhoneError)
                ShowToast(clientPhoneError);
            return;
        }

        // From here on, drives plugged in or pulled out update the hub, search and Tonight within a few seconds.
        _driveWatcher = new Vault.Master.DriveWatcher(master);
        _driveWatcher.Refreshed += change => DispatcherQueue.TryEnqueue(() => OnDrivesChanged(change));
        _driveWatcher.Failed += ex => CrashLog.Write(ex);
        _driveWatcher.Start();

        if (master.Settings.PhoneRemote && _phone.Start(master.Settings.PhoneRemotePort) is { } phoneError)
            ShowToast(phoneError);
        StartTvServer(master);
    }

    /// <summary>
    /// Master mode: the server the Vault TV app streams from (docs/tv-api.md), unless "tvServer" is off in master.json.
    /// The first time, Windows Firewall asks to allow the app on private networks.
    /// </summary>
    private void StartTvServer(Vault.Master.MasterLibrary master)
    {
        if (!master.Settings.TvServer || _tv is not null || master.IsClient)
            return;
        var pairing = new Vault.Master.TvPairing(master.Settings.TvDevices, () => master.SaveSettings());
        pairing.Paired += name => DispatcherQueue.TryEnqueue(() =>
        {
            ShowToast($"Paired: {name}");
            if (PhonePanel.Visibility == Visibility.Visible)
                UpdateTvCode();
        });
        var server = new Vault.Master.TvServer(master, pairing, master.Settings.DisplayName);
        try
        {
            server.Start(master.Settings.TvServerPort);
            _tv = server;
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            server.Dispose();
            ShowToast($"The Vault TV server could not start: {ex.Message}");
        }
    }

    private int _tvDeviceIndex;
    private string? _tvRemoveArmed;

    /// <summary>
    /// The pairing code on the phone panel (master mode only), and the paired devices (TVs, computers, phones and
    /// tablets) with when each was last seen. Up and Down pick a device; X asks, X again removes it.
    /// </summary>
    private void UpdateTvCode()
    {
        TvDevicesList.Children.Clear();
        if (_tv is not { IsRunning: true } tv)
        {
            TvCodeText.Visibility = Visibility.Collapsed;
            TvDevicesList.Visibility = Visibility.Collapsed;
            PhoneHint.Text = CloseHint;
            return;
        }
        IReadOnlyList<Vault.Master.TvDevice> devices = tv.Pairing.Devices;
        TvCodeText.Text = $"Pairing code: {tv.Pairing.DisplayCode}" +
            (devices.Count == 0 ? "  ·  enter it in Vault TV, or on a computer, phone or tablet" : $"  ·  {devices.Count} paired:");
        TvCodeText.Visibility = Visibility.Visible;
        _tvDeviceIndex = Math.Clamp(_tvDeviceIndex, 0, Math.Max(0, devices.Count - 1));
        for (int i = 0; i < devices.Count; i++)
        {
            Vault.Master.TvDevice d = devices[i];
            bool selected = i == _tvDeviceIndex;
            string kind = d.Kind switch { "computer" => "computer", "browser" => "phone or tablet", _ => "TV" };
            string seen = d.LastSeenUtc is { } s ? "seen " + SeenText(s) : "never seen";
            string text = $"{d.Name}  ·  {kind}  ·  {seen}";
            if (selected && _tvRemoveArmed == d.Id)
                text += "  ·  press X again to remove";
            TvDevicesList.Children.Add(ClickableRow(text, i, PickTvDevice, new Border
            {
                Padding = new Thickness(14, 6, 14, 6),
                CornerRadius = new CornerRadius(10),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(selected ? Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                Child = new TextBlock { Text = text, FontSize = 20, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[selected ? "VaultTextBrush" : "VaultMutedBrush"] },
            }));
        }
        TvDevicesList.Visibility = devices.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        PhoneHint.Text = devices.Count == 0 ? CloseHint : "Up and Down (or a click) pick a device, X removes it. " + CloseHint;
    }

    private const string CloseHint = "B or A closes this (Esc or Enter on a keyboard, or a click outside).";

    /// <summary>A click on a paired device (phase 123): picks it, as Up and Down do.</summary>
    private void PickTvDevice(int index)
    {
        if (_tv is not { IsRunning: true } tv || index >= tv.Pairing.Devices.Count)
            return;
        if (index != _tvDeviceIndex)
            _tvRemoveArmed = null;
        _tvDeviceIndex = index;
        UpdateTvCode();
    }

    private static string SeenText(DateTime utc)
    {
        TimeSpan ago = DateTime.UtcNow - utc;
        return ago < TimeSpan.FromHours(1) ? "this hour"
            : utc.ToLocalTime().Date == DateTime.Today ? "today"
            : utc.ToLocalTime().Date == DateTime.Today.AddDays(-1) ? "yesterday"
            : utc.ToLocalTime().ToString("d MMM yyyy");
    }

    /// <summary>Up, Down and X on the phone panel: pick a paired device and remove it (X twice).</summary>
    private void HandleTvDevices(NavCommand command)
    {
        if (_tv is not { IsRunning: true } tv)
            return;
        IReadOnlyList<Vault.Master.TvDevice> devices = tv.Pairing.Devices;
        if (devices.Count == 0)
            return;
        switch (command)
        {
            case NavCommand.Up:
                _tvDeviceIndex = Math.Max(0, _tvDeviceIndex - 1);
                _tvRemoveArmed = null;
                break;
            case NavCommand.Down:
                _tvDeviceIndex = Math.Min(devices.Count - 1, _tvDeviceIndex + 1);
                _tvRemoveArmed = null;
                break;
            case NavCommand.X:
                Vault.Master.TvDevice device = devices[Math.Clamp(_tvDeviceIndex, 0, devices.Count - 1)];
                if (_tvRemoveArmed == device.Id)
                {
                    _tvRemoveArmed = null;
                    if (tv.Pairing.Remove(device.Id))
                        ShowToast($"Removed {device.Name}: it must pair again to play");
                }
                else
                {
                    _tvRemoveArmed = device.Id;
                }
                break;
            default:
                return;
        }
        UpdateTvCode();
    }

    /// <summary>Master mode: the gold "B ALL VAULTS" pill shows on a wing's home page, the way back to the hub.</summary>
    private void UpdateMasterPill(object? page)
    {
        bool show = App.IsMaster && page is HomePage;
        if (show)
        {
            MasterPill.Visibility = Visibility.Visible;
            DispatcherQueue.TryEnqueue(() => MasterPill.Opacity = 1);
        }
        else
        {
            MasterPill.Opacity = 0;
            MasterPill.Visibility = Visibility.Collapsed;
        }
    }

    private const int CurtainFadeMs = 380;
    private bool _entering;

    /// <summary>
    /// Master mode: a drive came or went. Says which vaults came online or went offline; when the open wing's drive was
    /// pulled out, leaves the wing (and the player) for the hub, since nothing on it can be read any more.
    /// </summary>
    private void OnDrivesChanged(Vault.Master.DriveChange change)
    {
        if (!change.Any)
            return;
        var parts = new List<string>();
        if (change.CameOnline.Count > 0)
            parts.Add($"{Names(change.CameOnline)} {(change.CameOnline.Count == 1 ? "is" : "are")} online");
        if (change.WentOffline.Count > 0)
            parts.Add($"{Names(change.WentOffline)} went offline");
        string message = string.Join(" · ", parts) + ".";

        if (OpenWingId is { } wing && change.WentOffline.Any(v => v.Id == wing) && Pages.Content is not MasterHubPage and not MasterSearchPage)
        {
            ReturnToHub();
            message += App.Master is { IsClient: true } client
                ? client.Remote is { Reachable: true }
                    ? $" Its drive was unplugged on {Vault.Master.MasterWords.ServerName(client)}, so its wing was closed."
                    : $" {Vault.Master.MasterWords.ServerName(client)} stopped answering, so its wing was closed."
                : " Its drive was removed, so its wing was closed.";
        }
        ShowToast(message);

        static string Names(IReadOnlyList<Vault.Master.MasterVault> vaults) =>
            vaults.Count <= 2 ? string.Join(" and ", vaults.Select(v => v.Name)) : $"{vaults[0].Name} and {vaults.Count - 1} more";
    }

    private GuideMenuModel? _guide;
    private SunshineStream.State _stream;
    private bool _screenPoweredOff;

    private IntPtr Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);

    /// <summary>
    /// Opens the Guide menu over the page (Phase 109). In the player the film pauses. During a Sunshine stream (or when
    /// Sunshine runs and its log can't be read), "Turn off the screen" only blacks out the app, so the stream goes on.
    /// </summary>
    private void OpenGuide()
    {
        if (Pages.Content is PlayerPage player)
            player.PauseForMenu();
        _stream = ScreenPower.Stream();
        bool streaming = _stream is SunshineStream.State.Streaming or SunshineStream.State.Unknown;
        bool hub = App.IsMaster && Pages.Content is not MasterHubPage && Pages.BackStack.Any(e => e.SourcePageType == typeof(MasterHubPage));
        _guide = new GuideMenuModel(hub, screenOff: true, streaming ? "Black screen (the stream stays on)" : "Turn off the screen");
        GuidePanel.Visibility = Visibility.Visible;
        RenderGuide();
    }

    private void CloseGuide()
    {
        GuidePanel.Visibility = Visibility.Collapsed;
        _guide = null;
        _vaultMenu = null;
        _vaultMenuPage = null;
    }

    private VaultMenuModel? _vaultMenu;
    private HomePage? _vaultMenuPage;

    /// <summary>The vault menu (Phase 114): Menu on a vault's home page, in the same panel as the Guide menu.</summary>
    public void ShowVaultMenu(HomePage page)
    {
        _guide = null;
        _vaultMenuPage = page;
        _vaultMenu = page.CreateMenu();
        GuidePanel.Visibility = Visibility.Visible;
        RenderVaultMenu();
    }

    private void HandleVaultMenu(NavCommand command)
    {
        if (_vaultMenu is { } menu)
            DoVaultMenu(menu.Apply(command));
    }

    /// <summary>A click on a vault menu row (phase 123).</summary>
    private void PickVaultMenu(int index)
    {
        if (_vaultMenu is { } menu)
            DoVaultMenu(menu.Pick(index));
    }

    private void DoVaultMenu(VaultMenuAction action)
    {
        if (_vaultMenu is not { } menu || _vaultMenuPage is not { } page)
            return;
        switch (action)
        {
            case VaultMenuAction.Close:
                CloseGuide();
                return;
            case VaultMenuAction.Timeline or VaultMenuAction.Customize:
                CloseGuide();
                page.ApplyMenu(action, menu);
                return;
            case VaultMenuAction.Phone:
                CloseGuide();
                ShowPhonePanel();
                return;
            case VaultMenuAction.Order or VaultMenuAction.Show or VaultMenuAction.View:
                page.ApplyMenu(action, menu);
                break;
        }
        RenderVaultMenu();
    }

    private void RenderVaultMenu()
    {
        if (_vaultMenu is not { } menu)
            return;
        var lines = menu.Items.Select((item, i) => (
            item.Value is { } value ? $"{item.Label}   ◀  {value}  ▶" : item.Note is { } note ? $"{item.Label} · {note}" : item.Label,
            i == menu.Index,
            !item.Enabled)).ToList();
        RenderMenu(App.Session.Catalog is not null ? VaultTitle() : "THIS VAULT", null, null, lines,
            "Ⓐ select   Ⓑ close   ◀ ▶ change\nGuide, or View and Menu held together, opens the Guide menu.\n" +
            "Keyboard: Enter, Esc, arrows, F1 for the Guide menu. Mouse: click a line; click outside to close.", PickVaultMenu);

        static string VaultTitle() =>
            (App.Session.Name is { Length: > 0 } name ? name : "This vault").ToUpperInvariant();
    }

    private void HandleGuide(NavCommand command)
    {
        if (_guide is { } guide)
            DoGuide(guide.Apply(command));
    }

    /// <summary>A click on a Guide menu row (phase 123).</summary>
    private void PickGuide(int index)
    {
        if (_guide is { } guide)
            DoGuide(guide.Pick(index));
    }

    private void DoGuide((GuideAction Action, int VolumeDelta) result)
    {
        if (_guide is null)
            return;
        var (action, delta) = result;
        switch (action)
        {
            case GuideAction.Close:
                CloseGuide();
                return;
            case GuideAction.Volume when SystemVolume.Get() is { } now:
                SystemVolume.Set(GuideMenuModel.Step(now.Muted ? 0 : now.Volume, delta));
                break;
            case GuideAction.Mute when SystemVolume.Get() is { } now:
                SystemVolume.SetMute(!now.Muted);
                break;
            case GuideAction.Hub:
                CloseGuide();
                ReturnToHub();
                return;
            case GuideAction.Phone:
                CloseGuide();
                ShowPhonePanel();
                return;
            case GuideAction.ScreenOff:
                CloseGuide();
                BlackScreen.Visibility = Visibility.Visible;
                _screenPoweredOff = _stream is SunshineStream.State.None or SunshineStream.State.Idle;
                if (_screenPoweredOff)
                    ScreenPower.Off(Hwnd);
                return;
            case GuideAction.Exit:
                Close();
                return;
        }
        RenderGuide();
    }

    private void WakeScreen()
    {
        BlackScreen.Visibility = Visibility.Collapsed;
        if (_screenPoweredOff)
            ScreenPower.On(Hwnd);
        _screenPoweredOff = false;
    }

    /// <summary>Draws the Guide menu's rows, header and hints from the model.</summary>
    private void RenderGuide()
    {
        if (_guide is null)
            return;
        var volume = SystemVolume.Get();
        var lines = _guide.Items.Select((item, i) => (item.Action switch
        {
            GuideAction.Volume => volume is { } v ? $"Volume   ◀  {(v.Muted ? "muted" : v.Volume.ToString())}  ▶" : "Volume (no sound device)",
            GuideAction.Mute => volume is { Muted: true } ? "Unmute" : "Mute",
            GuideAction.Exit when _guide.ExitArmed => _tv is { IsRunning: true }
                ? "Press A (or click) again to exit. The Vault TV server stops too."
                : "Press A (or click) again to exit.",
            _ => item.Label,
        }, i == _guide.Index, false)).ToList();
        RenderMenu("THE MOVIE VAULT", DateTime.Now.ToString("t", System.Globalization.CultureInfo.CurrentCulture),
            GuideMenuModel.BatteryText(XInput.BatteryLevel()), lines,
            "Ⓐ select   Ⓑ close   ◀ ▶ volume\nGuide, or View and Menu held together, opens this menu.\n" +
            "Keyboard: F1 opens it, Enter, Esc, arrows. Mouse: click a line; click outside to close.", PickGuide);
    }

    /// <summary>
    /// Draws the shared menu panel: a title, an optional clock and line under it, the rows (the selected one lit, a
    /// dimmed one greyed) and the button hints. Both menus use it, so they look alike.
    /// </summary>
    /// <param name="pick">A click on a row (phase 123): its index.</param>
    private void RenderMenu(string title, string? clock, string? sub, IReadOnlyList<(string Text, bool Selected, bool Dim)> lines, string hint,
        Action<int> pick)
    {
        GuideTitle.Text = title;
        GuideClock.Text = clock ?? "";
        GuideBattery.Text = sub ?? "";
        GuideBattery.Visibility = sub is null ? Visibility.Collapsed : Visibility.Visible;
        GuideRows.Children.Clear();
        for (int i = 0; i < lines.Count; i++)
        {
            var (text, selected, dim) = lines[i];
            GuideRows.Children.Add(ClickableRow(text, i, pick, new Border
            {
                Padding = new Thickness(24, 14, 24, 14),
                CornerRadius = new CornerRadius(16),
                BorderThickness = new Thickness(2),
                BorderBrush = selected ? (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["VaultGlowBrush"] : null,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(selected ? Windows.UI.Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF) : Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                Opacity = dim ? 0.45 : 1,
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 26,
                    FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                    Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[selected ? "VaultTextBrush" : "VaultMutedBrush"],
                    TextWrapping = TextWrapping.WrapWholeWords,
                },
            }));
        }
        GuideHint.Text = hint;
    }

    /// <summary>
    /// A panel row the mouse can click (phase 123): a button that never takes focus, named for UI Automation. The click
    /// is posted, so the rows can be rebuilt by it.
    /// </summary>
    private Button ClickableRow(string name, int index, Action<int> pick, UIElement content)
    {
        var button = new Button { Style = (Style)Application.Current.Resources["VaultRowButtonStyle"], Content = content };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) => DispatchQueueMouse(() => pick(index));
        return button;
    }

    /// <summary>Master mode: back to the hub (or the search page the wing was opened from), dropping the wing's pages.</summary>
    private void ReturnToHub()
    {
        int keep = -1;
        for (int i = Pages.BackStack.Count - 1; i >= 0; i--)
        {
            if (Pages.BackStack[i].SourcePageType == typeof(MasterHubPage) || Pages.BackStack[i].SourcePageType == typeof(MasterSearchPage))
            {
                keep = i;
                break;
            }
        }
        if (keep < 0)
            return;
        while (Pages.BackStack.Count > keep + 1)
            Pages.BackStack.RemoveAt(Pages.BackStack.Count - 1);
        Pages.GoBack(new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromLeft });
    }

    /// <summary>
    /// Master mode: opens a vault's wing. Its session (packs, themes, timeline, intros) becomes the one every page
    /// reads, and its own home page is shown; B on that page comes back to the hub. With <paramref name="title"/> the
    /// wing opens straight on that title (a Tonight tile).
    /// </summary>
    public async Task EnterVaultAsync(Vault.Master.MasterVault vault, TitleRef? title = null)
    {
        if (!vault.Online || (vault.Paths is null && !vault.IsRemote) || _entering)
            return;
        _entering = true;
        try
        {
            bool reduceMotion = App.Master?.Settings.ReduceMotion == true;
            var shown = System.Diagnostics.Stopwatch.StartNew();
            await ShowCurtainAsync(vault, reduceMotion);
            // A client's wing comes from the server: its catalog, its files and its pictures.
            var session = vault.IsRemote ? VaultSession.ForRemote(App.Master!, vault) : new VaultSession(vault.Paths!);
            ArtCache.Remote = vault.IsRemote ? App.Master!.Remote : null;
            ArtCache.ClearMemory();
            await session.LoadAsync();
            if (session.LoadError is { } error)
            {
                await HideCurtainAsync();
                ShowToast($"{vault.Name}: {error}");
                return;
            }
            // Long enough to read the name, however fast the wing loaded.
            int rest = (reduceMotion ? 350 : 1100) - (int)shown.ElapsedMilliseconds;
            if (rest > 0)
                await Task.Delay(rest);
            App.UseSession(session);
            OpenWingId = vault.Id;
            Navigate(typeof(HomePage), null, slide: false);
            if (title is not null)
                Navigate(typeof(TitlePage), title, slide: false);
            await HideCurtainAsync();
            if (session.IsRemote)
            {
                // Pictures for next time, in the background: posters and logos first, then the rest.
                if (session.Catalog is { } remoteCatalog && App.Master!.Remote is { } remote)
                    _ = Task.Run(async () =>
                    {
                        await remote.FetchImagesAsync(remoteCatalog, Vault.Master.RemoteMaster.ImageKinds.Posters | Vault.Master.RemoteMaster.ImageKinds.Logos);
                        await remote.FetchImagesAsync(remoteCatalog, Vault.Master.RemoteMaster.ImageKinds.Stills | Vault.Master.RemoteMaster.ImageKinds.Backdrops);
                    });
                return;
            }
            _ = session.DetectIntrosAsync();
            if (session.Catalog is { } catalog)
                _ = ArtCache.WarmAsync(catalog);
        }
        finally
        {
            _entering = false;
        }
    }

    /// <summary>Raises the wing curtain: the vault's backdrop settling from a slight zoom behind its name.</summary>
    private async Task ShowCurtainAsync(Vault.Master.MasterVault vault, bool reduceMotion)
    {
        Vault.Master.MasterLibrary master = App.Master!;
        int wing = Math.Max(0, master.Vaults.ToList().FindIndex(v => v.Id == vault.Id)) + 1;
        CurtainEyebrow.Text = $"ENTERING WING {Marquee.Roman(wing)} · {Vault.Master.MasterWords.Where(master, vault)}";
        CurtainTitle.Text = vault.Name.ToUpperInvariant();
        string? art = vault.Snapshot.Backdrop is { } relative ? master.Paths.ArtPath(relative) : null;
        CurtainArt.Source = art is not null && File.Exists(art) ? new BitmapImage(new Uri(art)) { DecodePixelWidth = 1920 } : null;

        CurtainArtScale.ScaleX = CurtainArtScale.ScaleY = reduceMotion ? 1 : 1.08;
        CurtainRule.Width = reduceMotion ? 420 : 0;
        WingCurtain.Opacity = 0;
        WingCurtain.Visibility = Visibility.Visible;
        await Task.Yield();
        WingCurtain.Opacity = 1;
        if (!reduceMotion)
        {
            var ease = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut };
            var story = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            foreach (string property in new[] { "ScaleX", "ScaleY" })
            {
                var zoom = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation { To = 1, Duration = TimeSpan.FromMilliseconds(1400), EasingFunction = ease };
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(zoom, CurtainArtScale);
                Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(zoom, property);
                story.Children.Add(zoom);
            }
            var rule = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                To = 420,
                Duration = TimeSpan.FromMilliseconds(900),
                EasingFunction = ease,
                EnableDependentAnimation = true,
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(rule, CurtainRule);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(rule, "Width");
            story.Children.Add(rule);
            story.Begin();
        }
        await Task.Delay(CurtainFadeMs);
    }

    private async Task HideCurtainAsync()
    {
        WingCurtain.Opacity = 0;
        await Task.Delay(CurtainFadeMs);
        WingCurtain.Visibility = Visibility.Collapsed;
        CurtainArt.Source = null;
    }

    private async Task OpenVaultAsync()
    {
        if (App.IsMaster)
        {
            await OpenMasterAsync();
            return;
        }
        await App.Session.LoadAsync();
        if (App.Session.LoadError is { } error)
        {
            SplashStatus.Text = $"{error}\nPut a pack folder (with its pack.json) in {App.Session.Paths.PacksDir} and start again.";
            return;
        }
        Splash.Visibility = Visibility.Collapsed;
        Pages.Navigate(typeof(HomePage));

        // Once switched on, the phone remote starts with the app.
        if (App.Session.Config.PhoneRemote)
            _phone.Start(App.Session.Config.PhoneRemotePort);

        _incoming = new IncomingWatcher(App.Session, DispatcherQueue);
        _incoming.Ingested += OnIngested;
        _incoming.Start();
        _ = App.Session.DetectIntrosAsync();
        if (App.Session.Catalog is { } catalog)
            _ = ArtCache.WarmAsync(catalog);
    }

    /// <summary>New files were filed (or refused): say so, and redraw the home screen if it is showing.</summary>
    private void OnIngested(IReadOnlyList<Vault.Packs.IngestResult> results)
    {
        var moved = results.Where(r => r.Status == Vault.Packs.IngestStatus.Moved).ToList();
        var problems = results.Where(r => r.Status != Vault.Packs.IngestStatus.Moved).ToList();
        string message = moved.Count switch
        {
            0 => "",
            1 => moved[0].Message,
            _ => $"Added {moved.Count} files to the vault.",
        };
        if (problems.Count > 0)
            message += (message.Length > 0 ? "  " : "") + $"Couldn't file {Path.GetFileName(problems[0].Source)}: {problems[0].Message}"
                + (problems.Count > 1 ? $" (+{problems.Count - 1} more)" : "");
        ShowToast(message);
        if (Pages.Content is HomePage home)
            home.RefreshIfChanged();
        if (moved.Count > 0)
            _ = App.Session.DetectIntrosAsync();
        if (App.Session.Catalog is { } catalog)
            _ = ArtCache.WarmAsync(catalog);
    }

    /// <summary>Starts the phone remote if needed (and remembers it is on) and shows the QR code to scan.</summary>
    public async void ShowPhonePanel()
    {
        // In master mode the setting is the master's (master.json), not the open wing's.
        Vault.Master.MasterSettings? master = App.Master?.Settings;
        if (_phone.Start(master?.PhoneRemotePort ?? App.Session.Config.PhoneRemotePort) is { } error)
        {
            ShowToast(error);
            return;
        }
        if (master is { PhoneRemote: false })
        {
            master.PhoneRemote = true;
            App.Master!.SaveSettings();
        }
        else if (master is null && !App.Session.Config.PhoneRemote)
        {
            App.Session.Config.PhoneRemote = true;
            App.Session.SaveConfig();
        }
        PhoneQr.Source = null;
        if (_phone.Link is not { } link)
        {
            PhoneText.Text = "This PC is not on a network. Connect it to the same Wi-Fi as your phone, then open this again.";
            PhoneLink.Text = "";
        }
        else
        {
            PhoneText.Text = "Your phone must be on the same Wi-Fi as this PC. The link opens a remote in the phone's browser; " +
                "nothing to install. It changes each time the app starts.";
            PhoneLink.Text = link;
            PhoneQr.Source = await QrImageAsync(link);
        }
        UpdateTvCode();
        PhonePanel.Visibility = Visibility.Visible;
    }

    private static async Task<BitmapImage> QrImageAsync(string text)
    {
        using var data = new QRCoder.QRCodeGenerator().CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M);
        byte[] png = new QRCoder.PngByteQRCode(data).GetGraphic(12, [0x09, 0x0B, 0x12], [0xFF, 0xFF, 0xFF], drawQuietZones: false);
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(png.AsBuffer());
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e) => e.Handled = HandleKey(e.Key);

    /// <summary>One key press (also the test pipe's "key"): typing on a page that takes it, else a command. True when used.</summary>
    private bool HandleKey(VirtualKey key)
    {
        if (Pages.Content is ITextEntryPage { TakesTyping: true } entry && Splash.Visibility == Visibility.Collapsed
            && GuidePanel.Visibility == Visibility.Collapsed && PhonePanel.Visibility == Visibility.Collapsed && TypedText(key) is { } typed)
        {
            if (typed == "")
            {
                if (!entry.Backspace())
                    Dispatch(NavCommand.Back);
            }
            else
            {
                entry.TypeText(typed);
            }
            return true;
        }
        NavCommand? command = KeyCommand(key);
        // Gamepad keys are already handled by GamepadInput; swallow them so XAML does not move focus on its own.
        if (key is >= VirtualKey.GamepadA and <= VirtualKey.GamepadRightThumbstickLeft)
            return true;
        if (command is not { } c)
            return false;
        Dispatch(c);
        return true;
    }

    /// <summary>
    /// The keyboard's commands: arrows, Enter or Space (A), Esc or Backspace (B), Page Up and Down, F11 (View), F1 (the
    /// Guide menu) and F2 or the Application key (Menu), X and Y (phase 123: F1, F2, X and Y are new).
    /// </summary>
    private static NavCommand? KeyCommand(VirtualKey key) => key switch
    {
        VirtualKey.Up or VirtualKey.GamepadDPadUp => NavCommand.Up,
        VirtualKey.Down or VirtualKey.GamepadDPadDown => NavCommand.Down,
        VirtualKey.Left or VirtualKey.GamepadDPadLeft => NavCommand.Left,
        VirtualKey.Right or VirtualKey.GamepadDPadRight => NavCommand.Right,
        VirtualKey.Enter or VirtualKey.Space => NavCommand.Select,
        VirtualKey.Escape or VirtualKey.Back => NavCommand.Back,
        VirtualKey.PageUp => NavCommand.PageLeft,
        VirtualKey.PageDown => NavCommand.PageRight,
        VirtualKey.F11 => NavCommand.View,
        VirtualKey.F1 => NavCommand.Guide,
        VirtualKey.F2 or VirtualKey.Application => NavCommand.Menu,
        VirtualKey.X => NavCommand.X,
        VirtualKey.Y => NavCommand.Y,
        _ => null,
    };

    /// <summary>What a key types on a text-entry page: a letter, digit or space, an empty string for Backspace, else null.</summary>
    private static string? TypedText(VirtualKey key)
    {
        var modifiers = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            | Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu);
        if (modifiers.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            return null;
        return key switch
        {
            >= VirtualKey.A and <= VirtualKey.Z => ((char)key).ToString(),
            >= VirtualKey.Number0 and <= VirtualKey.Number9 => ((char)key).ToString(),
            >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => ((char)('0' + (key - VirtualKey.NumberPad0))).ToString(),
            VirtualKey.Space => " ",
            VirtualKey.Back => "",
            // For an address on the Connect page: "192.168.1.20:8766", "vault-pc".
            (VirtualKey)190 or VirtualKey.Decimal => ".",
            (VirtualKey)189 or VirtualKey.Subtract => "-",
            (VirtualKey)186 when Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) => ":",
            _ => null,
        };
    }

    /// <summary>Scales the 1080-tall stage to fill the window height; its width follows the window's aspect ratio.</summary>
    private void FitStage()
    {
        double width = Root.ActualWidth, height = Root.ActualHeight;
        if (width <= 0 || height <= 0)
            return;
        double scale = height / ReferenceHeight;
        StageScale.ScaleX = StageScale.ScaleY = scale;
        Stage.Width = width / scale;
        Stage.Height = ReferenceHeight;
    }

    private void PlaceWindow()
    {
        if (App.Options.Window is { } rect)
            AppWindow.MoveAndResize(rect);
        else if (AppWindow.Presenter is OverlappedPresenter overlapped)
            overlapped.Maximize();
        if (App.Options.FullScreen && !App.Options.Minimized)
            AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
    }

    /// <summary>
    /// The server removed this computer: no more starting at sign-in, and the pair-again page at once (phase 121),
    /// unless it is already shown or something plays.
    /// </summary>
    private void ShowPairAgainIfRemoved(Vault.Master.MasterLibrary master)
    {
        if (master.Remote is not { Unpaired: true })
            return;
        ClientStartup.Disable();
        if (Pages.Content is not (ConnectPage or PlayerPage))
            Navigate(typeof(ConnectPage), ConnectPage.PairAgain);
    }

    private void ToggleFullScreen() =>
        AppWindow.SetPresenter(AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen
            ? AppWindowPresenterKind.Overlapped
            : AppWindowPresenterKind.FullScreen);

    private async Task<string> HandleTestCommandAsync(string line)
    {
        string[] parts = line.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        switch (parts.ElementAtOrDefault(0))
        {
            case "nav" when parts.Length == 2 && Enum.TryParse(parts[1], ignoreCase: true, out NavCommand command):
                Dispatch(command);
                return "ok";
            case "key" when parts.Length == 2 && Enum.TryParse(parts[1], ignoreCase: true, out VirtualKey key):
                return HandleKey(key) ? "ok" : "ignored";
            case "pointer" when parts.Length == 2:
                // Phase 123: what the mouse's events call, without the real mouse (buttons and rows: UI Automation).
                switch (parts[1])
                {
                    case "move": ShowMouseButtons(true); break;
                    case "right": DispatchFromMouse(NavCommand.Menu); break;
                    case "back": DispatchFromMouse(NavCommand.Back); break;
                    case "outside": DispatchQueueMouse(ClosePanelByClick); break;
                    case "pill" when MasterPill.Visibility == Visibility.Visible: DispatchFromMouse(NavCommand.Back); break;
                    default: return "error pointer move|right|back|outside|pill";
                }
                await Task.Delay(50);
                return "ok";
            case "state":
                return JsonSerializer.Serialize(new
                {
                    ready = Splash.Visibility == Visibility.Collapsed,
                    splash = SplashStatus.Text,
                    page = Pages.Content?.GetType().Name,
                    root = App.Session.Paths.Root,
                    master = App.Master is { } m ? new
                    {
                        vaults = m.Vaults.Count,
                        online = m.Vaults.Count(v => v.Online),
                        wing = OpenWingId,
                        offline = m.Vaults.Where(v => !v.Online).Select(v => v.Name).ToArray(),
                        client = m.Remote is { } r ? new { server = r.Server.Name, address = r.Server.Address, reachable = r.Reachable, unpaired = r.Unpaired, pending = r.Pending().Count } : null,
                        status = Vault.Master.MasterWords.Status(m, false),
                    } : null,
                    remoteWing = App.Session.IsRemote,
                    focus = (Pages.Content as INavPage)?.Describe(),
                    canGoBack = Pages.CanGoBack,
                    window = new { AppWindow.Size.Width, AppWindow.Size.Height, x = AppWindow.Position.X, y = AppWindow.Position.Y },
                    stage = new { Stage.Width, Stage.Height, scale = StageScale.ScaleX },
                    controllers = _gamepad.ControllerCount,
                    controllerInput = _gamepad.Enabled,
                    guide = _guide is { } g ? new { items = g.Items.Select(i => i.Label).ToArray(), index = g.Index, armed = g.ExitArmed } : null,
                    vaultMenu = _vaultMenu is { } vm ? new { items = vm.Items.Select(i => i.Value is null ? i.Label : $"{i.Label}: {i.Value}").ToArray(), index = vm.Index } : null,
                    blackScreen = BlackScreen.Visibility == Visibility.Visible,
                    mouseButtons = MouseButtons.Visibility == Visibility.Visible,
                    panel = GuidePanel.Visibility == Visibility.Visible ? "menu" : PhonePanel.Visibility == Visibility.Visible ? "phone" : null,
                    stream = ScreenPower.Stream().ToString(),
                    phone = PhonePanel.Visibility == Visibility.Visible ? PhoneLink.Text : (_phone.IsRunning ? "running" : "off"),
                    tv = _tv is { IsRunning: true } tvServer ? new
                    {
                        port = tvServer.Port,
                        code = tvServer.Pairing.Code,
                        paired = tvServer.Pairing.DeviceCount,
                        devices = tvServer.Pairing.Devices.Select(d => $"{d.Name} ({d.Kind})").ToArray(),
                        deviceIndex = _tvDeviceIndex,
                        removeArmed = _tvRemoveArmed is not null,
                        hls = tvServer.Hls.Count,
                    } : null,
                    toast = ToastText.Text,
                });
            case "shot" when parts.Length == 2:
                await SaveScreenshotAsync(parts[1]);
                return "ok";
            case "shotmap" when parts.Length == 2:
                // The whole timeline map, scrolled-off parts included, at a quarter of its size.
                if (Pages.Content is not Pages.TimelinePage timeline)
                    return "error not on the timeline";
                await SaveScreenshotAsync(parts[1], timeline.MapElement, 0.25);
                return "ok";
            case "scrub" when parts.Length == 2:
                return Pages.Content is Pages.PlayerPage player ? player.ScrubTest(parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)) : "error not in the player";
            case "mouse" when parts.Length == 2:
                return Pages.Content is HomePage home ? home.MouseTest(parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries)) : "error not on home";
            case "type" when parts.Length == 2:
                if (Pages.Content is not ITextEntryPage)
                    return "error this page takes no typing";
                foreach (char c in parts[1])
                {
                    // Like real key presses: each goes to the page shown now (a key on the hub opens search).
                    if (Pages.Content is ITextEntryPage typing)
                        typing.TypeText(c == '_' ? " " : c.ToString());
                }
                return "ok";
            case "phone":
                ShowPhonePanel();
                return "ok";
            case "quit":
                Close();
                return "ok";
            default:
                return "error unknown command";
        }
    }

    private async Task SaveScreenshotAsync(string path, UIElement? element = null, double scale = 1)
    {
        var bitmap = new RenderTargetBitmap();
        if (element is FrameworkElement fe && scale != 1)
            await bitmap.RenderAsync(fe, (int)(fe.ActualWidth * scale), (int)(fe.ActualHeight * scale));
        else
            await bitmap.RenderAsync(element ?? Root);
        IBuffer pixels = await bitmap.GetPixelsAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var stream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels.ToArray());
        await encoder.FlushAsync();
        stream.Seek(0);
        byte[] bytes = new byte[stream.Size];
        await stream.ReadAsync(bytes.AsBuffer(), (uint)stream.Size, InputStreamOptions.None);
        await File.WriteAllBytesAsync(path, bytes);
    }
}
