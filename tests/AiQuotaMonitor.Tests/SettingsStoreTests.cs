using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public sealed class SettingsStoreTests
{
    [Fact]
    public void Load_MissingFile_ReturnsDefaults()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.File("settings.json"));

        var settings = store.Load();

        Assert.Equal(AppSettings.CurrentSchemaVersion, settings.SchemaVersion);
        Assert.Equal(5, settings.RefreshIntervalMinutes);
        Assert.False(settings.AlwaysOnTop);
        Assert.False(settings.StartWithWindows);
    }

    [Fact]
    public void SaveThenLoad_RoundTrips()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.File("settings.json"));
        var settings = new AppSettings
        {
            RefreshIntervalMinutes = 15,
            AlwaysOnTop = true,
            StartWithWindows = true
        };

        store.Save(settings);
        var loaded = store.Load();

        Assert.Equal(15, loaded.RefreshIntervalMinutes);
        Assert.True(loaded.AlwaysOnTop);
        Assert.True(loaded.StartWithWindows);
    }

    [Fact]
    public void Save_RejectsIntervalBelowMinimum()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.File("settings.json"));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => store.Save(new AppSettings { RefreshIntervalMinutes = 0 }));
    }

    [Fact]
    public void Save_RejectsIntervalAboveMaximum()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.File("settings.json"));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => store.Save(new AppSettings { RefreshIntervalMinutes = 1441 }));
    }

    [Fact]
    public void Load_CorruptJson_ThrowsAndDoesNotModifyFile()
    {
        using var temp = new TempDirectory();
        var path = temp.File("settings.json");
        File.WriteAllText(path, "{ not json");
        var store = new SettingsStore(path);

        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Equal("{ not json", File.ReadAllText(path));
    }

    [Fact]
    public void Load_UnsupportedSchema_Throws()
    {
        using var temp = new TempDirectory();
        var path = temp.File("settings.json");
        File.WriteAllText(path, """
            {
              "schemaVersion": 2,
              "refreshIntervalMinutes": 5,
              "alwaysOnTop": false,
              "startWithWindows": false
            }
            """);
        var store = new SettingsStore(path);

        Assert.Throws<InvalidDataException>(() => store.Load());
    }

    [Fact]
    public void Save_LeavesNoTempFiles()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.File("settings.json"));

        store.Save(new AppSettings { RefreshIntervalMinutes = 7 });

        Assert.Empty(Directory.GetFiles(temp.Path, "*.tmp"));
    }

    [Fact]
    public async Task ConcurrentUpdates_DoNotLoseChangesOrFields()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(temp.File("settings.json"));
        store.Save(new AppSettings
        {
            RefreshIntervalMinutes = 5,
            AlwaysOnTop = true,
            StartWithWindows = true
        });

        var updates = Enumerable.Range(0, 24).Select(_ => Task.Run(() =>
            store.Update(current => new AppSettings
            {
                RefreshIntervalMinutes = current.RefreshIntervalMinutes + 1,
                AlwaysOnTop = current.AlwaysOnTop,
                StartWithWindows = current.StartWithWindows
            })));

        await Task.WhenAll(updates);

        var loaded = store.Load();

        Assert.Equal(29, loaded.RefreshIntervalMinutes);
        Assert.True(loaded.AlwaysOnTop);
        Assert.True(loaded.StartWithWindows);
    }
}
