using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TclRemote;

public partial class MainWindow : Window
{
    private const double RemoteWidth = 382;
    private const double RemoteHeight = 742;
    private const double ShortcutRowHeight = 48;
    private const int ShortcutsPerRow = 3;
    private const int BaseShortcutRows = 2;
    private const double ScreenMargin = 6;

    private static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "tv-address.txt");
    private static readonly Brush ConnectedColor = new SolidColorBrush(Color.FromRgb(115, 214, 144));
    private static readonly Brush WaitingColor = new SolidColorBrush(Color.FromRgb(232, 179, 107));
    private readonly CancellationTokenSource closed = new();
    private readonly SemaphoreSlim connection = new(1, 1);
    private readonly DispatcherTimer retry = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly HashSet<string> uninstallingPackages = new(StringComparer.Ordinal);
    private AdbClient? adb;
    private string? connectedEndpoint;
    private string[] pinnedPackages = AppPins.Load();
    private TvAppEntry[] installedApps = [];
    private int installedAppsRevision;
    private int shortcutRows = BaseShortcutRows;
    private int? shortcutRowsWhenCatalogOpened;
    private bool searching;
    private bool refreshingApps;
    private int queuedCommands;

    public MainWindow()
    {
        InitializeComponent();
        SetInstalledApps(TvApp.InitialPackages);
        retry.Tick += async (_, _) => await SearchAsync();
        noticeTimer.Tick += (_, _) => ClearNotice();
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        FitWindowToScreen();
        await SearchAsync();
    }

    private void FitWindowToScreen()
    {
        if (!IsLoaded)
            return;

        var area = MonitorWorkArea.For(this);
        var rows = shortcutRowsWhenCatalogOpened ?? shortcutRows;
        var preferredHeight = RemoteHeight + (rows - BaseShortcutRows) * ShortcutRowHeight;
        var availableWidth = area.Width - ScreenMargin * 2;
        var availableHeight = area.Height - ScreenMargin * 2;
        var width = Math.Min(RemoteWidth, availableWidth);
        var height = Math.Min(preferredHeight, availableHeight);
        var left = double.IsFinite(Left) ? Left + (Width - width) / 2 : area.Left + (area.Width - width) / 2;
        var top = double.IsFinite(Top) ? Top : area.Top + (area.Height - height) / 2;
        var minLeft = area.Left + ScreenMargin;
        var minTop = area.Top + ScreenMargin;

        Width = width;
        Height = height;
        Left = Math.Clamp(left, minLeft, minLeft + (availableWidth - width));
        Top = Math.Clamp(top, minTop, minTop + (availableHeight - height));
    }

    private void WindowClosed(object? sender, EventArgs e)
    {
        closed.Cancel();
        retry.Stop();
        noticeTimer.Stop();
        DisposeTrayIcon();
    }

    private void TitleBarDragged(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1 && e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
            FitWindowToScreen();
        }
    }

    private void MinimizeClicked(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void CloseClicked(object sender, RoutedEventArgs e) => Close();

    private async void SearchClicked(object sender, RoutedEventArgs e) => await SearchAsync();

    private async Task SearchAsync()
    {
        if (searching || connectedEndpoint is not null || closed.IsCancellationRequested)
            return;

        searching = true;
        retry.Stop();
        TelevisionPicker.Visibility = Visibility.Collapsed;
        UpdateStatus("Ищем телевизор…", "Поиск TCL в локальной сети.", connected: false);
        var acquired = false;
        try
        {
            await connection.WaitAsync(closed.Token);
            acquired = true;
            adb ??= AdbClient.Find();
            var result = await adb.FindTelevisionsAsync(ReadAddress(), closed.Token);
            if (closed.IsCancellationRequested)
                return;

            if (result.Devices.Length == 1)
            {
                UseTelevision(result.Devices[0]);
            }
            else if (result.Devices.Length > 1)
            {
                TelevisionChoices.ItemsSource = result.Devices;
                TelevisionPicker.Visibility = Visibility.Visible;
                UpdateStatus("Выберите телевизор", "В сети доступны несколько TCL.", connected: false);
            }
            else if (result.NeedsAuthorization)
            {
                const string message = "Подтвердите запрос «Разрешить отладку» на телевизоре.";
                UpdateStatus("Разрешите отладку", message, connected: false);
                ShowNotice(message);
            }
            else
            {
                UpdateStatus("ТВ не найден", "Проверьте питание телевизора и сетевую отладку. Нажмите, чтобы повторить поиск.", connected: false);
            }
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException or NetworkInformationException)
        {
            UpdateStatus("Поиск недоступен", error.Message, connected: false);
            ShowNotice(error.Message);
        }
        finally
        {
            if (acquired)
                connection.Release();
            searching = false;
            if (connectedEndpoint is null && TelevisionPicker.Visibility != Visibility.Visible && !closed.IsCancellationRequested)
                retry.Start();
        }
    }

    private void ChooseTvClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Television television })
            UseTelevision(television);
    }

    private void UseTelevision(Television television)
    {
        connectedEndpoint = television.Endpoint;
        SaveAddress(television.Endpoint);
        TelevisionPicker.Visibility = Visibility.Collapsed;
        ClearNotice();
        UpdateStatus("Подключён", television.Name, connected: true);
        RemotePanel.IsEnabled = true;
        Keyboard.Focus(OkButton);
        _ = RefreshInstalledAppsAsync();
    }

    private async void RemoteKeyClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not ButtonBase { Tag: string value } || !Enum.TryParse<RemoteKey>(value, out var key))
            return;

        if (sender is RemoteRepeatButton { IsRepeating: true } && (!IsActive || queuedCommands > 0))
            return;

        await SendAsync(key);
    }

    private async void OpenAppClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TvApp app })
            return;

        await DispatchAsync(async (client, endpoint, token) =>
        {
            if (await client.OpenAppAsync(endpoint, app.Package, token))
                CloseOverlay();
            else
            {
                ShowNotice($"Приложение «{app.Name}» недоступно на телевизоре.");
                _ = RefreshInstalledAppsAsync();
            }
        });
    }

    private async Task RefreshInstalledAppsAsync()
    {
        var endpoint = connectedEndpoint;
        if (adb is null || endpoint is null || refreshingApps || closed.IsCancellationRequested)
            return;

        refreshingApps = true;
        var revision = installedAppsRevision;
        try
        {
            var packages = adb.GetLaunchablePackagesAsync(endpoint, closed.Token);
            var systemPackages = adb.GetSystemPackagesAsync(endpoint, closed.Token);
            var userPackages = adb.GetUserPackagesAsync(endpoint, closed.Token);
            await Task.WhenAll(packages, systemPackages, userPackages);
            if (!closed.IsCancellationRequested && connectedEndpoint == endpoint && revision == installedAppsRevision)
                SetInstalledApps(await packages, await systemPackages, await userPackages);
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException)
        {
            if (connectedEndpoint == endpoint && revision == installedAppsRevision && AppList.Visibility == Visibility.Visible)
                ShowNotice("Не удалось обновить список приложений с телевизора.");
        }
        finally
        {
            refreshingApps = false;
        }
    }

    private void SetInstalledApps(IEnumerable<string> packages, IReadOnlySet<string>? systemPackages = null,
        IReadOnlySet<string>? userPackages = null)
    {
        var apps = packages.Select(package => TvApp.ForPackage(package, systemPackages?.Contains(package) == true))
            .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(app => app.Package, StringComparer.Ordinal).ToArray();
        if (apps.SequenceEqual(installedApps.Select(entry => entry.App)) &&
            installedApps.All(entry => entry.IsUserInstalled == (userPackages?.Contains(entry.App.Package) == true)))
            return;

        installedApps = apps.Select(app => new TvAppEntry(app, pinnedPackages.Contains(app.Package),
            userPackages?.Contains(app.Package) == true, uninstallingPackages.Contains(app.Package))).ToArray();
        FilterApps();
        RefreshPinnedApps();
    }

    private void AppSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (AppListItems is not null)
            FilterApps();
    }

    private void FilterApps(bool resetScroll = true)
    {
        var query = AppSearch.Text.Trim();
        var groups = installedApps.Where(entry => entry.App.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || entry.App.Package.Contains(query, StringComparison.OrdinalIgnoreCase))
            .GroupBy(entry => entry.App.Category).OrderBy(group => group.Key)
            .Select(group => new TvAppGroup(group.Key, group.ToArray())).ToArray();
        AppListItems.ItemsSource = groups;
        NoMatchingApps.Visibility = groups.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (resetScroll)
            CatalogScroll.ScrollToTop();
    }

    private void RefreshPinnedApps()
    {
        var appsByPackage = installedApps.ToDictionary(entry => entry.App.Package, entry => entry.App, StringComparer.Ordinal);
        var shortcuts = pinnedPackages.Select(package => appsByPackage.GetValueOrDefault(package)).OfType<TvApp>().ToArray();
        PinnedAppItems.ItemsSource = shortcuts;
        EmptyPins.Visibility = shortcuts.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        shortcutRows = Math.Max(BaseShortcutRows, (shortcuts.Length + ShortcutsPerRow - 1) / ShortcutsPerRow);
        if (AppList.Visibility != Visibility.Visible)
            FitWindowToScreen();
    }

    private void TogglePinClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TvAppEntry entry })
            return;

        var package = entry.App.Package;
        var pinned = !entry.IsPinned;
        string[] updated = pinned ? [package, .. pinnedPackages] : pinnedPackages.Where(saved => saved != package).ToArray();
        if (!TrySavePins(updated))
        {
            ShowNotice("Не удалось сохранить закреплённые приложения.");
            return;
        }
        entry.SetPinned(pinned);
        RefreshPinnedApps();
    }

    private void UninstallButtonPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount > 1)
            e.Handled = true;
    }

    private async void UninstallAppClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TvAppEntry entry } || !entry.CanUninstall ||
            !uninstallingPackages.Add(entry.App.Package))
            return;

        var app = entry.App;
        entry.SetUninstalling(true);
        try
        {
            await DispatchAsync(async (client, endpoint, token) =>
            {
                if (!await client.UninstallAppAsync(endpoint, app.Package, token))
                {
                    ShowNotice($"Не удалось удалить «{app.Name}» с телевизора.");
                    return;
                }

                installedAppsRevision++;
                installedApps = installedApps.Where(item => item.App.Package != app.Package).ToArray();
                var pinsSaved = !pinnedPackages.Contains(app.Package) ||
                    TrySavePins(pinnedPackages.Where(package => package != app.Package).ToArray());
                FilterApps(resetScroll: false);
                RefreshPinnedApps();
                ShowNotice(pinsSaved ? $"Приложение «{app.Name}» удалено."
                    : $"Приложение «{app.Name}» удалено. Не удалось сохранить список закреплений.");
            });
        }
        finally
        {
            uninstallingPackages.Remove(app.Package);
            installedApps.FirstOrDefault(item => item.App.Package == app.Package)?.SetUninstalling(false);
        }
    }

    private bool TrySavePins(string[] updated)
    {
        try
        {
            AppPins.Save(updated);
            pinnedPackages = updated;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async void EnableVpnClicked(object sender, RoutedEventArgs e) => await DispatchAsync(async (client, endpoint, token) =>
    {
        var requested = await client.EnableVpnAsync(endpoint, token);
        ShowNotice(requested ? "Команда подключения передана в INCY." : "INCY недоступен на телевизоре.");
    });

    private void OpenNumbersClicked(object sender, RoutedEventArgs e) => ShowOverlay(NumberPad, FirstDigit);

    private void OpenAppsClicked(object sender, RoutedEventArgs e)
    {
        AppSearch.Clear();
        CatalogScroll.ScrollToTop();
        shortcutRowsWhenCatalogOpened = shortcutRows;

        var reveal = new RectangleGeometry();
        AppList.Clip = reveal;
        AppList.IsHitTestVisible = false;
        ShowOverlay(AppList);
        AppList.UpdateLayout();

        var bounds = new Rect(AppList.RenderSize);
        reveal.Rect = bounds;
        var animation = new RectAnimation(
            new Rect(0, bounds.Height, bounds.Width, 0), bounds, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        };
        animation.Completed += (_, _) =>
        {
            if (closed.IsCancellationRequested || !ReferenceEquals(AppList.Clip, reveal))
                return;

            RemoteSurface.Visibility = Visibility.Collapsed;
            AppList.Clip = null;
            AppList.IsHitTestVisible = true;
            Keyboard.Focus(AppSearch);
        };
        reveal.BeginAnimation(RectangleGeometry.RectProperty, animation);
        _ = RefreshInstalledAppsAsync();
    }

    private void CloseOverlayClicked(object sender, RoutedEventArgs e) => CloseOverlay();

    private void ShowOverlay(FrameworkElement overlay, IInputElement? firstControl = null)
    {
        ClearNotice();
        overlay.Visibility = Visibility.Visible;
        RemotePanel.IsEnabled = false;
        if (firstControl is not null)
            Keyboard.Focus(firstControl);
    }

    private void CloseOverlay()
    {
        var catalogOpen = AppList.Visibility == Visibility.Visible;
        var resizeForPins = shortcutRowsWhenCatalogOpened is int previousRows && previousRows != shortcutRows;
        var restoreFocusTo = NumberPad.Visibility == Visibility.Visible ? NumberButton
            : catalogOpen ? AppsButton : null;
        NumberPad.Visibility = Visibility.Collapsed;
        AppList.Visibility = Visibility.Collapsed;
        AppList.Clip = null;
        shortcutRowsWhenCatalogOpened = null;
        RemoteSurface.Visibility = Visibility.Visible;
        RemotePanel.IsEnabled = connectedEndpoint is not null;
        if (resizeForPins)
            FitWindowToScreen();
        if (restoreFocusTo is not null && connectedEndpoint is not null)
            Keyboard.Focus(restoreFocusTo);
    }

    private async void RemoteShortcut(object sender, KeyEventArgs e)
    {
        if (ClosePrompt.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                DismissClosePrompt();
            }
            return;
        }

        if (NumberPad.Visibility == Visibility.Visible || AppList.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseOverlay();
                return;
            }

            if (AppList.Visibility == Visibility.Visible || e.Key is Key.Enter or Key.Up or Key.Down or Key.Left or Key.Right)
                return;
        }

        if (connectedEndpoint is null || Header.IsKeyboardFocusWithin
            || (Keyboard.Modifiers & ~ModifierKeys.Shift) != ModifierKeys.None)
            return;

        RemoteKey? key = e.Key switch
        {
            Key.Up => RemoteKey.Up,
            Key.Down => RemoteKey.Down,
            Key.Left => RemoteKey.Left,
            Key.Right => RemoteKey.Right,
            Key.Enter => RemoteKey.Ok,
            Key.Escape or Key.Back => RemoteKey.Back,
            Key.Home => RemoteKey.Home,
            Key.Add or Key.OemPlus or Key.VolumeUp => RemoteKey.VolumeUp,
            Key.Subtract or Key.OemMinus or Key.VolumeDown => RemoteKey.VolumeDown,
            Key.PageUp => RemoteKey.ChannelUp,
            Key.PageDown => RemoteKey.ChannelDown,
            Key.M or Key.VolumeMute => RemoteKey.Mute,
            Key.MediaPlayPause => RemoteKey.PlayPause,
            >= Key.D0 and <= Key.D9 => (RemoteKey)((int)RemoteKey.Digit0 + (int)e.Key - (int)Key.D0),
            >= Key.NumPad0 and <= Key.NumPad9 => (RemoteKey)((int)RemoteKey.Digit0 + (int)e.Key - (int)Key.NumPad0),
            _ => null
        };
        if (key is null)
            return;

        e.Handled = true;
        if (e.IsRepeat && key is RemoteKey.Home or RemoteKey.Back or RemoteKey.Mute or RemoteKey.PlayPause)
            return;

        await SendAsync(key.Value);
    }

    private Task SendAsync(RemoteKey key) => DispatchAsync((client, endpoint, token) => client.SendAsync(endpoint, key, token));

    private async Task DispatchAsync(Func<AdbClient, string, CancellationToken, Task> send)
    {
        var endpoint = connectedEndpoint;
        if (endpoint is null || adb is null || closed.IsCancellationRequested || queuedCommands >= 12)
            return;

        queuedCommands++;
        var acquired = false;
        try
        {
            await connection.WaitAsync(closed.Token);
            acquired = true;
            if (connectedEndpoint == endpoint)
                await send(adb, endpoint, closed.Token);
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException)
        {
            connectedEndpoint = null;
            CloseOverlay();
            UpdateStatus("Связь потеряна", error.Message, connected: false);
            ShowNotice(error.Message);
            retry.Start();
        }
        finally
        {
            if (acquired)
                connection.Release();
            queuedCommands--;
        }
    }

    private void UpdateStatus(string text, string detail, bool connected)
    {
        StatusText.Text = text;
        StatusDot.Fill = connected ? ConnectedColor : WaitingColor;
        SearchStatus.ToolTip = detail;
        SearchStatus.Cursor = connected ? Cursors.Arrow : Cursors.Hand;
        SearchStatus.IsTabStop = !connected;
    }

    private void ShowNotice(string text)
    {
        NoticeText.Text = text;
        Notice.Visibility = Visibility.Visible;
        noticeTimer.Stop();
        noticeTimer.Start();
    }

    private void ClearNotice()
    {
        noticeTimer.Stop();
        Notice.Visibility = Visibility.Collapsed;
    }

    private static string? ReadAddress()
    {
        try
        {
            return File.Exists(SettingsPath) ? AdbClient.NormalizeEndpoint(File.ReadAllText(SettingsPath)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void SaveAddress(string endpoint)
    {
        try
        {
            File.WriteAllText(SettingsPath, endpoint);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
