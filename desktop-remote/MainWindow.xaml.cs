using System.IO;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace TclRemote;

public partial class MainWindow : Window
{
    private static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "tv-address.txt");
    private static readonly Brush ConnectedColor = new SolidColorBrush(Color.FromRgb(115, 214, 144));
    private static readonly Brush WaitingColor = new SolidColorBrush(Color.FromRgb(232, 179, 107));
    private readonly CancellationTokenSource closed = new();
    private readonly SemaphoreSlim connection = new(1, 1);
    private readonly DispatcherTimer retry = new() { Interval = TimeSpan.FromSeconds(8) };
    private readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private AdbClient? adb;
    private string? connectedEndpoint;
    private string[] pinnedPackages = AppPins.Load();
    private TvAppEntry[] installedApps = [];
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
        var area = SystemParameters.WorkArea;
        var scale = Math.Min((area.Width - 12) / Width, (area.Height - 12) / Height);
        if (scale is > 0 and < 1)
        {
            Width *= scale;
            Height *= scale;
            Left = area.Left + (area.Width - Width) / 2;
            Top = area.Top + (area.Height - Height) / 2;
        }
        await SearchAsync();
    }

    private void WindowClosed(object? sender, EventArgs e)
    {
        closed.Cancel();
        retry.Stop();
        noticeTimer.Stop();
    }

    private void TitleBarDragged(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1 && e.LeftButton == MouseButtonState.Pressed)
            DragMove();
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
        if (sender is Button { Tag: string value } && Enum.TryParse<RemoteKey>(value, out var key))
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
        try
        {
            var packages = await adb.GetLaunchablePackagesAsync(endpoint, closed.Token);
            if (!closed.IsCancellationRequested && connectedEndpoint == endpoint)
                SetInstalledApps(packages);
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException)
        {
            if (connectedEndpoint == endpoint && AppList.Visibility == Visibility.Visible)
                ShowNotice("Не удалось обновить список приложений с телевизора.");
        }
        finally
        {
            refreshingApps = false;
        }
    }

    private void SetInstalledApps(IEnumerable<string> packages)
    {
        var apps = packages.Select(TvApp.ForPackage).OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(app => app.Package, StringComparer.Ordinal).ToArray();
        if (apps.Select(app => app.Package).SequenceEqual(installedApps.Select(entry => entry.App.Package)))
            return;

        installedApps = apps.Select(app => new TvAppEntry(app, pinnedPackages.Contains(app.Package))).ToArray();
        FilterApps();
        RefreshPinnedApps();
    }

    private void AppSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (AppListItems is not null)
            FilterApps();
    }

    private void FilterApps()
    {
        var query = AppSearch.Text.Trim();
        var matches = installedApps.Where(entry => entry.App.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || entry.App.Package.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        AppListItems.ItemsSource = matches;
        NoMatchingApps.Visibility = matches.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshPinnedApps()
    {
        var appsByPackage = installedApps.ToDictionary(entry => entry.App.Package, entry => entry.App, StringComparer.Ordinal);
        var shortcuts = pinnedPackages.Select(package => appsByPackage.GetValueOrDefault(package)).OfType<TvApp>().ToArray();
        PinnedAppItems.ItemsSource = shortcuts;
        EmptyPins.Visibility = shortcuts.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TogglePinClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TvAppEntry entry })
            return;

        var package = entry.App.Package;
        var pinned = !entry.IsPinned;
        string[] updated = pinned ? [package, .. pinnedPackages] : pinnedPackages.Where(saved => saved != package).ToArray();
        try
        {
            AppPins.Save(updated);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowNotice("Не удалось сохранить закреплённые приложения.");
            return;
        }
        pinnedPackages = updated;
        entry.SetPinned(pinned);
        RefreshPinnedApps();
        if (pinned)
            PinnedAppScroll.ScrollToTop();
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
        ShowOverlay(AppList, AppSearch);
        _ = RefreshInstalledAppsAsync();
    }

    private void CloseOverlayClicked(object sender, RoutedEventArgs e) => CloseOverlay();

    private void ShowOverlay(FrameworkElement overlay, IInputElement firstControl)
    {
        ClearNotice();
        overlay.Visibility = Visibility.Visible;
        RemotePanel.IsEnabled = false;
        Keyboard.Focus(firstControl);
    }

    private void CloseOverlay()
    {
        var restoreFocusTo = NumberPad.Visibility == Visibility.Visible ? NumberButton
            : AppList.Visibility == Visibility.Visible ? AppsButton : null;
        NumberPad.Visibility = Visibility.Collapsed;
        AppList.Visibility = Visibility.Collapsed;
        RemotePanel.IsEnabled = connectedEndpoint is not null;
        if (restoreFocusTo is not null && connectedEndpoint is not null)
            Keyboard.Focus(restoreFocusTo);
    }

    private async void RemoteShortcut(object sender, KeyEventArgs e)
    {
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
