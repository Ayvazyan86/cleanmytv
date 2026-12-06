using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace TclRemote;

internal enum RemoteKey
{
    Home = 3,
    Back = 4,
    Digit0 = 7,
    Digit1,
    Digit2,
    Digit3,
    Digit4,
    Digit5,
    Digit6,
    Digit7,
    Digit8,
    Digit9,
    Up = 19,
    Down = 20,
    Left = 21,
    Right = 22,
    Ok = 23,
    VolumeUp = 24,
    VolumeDown = 25,
    Power = 26,
    Dashboard = 83,
    PlayPause = 85,
    Mute = 164,
    Info = 165,
    ChannelUp = 166,
    ChannelDown = 167,
    Guide = 172,
    Settings = 176,
    Inputs = 178,
    Red = 183,
    Green = 184,
    Yellow = 185,
    Blue = 186,
    VoiceAssist = 231
}

internal enum TvApp
{
    Ivi,
    Okko,
    Premier,
    Wink,
    TclChannel,
    VkVideo
}

internal sealed class AdbClient(string executable)
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(12);

    internal static AdbClient Find()
    {
        var sdkRoots = new[]
        {
            Environment.GetEnvironmentVariable("ANDROID_HOME"),
            Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk")
        };
        var sdkTools = sdkRoots.Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.Combine(root!, "platform-tools"));
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        var folders = sdkTools.Concat(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));

        foreach (var folder in folders)
        {
            var directory = folder.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory))
                continue;

            var candidate = Path.Combine(directory, "adb.exe");
            if (File.Exists(candidate))
                return new AdbClient(candidate);
        }

        throw new InvalidOperationException("ADB не найден. Установите Android SDK Platform-Tools и откройте пульт снова.");
    }

    internal static string? NormalizeEndpoint(string value)
    {
        var endpoint = value.Trim().Split(':');
        if (endpoint.Length is < 1 or > 2)
            return null;

        var address = endpoint[0].Split('.');
        if (address.Length != 4)
            return null;

        var octets = new byte[4];
        for (var index = 0; index < octets.Length; index++)
        {
            if (!byte.TryParse(address[index], NumberStyles.None, CultureInfo.InvariantCulture, out octets[index]))
                return null;
        }

        var privateAddress = octets[0] == 10
            || (octets[0] == 172 && octets[1] is >= 16 and <= 31)
            || (octets[0] == 192 && octets[1] == 168);
        if (!privateAddress)
            return null;

        ushort port = 5555;
        if (endpoint.Length == 2 &&
            (!ushort.TryParse(endpoint[1], NumberStyles.None, CultureInfo.InvariantCulture, out port) || port == 0))
            return null;

        return $"{string.Join(".", octets)}:{port.ToString(CultureInfo.InvariantCulture)}";
    }

    internal async Task<string?> FindSingleConnectedTvAsync(CancellationToken cancellationToken)
    {
        var devices = await ListNetworkDevicesAsync(cancellationToken);
        var connected = devices.Where(device => device.Value == "device").Select(device => device.Key).ToArray();
        return connected.Length == 1 ? connected[0] : null;
    }

    internal async Task<string> ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        var devices = await ListNetworkDevicesAsync(cancellationToken);
        var state = devices.GetValueOrDefault(endpoint);
        var connectOutput = "";
        if (state != "device" && state != "unauthorized")
        {
            var result = await RunAsync(["connect", endpoint], ConnectTimeout, cancellationToken);
            connectOutput = result.Output + result.Error;
            devices = await ListNetworkDevicesAsync(cancellationToken);
            state = devices.GetValueOrDefault(endpoint);
        }

        if (state == "unauthorized" || connectOutput.Contains("failed to authenticate", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Подтвердите «Разрешить отладку» на телевизоре и нажмите «Подключить».");
        if (state != "device")
            throw new InvalidOperationException("ТВ не отвечает. Проверьте адрес, питание ТВ и отладку по сети.");

        var manufacturer = await GetPropertyAsync(endpoint, "ro.product.manufacturer", cancellationToken);
        var model = await GetPropertyAsync(endpoint, "ro.product.model", cancellationToken);
        if (string.IsNullOrWhiteSpace(model))
            return "Android TV";

        return model.StartsWith(manufacturer, StringComparison.OrdinalIgnoreCase)
            ? model
            : $"{manufacturer} {model}".Trim();
    }

    internal async Task SendAsync(string endpoint, RemoteKey key, CancellationToken cancellationToken)
    {
        var code = ((int)key).ToString(CultureInfo.InvariantCulture);
        var result = await RunAsync(["-s", endpoint, "shell", "input", "keyevent", code], CommandTimeout, cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Команда не дошла до телевизора. Подключитесь снова.");
    }

    internal async Task<bool> OpenAppAsync(string endpoint, TvApp app, CancellationToken cancellationToken)
    {
        var package = app switch
        {
            TvApp.Ivi => "ru.ivi.client",
            TvApp.Okko => "ru.more.play",
            TvApp.Premier => "gpm.tnt_premier",
            TvApp.Wink => "ru.rt.video.app.tv",
            TvApp.TclChannel => "com.tcl.waterfall.overseas",
            TvApp.VkVideo => "com.vk.tv",
            _ => throw new ArgumentOutOfRangeException(nameof(app))
        };
        // Some TV launchers register LEANBACK_LAUNCHER without the DEFAULT category.
        // Resolve that public entry point and launch the component explicitly.
        var resolve = await RunAsync(
            ["-s", endpoint, "shell", "cmd", "package", "resolve-activity", "--brief", "-a", "android.intent.action.MAIN",
             "-c", "android.intent.category.LEANBACK_LAUNCHER", "-p", package],
            CommandTimeout, cancellationToken);
        if (resolve.ExitCode != 0)
            throw new InvalidOperationException("Не удалось получить ярлык приложения с телевизора.");

        var prefix = package + "/";
        var component = resolve.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
        if (component is null || component.Length <= prefix.Length ||
            component[prefix.Length..].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '$')))
            return false;

        var result = await RunAsync(["-s", endpoint, "shell", "am", "start", "-n", $"'{component}'"],
            CommandTimeout, cancellationToken);
        var message = result.Output + result.Error;
        if (message.Contains("unable to resolve Intent", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Error type 3", StringComparison.OrdinalIgnoreCase)
            || message.Contains("SecurityException", StringComparison.Ordinal))
            return false;
        if (result.ExitCode != 0)
            throw new InvalidOperationException("Команда не дошла до телевизора. Подключитесь снова.");

        return !message.Contains("Error:", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<Dictionary<string, string>> ListNetworkDevicesAsync(CancellationToken cancellationToken)
    {
        var result = await RunAsync(["devices"], CommandTimeout, cancellationToken);
        if (result.ExitCode != 0)
            throw new InvalidOperationException("ADB не удалось запустить. Откройте пульт снова.");

        var devices = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in result.Output.Split('\n'))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || !fields[0].Contains(':'))
                continue;

            var endpoint = NormalizeEndpoint(fields[0]);
            if (endpoint is not null)
                devices[endpoint] = fields[1];
        }
        return devices;
    }

    private async Task<string> GetPropertyAsync(string endpoint, string property, CancellationToken cancellationToken)
    {
        var result = await RunAsync(["-s", endpoint, "shell", "getprop", property], CommandTimeout, cancellationToken);
        return result.ExitCode == 0 ? result.Output.Trim() : "";
    }

    private async Task<AdbResult> RunAsync(string[] arguments, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        cancellationToken.ThrowIfCancellationRequested();
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("Не удалось запустить ADB.");
        }
        catch (Win32Exception error)
        {
            throw new InvalidOperationException("Не удалось запустить ADB. Проверьте установку Platform-Tools.", error);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, error);
            return new AdbResult(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill();
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }

            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("ТВ долго не отвечает. Проверьте подключение и повторите.");
        }
    }

    private sealed record AdbResult(int ExitCode, string Output, string Error);
}
