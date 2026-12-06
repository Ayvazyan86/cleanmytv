using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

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
    private string? connectedModel;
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
            connectedModel = deviceName;
            UpdateStatus(endpoint, "Подключён", deviceName);
            await Dispatcher.InvokeAsync(() => Keyboard.Focus(OkButton), DispatcherPriority.Input);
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

    private async void OpenAppClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string value, Content: string label }
            || !Enum.TryParse<TvApp>(value, out var app))
            return;

        await DispatchAsync(async (client, endpoint, token) =>
        {
            var opened = await client.OpenAppAsync(endpoint, app, token);
            StatusDetail.Text = opened ? connectedModel : $"Приложение «{label}» недоступно на телевизоре.";
        });
    }

    private void OpenNumbersClicked(object sender, RoutedEventArgs e)
    {
        NumberPad.Visibility = Visibility.Visible;
        Keyboard.Focus(FirstDigit);
    }

    private void CloseNumbersClicked(object sender, RoutedEventArgs e) => CloseNumbers();

    private void CloseNumbers()
    {
        NumberPad.Visibility = Visibility.Collapsed;
        if (connectedEndpoint is not null)
            Keyboard.Focus(NumberButton);
    }

    private async void RemoteShortcut(object sender, KeyEventArgs e)
    {
        if (NumberPad.Visibility == Visibility.Visible)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseNumbers();
                return;
            }

            if (e.Key is Key.Enter or Key.Up or Key.Down or Key.Left or Key.Right)
                return;
        }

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

    private Task SendAsync(RemoteKey key) => DispatchAsync(async (client, endpoint, token) =>
    {
        await client.SendAsync(endpoint, key, token);
        StatusDetail.Text = connectedModel;
    });

    private async Task DispatchAsync(Func<AdbClient, string, CancellationToken, Task> send)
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
                await send(adb, endpoint, closed.Token);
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
        if (endpoint is null)
            CloseNumbers();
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
