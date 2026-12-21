using AiQuotaMonitor.Models;
using AiQuotaMonitor.Presentation;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class NativeDesignTests
{
    [Fact]
    public async Task CloseToTrayIsIndependentFromPinAndLanguage()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        new AccountStore(paths.AccountsFile).Save(Array.Empty<Account>());
        var session = await DemoSession.OpenAsync(paths, CancellationToken.None);
        Assert.True(session.Settings.CloseToTray);
        Assert.False(session.Settings.AlwaysOnTop);
        session.SaveAppearance("ar", true, false);
        session.SaveInterval(10);
        session.SaveAppearance("en", false);
        var saved = (await DemoSession.OpenAsync(paths, CancellationToken.None)).Settings;
        Assert.False(saved.AlwaysOnTop);
        Assert.False(saved.CloseToTray);
        session.SaveAppearance("en", false, true);
        Assert.True(new SettingsStore(paths.SettingsFile).Load().CloseToTray);
    }

    [Fact]
    public async Task LanguageDefaultsToEnglishAndSurvivesOtherSettings()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        new AccountStore(paths.AccountsFile).Save(Array.Empty<Account>());
        var session = await DemoSession.OpenAsync(paths, CancellationToken.None);
        Assert.Equal("en", session.Settings.Language);
        session.SaveAppearance("ar", true);
        session.SaveInterval(20);
        var next = await DemoSession.OpenAsync(paths, CancellationToken.None);
        Assert.True(next.Settings.AlwaysOnTop);
        Assert.Equal("ar", next.Settings.Language);
        Assert.Throws<ArgumentException>(() => next.SaveAppearance("unknown", false));
        Assert.Equal("ar", new SettingsStore(paths.SettingsFile).Load().Language);
    }

    [Fact]
    public async Task SharedWindowsAreExplicitAndResetsCountAccounts()
    {
        using var temp = new TempDirectory();
        var session = await DemoSession.OpenAsync(new AppPaths(temp.Path), CancellationToken.None);
        await session.RefreshAllAsync(CancellationToken.None);
        var view = new DashboardView();
        view.Sync(session.Reload());
        view.Tick(session.Cache, DateTimeOffset.UtcNow);
        Assert.Equal(8, view.DayCount);
        Assert.Equal(8, view.WeekCount);
        Assert.All(view.Accounts, row =>
        {
            Assert.Equal(4, row.Meters.Count);
            Assert.Equal(2, row.Groups.Count);
            Assert.Equal("Claude + GPT", Assert.Single(row.Groups, group => group.Shared).Title);
            Assert.Equal("5h", row.Meters[0].Label);
            Assert.Equal("weekly", row.Meters[1].Label);
            Assert.All(row.Meters.Take(2), meter => Assert.Equal("Gemini", meter.Model));
            Assert.All(row.Meters.Skip(2), meter => Assert.Equal("Claude + GPT", meter.Model));
            Assert.Equal("5h", row.Meters[2].Label);
            Assert.Equal("weekly", row.Meters[3].Label);
            Assert.Equal(2, row.Groups[1].Buckets.Count);
            Assert.Equal(2, row.CompactMeters.Count);
            Assert.All(row.CompactMeters, b => Assert.Equal("Gemini", b?.Model));
            Assert.Equal("5h", row.CompactMeters[0]?.Label);
            Assert.Equal("weekly", row.CompactMeters[1]?.Label);
            Assert.Contains("unavailable", row.Groups[1].Buckets[0].Display.Reset);
        });
        view.Arabic = true;
        view.Tick(session.Cache, DateTimeOffset.UtcNow);
        Assert.Contains("غير متاح", view.Accounts[0].Groups[1].Buckets[0].Display.Reset);
    }
}

