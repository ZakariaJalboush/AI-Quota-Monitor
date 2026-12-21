using AiQuotaMonitor.Presentation;
using AiQuotaMonitor.Services;
using AiQuotaMonitor.Tests.Support;

namespace AiQuotaMonitor.Tests;

public class WindowFixTests
{
    [Fact]
    public void FirstSaveCreatesProductFolderAndPersistsIntervalAndToggles()
    {
        using var temp = new TempDirectory();
        var paths = AppPaths.ForLocalRoot(temp.Path);
        Assert.Equal(Path.Combine(temp.Path, "AI QUOTA MONITOR"), paths.RootDirectory);
        var store = new AppearanceStore(paths);
        store.Save(new("ar", true, false, 10));
        store.Save(new("en", false, true));
        var reopened = new AppearanceStore(AppPaths.ForLocalRoot(temp.Path)).Load();
        Assert.Equal(new Appearance("en", false, true, 10), reopened);
        Assert.False(File.Exists(paths.AccountsFile));
    }

    [Fact]
    public void ExistingStorageIsKeptAndInvalidSettingsAreNeverReplaced()
    {
        using var temp = new TempDirectory();
        var existing = Directory.CreateDirectory(Path.Combine(temp.Path, "AI QUOTA MONITOR"));
        var file = Path.Combine(existing.FullName, "settings.json");
        File.WriteAllText(file, "{broken");
        var paths = AppPaths.ForLocalRoot(temp.Path);
        Assert.Equal(existing.FullName, paths.RootDirectory);
        Assert.Throws<InvalidDataException>(() => new AppearanceStore(paths).Save(new("ar", true, false, 12)));
        Assert.Equal("{broken", File.ReadAllText(file));
    }

    [Fact]
    public void LowIntegrityKeepsOnlyPreferencesInItsOwnFolder()
    {
        using var temp = new TempDirectory();
        var primary = new AppPaths(Path.Combine(temp.Path, "Local", "AI QUOTA MONITOR"));
        string Low() => Path.Combine(temp.Path, "LocalLow");
        var store = AppearanceStore.ForLowIntegrity(primary, Low);
        Assert.Equal(5, store.Load().Minutes);
        Assert.False(Directory.Exists(Low()));
        var value = new Appearance("en", false, true, 3);
        store.Save(value);
        Assert.Equal(value, AppearanceStore.ForLowIntegrity(primary, Low).Load());
        Assert.False(Directory.Exists(primary.RootDirectory));
        Assert.Equal("settings.json", Path.GetFileName(Assert.Single(Directory.GetFiles(Low(), "*", SearchOption.AllDirectories))));
    }

    [Fact]
    public void LowIntegrityNeverMasksBrokenPrimarySettings()
    {
        using var temp = new TempDirectory();
        var primary = new AppPaths(temp.Path);
        File.WriteAllText(primary.SettingsFile, "{broken");
        var store = AppearanceStore.ForLowIntegrity(primary, () => throw new InvalidOperationException());
        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Equal("{broken", File.ReadAllText(primary.SettingsFile));
    }

    [Fact]
    public async Task RapidTogglesRetainExplicitInterval()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        var store = new AppearanceStore(paths);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = new AppearanceWriter(async a => { await gate.Task; store.Save(a); }, error => Assert.Null(error));
        writer.Submit(new("en", true, true));
        writer.Submit(new("en", false, true, 12));
        writer.Submit(new("ar", false, false));
        gate.SetResult();
        await writer.Drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new Appearance("ar", false, false, 12), store.Load());
    }

    [Theory]
    [InlineData(0, 0, 0, 0, 1920, 1032, 0, 0, 1920, 1032)]       // Primary monitor, bottom taskbar (48px)
    [InlineData(0, 0, 0, 40, 1920, 1080, 0, 40, 1920, 1040)]     // Top taskbar (40px)
    [InlineData(0, 0, 64, 0, 1920, 1080, 64, 0, 1856, 1080)]     // Left taskbar (64px)
    [InlineData(-1920, 0, -1920, 0, 0, 1032, 0, 0, 1920, 1032)]  // Left secondary monitor, bottom taskbar
    public void MaximizeBounds_RespectMonitorWorkAreaAcrossTaskbarPositions(
        int monLeft, int monTop, int workLeft, int workTop, int workRight, int workBottom,
        int expectedX, int expectedY, int expectedW, int expectedH)
    {
        var bounds = MainWindow.ComputeMaximizeBounds(monLeft, monTop, workLeft, workTop, workRight, workBottom);
        Assert.Equal((expectedX, expectedY, expectedW, expectedH), bounds);
    }

    [Fact]
    public void WindowsStartupRegistration_EnablesDisablesAndRejectsDotnetHostWithoutTouchingRealRegistry()
    {
        var fakeStore = new InMemoryRunKeyStore();
        const string exePath = @"C:\Apps\AI QUOTA MONITOR\AI QUOTA MONITOR.exe";
        var registration = new WindowsStartupRegistration(() => exePath, fakeStore);

        Assert.False(registration.IsEnabled());

        Assert.True(registration.TrySetEnabled(true, out var enableError));
        Assert.Null(enableError);
        Assert.True(registration.IsEnabled());
        Assert.Equal($"\"{exePath}\"", fakeStore.ReadValue(WindowsStartupRegistration.ValueName));

        // Disabling removes the value cleanly and is reversible.
        Assert.True(registration.TrySetEnabled(false, out var disableError));
        Assert.Null(disableError);
        Assert.False(registration.IsEnabled());
        Assert.Null(fakeStore.ReadValue(WindowsStartupRegistration.ValueName));

        // Never register dotnet.exe or non-exe/relative paths.
        var dotnetRegistration = new WindowsStartupRegistration(() => @"C:\Program Files\dotnet\dotnet.exe", fakeStore);
        Assert.False(dotnetRegistration.TrySetEnabled(true, out var dotnetError));
        Assert.NotNull(dotnetError);
        Assert.Null(fakeStore.ReadValue(WindowsStartupRegistration.ValueName));
        Assert.Null(WindowsStartupRegistration.FormatCommand("relative.exe"));
        Assert.Null(WindowsStartupRegistration.FormatCommand(@"C:\Apps\app.dll"));
    }

    [Fact]
    public void AppearanceStore_PersistsStartWithWindowsIndependently()
    {
        using var temp = new TempDirectory();
        var paths = new AppPaths(temp.Path);
        var store = new AppearanceStore(paths);
        store.Save(new Appearance("en", false, true, 5, StartWithWindows: true));
        Assert.True(store.Load().StartWithWindows);
        store.Save(new Appearance("ar", true, false, 5, StartWithWindows: false));
        var reloaded = store.Load();
        Assert.False(reloaded.StartWithWindows);
        Assert.Equal("ar", reloaded.Language);
        Assert.True(reloaded.Pinned);
    }

    private sealed class InMemoryRunKeyStore : IRunKeyStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public string? ReadValue(string valueName) =>
            _values.TryGetValue(valueName, out var value) ? value : null;

        public void WriteValue(string valueName, string value) => _values[valueName] = value;

        public void DeleteValue(string valueName) => _values.Remove(valueName);
    }

    [Fact]
    public void OfficialCliLink_FormatsStatusForEnglishAndArabic()
    {
        var readyEn = OfficialCliLink.FormatStatus(true, true, new Version(1, 5, 30), arabic: false);
        Assert.Equal(("Installed · v1.5.30", true), readyEn);

        var readyAr = OfficialCliLink.FormatStatus(true, true, new Version(1, 5, 30), arabic: true);
        Assert.Equal(("مثبّت · v1.5.30", true), readyAr);

        var readyNoVer = OfficialCliLink.FormatStatus(true, true, new Version(0, 0), arabic: false);
        Assert.Equal(("Installed", true), readyNoVer);
        Assert.False(OfficialCliLink.HasDisplayVersion(AiQuotaMonitor.Providers.CliExecutableInfo.NoVersion));
        Assert.False(OfficialCliLink.HasDisplayVersion(new Version(0, 0)));
        Assert.True(OfficialCliLink.HasDisplayVersion(new Version(1, 5, 30)));

        var pending = OfficialCliLink.FormatStatus(false, true, new Version(1, 5, 30), arabic: false);
        Assert.Equal(("Pending approval · v1.5.30", false), pending);

        var missingEn = OfficialCliLink.FormatStatus(false, false, null, arabic: false);
        Assert.Equal(("Not installed", false), missingEn);

        var missingAr = OfficialCliLink.FormatStatus(false, false, null, arabic: true);
        Assert.Equal(("غير مثبّت", false), missingAr);
    }

    [Theory]
    [InlineData("1.5.30\n", "1.5.30")]
    [InlineData("agy 1.5.30 (win-x64)", "1.5.30")]
    [InlineData("Antigravity CLI v1.6.2\r\n", "1.6.2")]
    [InlineData("", null)]
    [InlineData("no version here", null)]
    public void OfficialCliLink_ParsesCliVersionOutputSafely(string output, string? expected)
    {
        var parsed = OfficialCliLink.TryParseCliVersion(output);
        Assert.Equal(expected, parsed?.ToString());
    }
}
