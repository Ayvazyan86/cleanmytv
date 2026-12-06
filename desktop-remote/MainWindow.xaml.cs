using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace TclRemote;

public partial class MainWindow : Window
{
    private static readonly string SettingsPath = Path.Combine(AppContext.BaseDirectory, "tv-address.txt");
    private static readonly Brush ConnectedColor = new SolidColorBrush(Color.FromRgb(121, 218, 172));
    private static readonly Brush WaitingColor = new SolidColorBrush(Color.FromRgb(231, 190, 120));
    private readonly CancellationTokenSource closed = new();
    private readonly SemaphoreSlim connection = new(1, 1);
    private AdbClient? adb;
    private string? connectedEndpoint;
    private bool connecting;
    private int queuedKeys;

    public MainWindow() => InitializeComponent();

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        TvAddress.Text = ReadAddress();
        await ConnectAsync(findExisting: true);
    }

    private void WindowClosed(object? sender, EventArgs e) => closed.Cancel();

    private async void ConnectClicked(object sender, RoutedEventArgs e) => await ConnectAsync(findExisting: false);

    private async void AddressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        await ConnectAsync(findExisting: false);
    }

    private async Task ConnectAsync(bool findExisting)
    {
        if (connecting || closed.IsCancellationRequested)
            return;

        connecting = true;
        ConnectButton.IsEnabled = false;
        UpdateStatus(null, "Подключение", "Проверяю подключение по локальной сети.");
        var acquired = false;
        try
        {
            await connection.WaitAsync(closed.Token);
            acquired = true;
            adb ??= AdbClient.Find();
            var value = TvAddress.Text.Trim();
            var endpoint = value.Length == 0 && findExisting
                ? await adb.FindSingleConnectedTvAsync(closed.Token)
                : AdbClient.NormalizeEndpoint(value);
            if (endpoint is null)
            {
                UpdateStatus(null, "Ожидает подключения",
                    value.Length == 0 ? "Введите IP-адрес телевизора." : "Введите локальный IPv4-адрес или адрес с портом.");
                return;
            }

            var deviceName = await adb.ConnectAsync(endpoint, closed.Token);
            TvAddress.Text = endpoint;
            SaveAddress(endpoint);
            UpdateStatus(endpoint, "Подключён", deviceName);
            RemotePanel.Focus();
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException)
        {
            UpdateStatus(null, "Не подключён", error.Message);
        }
        finally
        {
            if (acquired)
                connection.Release();
            connecting = false;
            ConnectButton.IsEnabled = !closed.IsCancellationRequested;
        }
    }

    private async void RemoteKeyClicked(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value } && Enum.TryParse<RemoteKey>(value, out var key))
            await SendAsync(key);
    }

    private async void RemoteShortcut(object sender, KeyEventArgs e)
    {
        if (connectedEndpoint is null || TvAddress.IsKeyboardFocusWithin || ConnectButton.IsKeyboardFocusWithin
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
            Key.M or Key.VolumeMute => RemoteKey.Mute,
            Key.MediaPlayPause => RemoteKey.PlayPause,
            _ => null
        };
        if (key is null)
            return;

        e.Handled = true;
        if (e.IsRepeat && key is RemoteKey.Home or RemoteKey.Back or RemoteKey.Mute or RemoteKey.PlayPause)
            return;

        await SendAsync(key.Value);
    }

    private async Task SendAsync(RemoteKey key)
    {
        var endpoint = connectedEndpoint;
        if (endpoint is null || adb is null || closed.IsCancellationRequested || queuedKeys >= 12)
            return;

        queuedKeys++;
        var acquired = false;
        try
        {
            await connection.WaitAsync(closed.Token);
            acquired = true;
            if (connectedEndpoint == endpoint)
                await adb.SendAsync(endpoint, key, closed.Token);
        }
        catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or IOException)
        {
            UpdateStatus(null, "Связь потеряна", error.Message);
        }
        finally
        {
            if (acquired)
                connection.Release();
            queuedKeys--;
        }
    }

    private void UpdateStatus(string? endpoint, string text, string detail)
    {
        connectedEndpoint = endpoint;
        RemotePanel.IsEnabled = endpoint is not null;
        StatusText.Text = text;
        StatusDot.Fill = endpoint is null ? WaitingColor : ConnectedColor;
        StatusDetail.Text = detail;
    }

    private static string ReadAddress()
    {
        try
        {
            if (File.Exists(SettingsPath))
                return AdbClient.NormalizeEndpoint(File.ReadAllText(SettingsPath)) ?? "";
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return "";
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
