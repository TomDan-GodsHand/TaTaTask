using System.Net;
using TaTaTask.Client.Theme;
using Xunit;

namespace TaTaTask.Tests;

public sealed partial class ExternalApiTests
{
    [Fact]
    public void AppTheme_cycles_and_resolves_three_modes_correctly()
    {
        Assert.Equal(ThemeMode.Auto, AppTheme.ParseMode(null));
        Assert.Equal(ThemeMode.Auto, AppTheme.ParseMode("auto"));
        Assert.Equal(ThemeMode.Light, AppTheme.ParseMode("light"));
        Assert.Equal(ThemeMode.Dark, AppTheme.ParseMode("dark"));
        Assert.Equal(ThemeMode.Auto, AppTheme.ParseMode("unknown"));

        Assert.Equal(ThemeMode.Light, AppTheme.NextMode(ThemeMode.Auto));
        Assert.Equal(ThemeMode.Dark, AppTheme.NextMode(ThemeMode.Light));
        Assert.Equal(ThemeMode.Auto, AppTheme.NextMode(ThemeMode.Dark));

        Assert.False(AppTheme.ResolveIsDark(ThemeMode.Light, systemOrSavedDark: false));
        Assert.False(AppTheme.ResolveIsDark(ThemeMode.Light, systemOrSavedDark: true));
        Assert.True(AppTheme.ResolveIsDark(ThemeMode.Dark, systemOrSavedDark: false));
        Assert.True(AppTheme.ResolveIsDark(ThemeMode.Dark, systemOrSavedDark: true));
        Assert.False(AppTheme.ResolveIsDark(ThemeMode.Auto, systemOrSavedDark: false));
        Assert.True(AppTheme.ResolveIsDark(ThemeMode.Auto, systemOrSavedDark: true));
    }

    [Theory]
    [InlineData(null, "light", "跟随系统设置", "#10c8a3")]
    [InlineData("tatatask_theme=light; tatatask_dark=1", "light", "日间模式", "#10c8a3")]
    [InlineData("tatatask_theme=dark; tatatask_dark=0", "dark", "夜间模式", "#2ed9b8")]
    [InlineData("tatatask_theme=auto; tatatask_dark=1", "dark", "跟随系统设置", "#2ed9b8")]
    public async Task Layout_prerenders_matching_theme_icon_and_palette_from_cookie(
        string? cookie, string expectedThemeAttr, string expectedLabelFragment, string expectedPrimaryHex)
    {
        using var client = fixture.Client();
        if (cookie is not null)
        {
            client.DefaultRequestHeaders.Add("Cookie", cookie);
        }

        var response = await client.GetAsync("/login");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Contains($"data-theme=\"{expectedThemeAttr}\"", html);
        Assert.Contains($"data-bs-theme=\"{expectedThemeAttr}\"", html);
        Assert.Contains(expectedLabelFragment, html);
        Assert.Contains(expectedPrimaryHex, html, StringComparison.OrdinalIgnoreCase);
    }
}
