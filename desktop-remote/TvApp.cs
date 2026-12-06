using System.ComponentModel;
using System.IO;
using System.Text.Json;

namespace TclRemote;

internal enum TvAppCategory
{
    Media,
    Apps,
    Launchers,
    System
}

internal sealed record TvApp(string Package, string Name, TvAppCategory Category = TvAppCategory.Apps)
{
    private static readonly TvApp[] OriginalShortcuts =
    [
        new("ru.kinopoisk.tv", "Кинопоиск", TvAppCategory.Media),
        new("ru.mts.mtstv", "KION", TvAppCategory.Media),
        new("ru.start.androidmobile", "START", TvAppCategory.Media),
        new("ru.amediateka", "AMEDIATEKA", TvAppCategory.Media),
        new("rtb.mobile.android", "RUTUBE", TvAppCategory.Media),
        new("llc.itdev.incy", "INCY"),
        new("ru.ivi.client", "Иви", TvAppCategory.Media),
        new("ru.more.play", "Okko", TvAppCategory.Media),
        new("gpm.tnt_premier", "PREMIER", TvAppCategory.Media),
        new("ru.rt.video.app.tv", "Wink", TvAppCategory.Media),
        new("com.tcl.waterfall.overseas", "TCL Channel", TvAppCategory.Media),
        new("com.vk.tv", "VK Видео", TvAppCategory.Media)
    ];

    private static readonly Dictionary<string, TvApp> Catalog = OriginalShortcuts.Concat(
    [
        new("com.google.android.youtube.tv", "YouTube", TvAppCategory.Media),
        new("com.google.android.youtube.tvmusic", "YouTube Music", TvAppCategory.Media),
        new("com.android.tv.settings", "Настройки ТВ", TvAppCategory.System),
        new("com.android.vending", "Google Play Маркет"),
        new("com.amazon.amazonvideo.livingroom", "Prime Video", TvAppCategory.Media),
        new("com.netflix.ninja", "Netflix", TvAppCategory.Media),
        new("com.google.android.play.games", "Google Play Игры"),
        new("com.google.android.videos", "Google Play Фильмы", TvAppCategory.Media),
        new("com.tcl.tv", "ТВ", TvAppCategory.Media),
        new("com.tcl.ocean.instructions", "Инструкции TCL", TvAppCategory.System),
        new("com.tcl.t_solo", "Bluetooth-аудио", TvAppCategory.System),
        new("com.tcl.ui_mediaCenter", "Медиацентр TCL", TvAppCategory.Media),
        new("com.tcl.messagebox", "Сообщения TCL", TvAppCategory.System),
        new("com.tcl.usercenter", "Профиль TCL", TvAppCategory.System),
        new("com.tcl.guard", "Защита TCL", TvAppCategory.System),
        new("com.alphainventor.filemanager", "Файловый менеджер"),
        new("com.internet.tvbrowser", "TV Browser"),
        new("com.phlox.tvwebbrowser", "TV Bro"),
        new("com.spocky.projengmenu", "Projectivy Launcher", TvAppCategory.Launchers),
        new("io.github.wingedpanther.cleanmytv.home", "CleanMyTV Home", TvAppCategory.Launchers),
        new("io.github.wingedpanther.openshelf", "OpenShelf", TvAppCategory.Launchers),
        new("live.vkplay.app", "VK Play"),
        new("mobi.zona.lite", "Zona", TvAppCategory.Media)
    ]).ToDictionary(app => app.Package, StringComparer.Ordinal);

    internal static IEnumerable<string> InitialPackages => OriginalShortcuts.Select(app => app.Package);

    internal static string[] DefaultPins() => InitialPackages.Take(6).ToArray();

    internal static TvApp ForPackage(string package, bool isSystem) =>
        Catalog.TryGetValue(package, out var app)
            ? app : new(package, package, isSystem ? TvAppCategory.System : TvAppCategory.Apps);

    internal static bool IsPackageName(string? package) =>
        package is { Length: > 0 and <= 255 } && package.Contains('.') &&
        package.Split('.').All(part => part.Length > 0 && char.IsAsciiLetter(part[0]) &&
            part.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'));
}

internal sealed record TvAppGroup(TvAppCategory Category, TvAppEntry[] Entries)
{
    public string Name => Category switch
    {
        TvAppCategory.Media => "Видео и музыка",
        TvAppCategory.Apps => "Приложения",
        TvAppCategory.Launchers => "Лаунчеры",
        TvAppCategory.System => "Система и настройки",
        _ => throw new ArgumentOutOfRangeException(nameof(Category))
    };
}

internal sealed class TvAppEntry(TvApp app, bool pinned, bool userInstalled, bool uninstalling) : INotifyPropertyChanged
{
    private bool isUninstalling = uninstalling;

    public TvApp App { get; } = app;
    public bool IsPinned { get; private set; } = pinned;
    public string PinAction => IsPinned ? $"Открепить {App.Name}" : $"Закрепить {App.Name}";
    public bool IsUserInstalled { get; } = userInstalled;
    public bool CanUninstall => IsUserInstalled && !isUninstalling;
    public string UninstallAction => isUninstalling ? $"Удаляется {App.Name}"
        : IsUserInstalled ? $"Удалить {App.Name} с телевизора" : $"Удаление {App.Name} недоступно";

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void SetPinned(bool value)
    {
        IsPinned = value;
        PropertyChanged?.Invoke(this, new(nameof(IsPinned)));
        PropertyChanged?.Invoke(this, new(nameof(PinAction)));
    }

    internal void SetUninstalling(bool value)
    {
        isUninstalling = value;
        PropertyChanged?.Invoke(this, new(nameof(CanUninstall)));
        PropertyChanged?.Invoke(this, new(nameof(UninstallAction)));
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
