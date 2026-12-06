using System.ComponentModel;
using System.IO;
using System.Text.Json;

namespace TclRemote;

internal sealed record TvApp(
    string Package, string Name, string Badge, string Accent = "#C7C4CC",
    string Background = "#25262A", string Border = "#4A4B50")
{
    private static readonly TvApp[] OriginalShortcuts =
    [
        new("ru.kinopoisk.tv", "Кинопоиск", "К", "#F8AF68", "#302018", "#9B5E34"),
        new("ru.mts.mtstv", "KION", "K", "#F4A8CD", "#301C2A", "#945477"),
        new("ru.start.androidmobile", "START", "▶", "#FFA5A5", "#341F20", "#995252"),
        new("ru.amediateka", "AMEDIATEKA", "A", "#D7B5FF", "#261F33", "#765699"),
        new("rtb.mobile.android", "RUTUBE", "R", "#A9D0FF", "#182637", "#4C739F"),
        new("llc.itdev.incy", "INCY", "I", "#9EE3BE", "#1B2B25", "#507761"),
        new("ru.ivi.client", "Иви", "И", "#FFC5D2"),
        new("ru.more.play", "Okko", "O", "#E0D0FF"),
        new("gpm.tnt_premier", "PREMIER", "P", "#F8D890"),
        new("ru.rt.video.app.tv", "Wink", "W", "#FFD2AE"),
        new("com.tcl.waterfall.overseas", "TCL Channel", "T"),
        new("com.vk.tv", "VK Видео", "VK", "#BBDEFF")
    ];

    private static readonly Dictionary<string, TvApp> Catalog = OriginalShortcuts.Concat(
    [
        new("com.google.android.youtube.tv", "YouTube", "▶", "#FF9A9A", "#341F20", "#995252"),
        new("com.google.android.youtube.tvmusic", "YouTube Music", "♪", "#FFA3A3"),
        new("com.android.tv.settings", "Настройки ТВ", "⚙"),
        new("com.android.vending", "Google Play Маркет", "▶", "#AFE1BF"),
        new("com.amazon.amazonvideo.livingroom", "Prime Video", "P", "#A3D9FF"),
        new("com.netflix.ninja", "Netflix", "N", "#FF9494"),
        new("com.google.android.play.games", "Google Play Игры", "G", "#ACE2B9"),
        new("com.google.android.videos", "Google Play Фильмы", "G", "#F2A9BD"),
        new("com.tcl.tv", "ТВ", "TV"),
        new("com.tcl.ocean.instructions", "Инструкции TCL", "i"),
        new("com.tcl.t_solo", "Bluetooth-аудио", "♪"),
        new("com.tcl.ui_mediaCenter", "Медиацентр TCL", "M"),
        new("com.tcl.messagebox", "Сообщения TCL", "T"),
        new("com.tcl.usercenter", "Профиль TCL", "T"),
        new("com.tcl.guard", "Защита TCL", "T"),
        new("com.alphainventor.filemanager", "Файловый менеджер", "F"),
        new("com.internet.tvbrowser", "TV Browser", "B"),
        new("com.spocky.projengmenu", "Projectivy Launcher", "P"),
        new("io.github.wingedpanther.cleanmytv.home", "CleanMyTV Home", "C"),
        new("io.github.wingedpanther.openshelf", "OpenShelf", "O"),
        new("live.vkplay.app", "VK Play", "VK", "#BBDEFF"),
        new("mobi.zona.lite", "Zona", "Z")
    ]).ToDictionary(app => app.Package, StringComparer.Ordinal);

    internal static IEnumerable<string> InitialPackages => OriginalShortcuts.Select(app => app.Package);

    internal static string[] DefaultPins() => InitialPackages.Take(6).ToArray();

    internal static TvApp ForPackage(string package) =>
        Catalog.TryGetValue(package, out var app) ? app : new(package, package, "▦");

    internal static bool IsPackageName(string? package) =>
        package is { Length: > 0 and <= 255 } && package.Contains('.') &&
        package.Split('.').All(part => part.Length > 0 && char.IsAsciiLetter(part[0]) &&
            part.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'));
}

internal sealed class TvAppEntry(TvApp app, bool pinned) : INotifyPropertyChanged
{
    public TvApp App { get; } = app;
    public bool IsPinned { get; private set; } = pinned;
    public string PinAction => IsPinned ? $"Открепить {App.Name}" : $"Закрепить {App.Name}";

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetPinned(bool value)
    {
        IsPinned = value;
        PropertyChanged?.Invoke(this, new(nameof(IsPinned)));
        PropertyChanged?.Invoke(this, new(nameof(PinAction)));
    }
}

internal static class AppPins
{
    private static readonly string Pathname = Path.Combine(AppContext.BaseDirectory, "pinned-apps.json");

    internal static string[] Load()
    {
        try
        {
            if (File.Exists(Pathname) && JsonSerializer.Deserialize<string[]>(File.ReadAllText(Pathname)) is { } saved)
                return saved.Where(TvApp.IsPackageName).Distinct(StringComparer.Ordinal).ToArray();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException) { }
        return TvApp.DefaultPins();
    }

    internal static void Save(string[] packages)
    {
        var temporary = Pathname + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(packages));
            File.Move(temporary, Pathname, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
