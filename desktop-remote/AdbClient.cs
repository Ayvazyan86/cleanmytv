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
    Kinopoisk,
    Kion,
    Start,
    Amediateka,
    Rutube,
    Incy,
    Ivi,
    Okko,
    Premier,
    Wink,
    TclChannel,
    VkVideo
}

internal sealed record Television(string Endpoint, string Name);
internal sealed record TvSearchResult(Television[] Devices, bool NeedsAuthorization);

internal sealed class AdbClient(string executable)
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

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
        var cleanMyTvTools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "CleanMyTV", "tools", "platform-tools");
        var folders = sdkTools.Concat(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            .Append(cleanMyTvTools);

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

    internal async Task<TvSearchResult> FindTelevisionsAsync(string? preferredEndpoint, CancellationToken cancellationToken)
    {
        var devices = await ListNetworkDevicesAsync(cancellationToken);
        var needsAuthorization = false;
        if (preferredEndpoint is not null)
        {
            var preferred = await FindTelevisionAsync(preferredEndpoint, devices.GetValueOrDefault(preferredEndpoint), cancellationToken);
            if (preferred.Device is not null)
                return new TvSearchResult([preferred.Device], false);
            needsAuthorization = preferred.NeedsAuthorization;
        }

        var connected = await Task.WhenAll(devices
            .Where(item => item.Key != preferredEndpoint && item.Value == "device")
            .Select(item => FindTelevisionAsync(item.Key, item.Value, cancellationToken)));
        var televisions = connected.Select(item => item.Device).OfType<Television>().ToArray();
        if (televisions.Length > 0)
            return new TvSearchResult(televisions, needsAuthorization);

        var addresses = await TvDiscovery.FindAddressesAsync(cancellationToken);
        if (addresses.Length == 0)
            return new TvSearchResult([], needsAuthorization);

        var advertised = await FindAdbServicesAsync(cancellationToken);
        var found = await Task.WhenAll(addresses.Select(async address =>
        {
            var endpoints = advertised.Where(endpoint => endpoint.StartsWith(address + ":", StringComparison.Ordinal))
                .Append(address + ":5555").Distinct();
            var needsPermission = false;
            foreach (var endpoint in endpoints.Where(endpoint => endpoint != preferredEndpoint))
            {
                var state = devices.GetValueOrDefault(endpoint);
                if (state == "device")
                    continue;

                var match = await FindTelevisionAsync(endpoint, state, cancellationToken);
                if (match.Device is not null)
                    return match;
                needsPermission |= match.NeedsAuthorization;
            }
            return (Device: (Television?)null, NeedsAuthorization: needsPermission);
        }));
        return new TvSearchResult(found.Select(item => item.Device).OfType<Television>().ToArray(),
            needsAuthorization || found.Any(item => item.NeedsAuthorization));
    }

    private async Task<(Television? Device, bool NeedsAuthorization)> FindTelevisionAsync(
        string endpoint, string? state, CancellationToken cancellationToken)
    {
        try
        {
            if (state != "device" && state != "unauthorized")
            {
                var result = await RunAsync(["connect", endpoint], ConnectTimeout, cancellationToken);
                var connectOutput = result.Output + result.Error;
                if (connectOutput.Contains("failed to authenticate", StringComparison.OrdinalIgnoreCase))
                    return (null, true);
                state = (await ListNetworkDevicesAsync(cancellationToken)).GetValueOrDefault(endpoint);
            }

            if (state != "device")
                return (null, state == "unauthorized");

            var manufacturer = await GetPropertyAsync(endpoint, "ro.product.manufacturer", cancellationToken);
            if (!manufacturer.Equals("TCL", StringComparison.OrdinalIgnoreCase))
                return (null, false);

            var characteristics = await GetPropertyAsync(endpoint, "ro.build.characteristics", cancellationToken);
            if (!characteristics.Split(',').Contains("tv", StringComparer.OrdinalIgnoreCase))
                return (null, false);

            var model = await GetPropertyAsync(endpoint, "ro.product.model", cancellationToken);
            var displayName = model.StartsWith(manufacturer, StringComparison.OrdinalIgnoreCase)
                ? model : $"{manufacturer} {model}".Trim();
            return (new Television(endpoint, displayName), false);
        }
        catch (TimeoutException)
        {
            return (null, false);
        }
    }

    private async Task<string[]> FindAdbServicesAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await RunAsync(["mdns", "services"], ConnectTimeout, cancellationToken);
            return result.ExitCode == 0
                ? result.Output.Split('\n').Select(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    .Where(parts => parts.Length == 3 && parts[1].TrimEnd('.') is "_adb._tcp" or "_adb-tls-connect._tcp")
                    .Select(parts => NormalizeEndpoint(parts[2])).OfType<string>().ToArray()
                : [];
        }
        catch (TimeoutException)
        {
            return [];
        }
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
            TvApp.Kinopoisk => "ru.kinopoisk.tv",
            TvApp.Kion => "ru.mts.mtstv",
            TvApp.Start => "ru.start.androidmobile",
            TvApp.Amediateka => "ru.amediateka",
            TvApp.Rutube => "rtb.mobile.android",
            TvApp.Incy => "llc.itdev.incy",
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
        var component = await ResolveAppAsync(endpoint, package, "android.intent.category.LEANBACK_LAUNCHER", cancellationToken)
            ?? await ResolveAppAsync(endpoint, package, "android.intent.category.LAUNCHER", cancellationToken);
        if (component is null)
            return false;

        return await StartActivityAsync(endpoint, ["-n", $"'{component}'"], cancellationToken);
    }

    internal Task<bool> EnableVpnAsync(string endpoint, CancellationToken cancellationToken) =>
        StartActivityAsync(endpoint, ["-a", "android.intent.action.VIEW", "-d", "incy://connect", "-p", "llc.itdev.incy"],
            cancellationToken);

    private async Task<string?> ResolveAppAsync(
        string endpoint, string package, string category, CancellationToken cancellationToken)
    {
        var resolve = await RunAsync(
            ["-s", endpoint, "shell", "cmd", "package", "resolve-activity", "--brief", "-a", "android.intent.action.MAIN",
             "-c", category, "-p", package],
            CommandTimeout, cancellationToken);
        if (resolve.ExitCode != 0)
            throw new InvalidOperationException("Не удалось получить ярлык приложения с телевизора.");

        var prefix = package + "/";
        var component = resolve.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
        if (component is null || component.Length <= prefix.Length ||
            component[prefix.Length..].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '$')))
            return null;

        return component;
    }

    private async Task<bool> StartActivityAsync(string endpoint, string[] arguments, CancellationToken cancellationToken)
    {
        var result = await RunAsync(["-s", endpoint, "shell", "am", "start", .. arguments],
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
