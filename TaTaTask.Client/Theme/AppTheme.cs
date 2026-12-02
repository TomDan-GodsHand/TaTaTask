using MudBlazor;

namespace TaTaTask.Client.Theme;

public enum ThemeMode
{
    Auto = 0,
    Light = 1,
    Dark = 2,
}

public static class AppTheme
{
    public const string ModeCookieName = "tatatask_theme";
    public const string DarkCookieName = "tatatask_dark";

    public static readonly MudTheme Theme = new()
    {
        PaletteLight = new PaletteLight
        {
            Primary = "#10C8A3",
            Secondary = "#0E9E82",
            AppbarBackground = "#FFFFFF",
            AppbarText = "#1B4332",
        },
        PaletteDark = new PaletteDark
        {
            Primary = "#2ED9B8",
            Secondary = "#10C8A3",
            AppbarBackground = "#12291F",
            AppbarText = "#E0F2EC",
        }
    };

    public static ThemeMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "light" => ThemeMode.Light,
        "dark" => ThemeMode.Dark,
        _ => ThemeMode.Auto,
    };

    public static string ToKey(ThemeMode mode) => mode switch
    {
        ThemeMode.Light => "light",
        ThemeMode.Dark => "dark",
        _ => "auto",
    };

    public static ThemeMode NextMode(ThemeMode mode) => mode switch
    {
        ThemeMode.Auto => ThemeMode.Light,
        ThemeMode.Light => ThemeMode.Dark,
        _ => ThemeMode.Auto,
    };

    public static bool ResolveIsDark(ThemeMode mode, bool systemOrSavedDark) => mode switch
    {
        ThemeMode.Light => false,
        ThemeMode.Dark => true,
        _ => systemOrSavedDark,
    };
}
