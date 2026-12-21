using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using AiQuotaMonitor.Models;
using AiQuotaMonitor.Services;

namespace AiQuotaMonitor.Presentation;

// Only the settings file is needed to use the window. Never enumerate accounts here.
internal readonly record struct Appearance(string Language, bool Pinned, bool Tray, int? Minutes = null, bool StartWithWindows = false)
{
    public static Appearance From(AppSettings settings) =>
        new(settings.Language, settings.AlwaysOnTop, settings.CloseToTray, null, settings.StartWithWindows);

    public AppSettings Merge(AppSettings current) => new()
    {
        SchemaVersion = current.SchemaVersion,
        RefreshIntervalMinutes = Minutes ?? current.RefreshIntervalMinutes,
        StartWithWindows = StartWithWindows,
        Language = Language,
        AlwaysOnTop = Pinned,
        CloseToTray = Tray
    };
}

// Dispatcher-owned: at most one disk write and one coalesced pending value.
internal sealed class AppearanceWriter(Func<Appearance, Task> save, Action<Exception?> report)
{
    private Appearance? _pending;
    public Task Drain { get; private set; } = Task.CompletedTask;

    public void Submit(Appearance value)
    {
        _pending = value with { Minutes = value.Minutes ?? _pending?.Minutes };
        if (Drain.IsCompleted) Drain = FlushAsync();
    }

    private async Task FlushAsync()
    {
        while (_pending is { } next)
        {
            _pending = null;
            Exception? failure = null;
            try { await save(next); }
            catch (Exception e) { failure = e; }
            if (_pending is null) report(failure);
        }
    }
}

internal sealed class AppearanceStore(AppPaths paths)
{
    private readonly SettingsStore _store = new(paths.SettingsFile);

    // Keep account storage and normal desktop settings separate from Low integrity UI preferences.
    public static AppearanceStore ForUser(AppPaths primary)
    {
        if (!IsLowIntegrity()) return new(primary);
        App.Log.Record(Operation.LowIntegrity);
        return ForLowIntegrity(primary, LocalLow);
    }

    internal static AppearanceStore ForLowIntegrity(AppPaths primary, Func<string> localLow)
    {
        AccountSession.ValidateStorage(primary, false);
        try
        {
            _ = File.GetAttributes(primary.SettingsFile);
            return new(primary); // Never mask existing settings, including unreadable or corrupt ones.
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }

        var root = localLow();
        if (!Path.IsPathFullyQualified(root)) throw new IOException("LocalLow unavailable.");
        return new(new AppPaths(Path.Combine(root, "AI QUOTA MONITOR")));
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token,
        int type, IntPtr buffer, int length, out int required);

    private static bool IsLowIntegrity()
    {
        const int tokenIntegrityLevel = 25;
        using var user = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        // TOKEN_MANDATORY_LABEL contains a pointer to the integrity SID in the same buffer.
        const int size = 128;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(user.AccessToken, tokenIntegrityLevel, buffer, size, out _))
                return false;
            return new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value == "S-1-16-4096";
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, IntPtr token, out IntPtr path);

    private static string LocalLow()
    {
        var id = new Guid("A520A1A4-1780-4FF6-BD18-167343C5AF16");
        int result = SHGetKnownFolderPath(in id, 0, IntPtr.Zero, out var path);
        try
        {
            Marshal.ThrowExceptionForHR(result);
            return Marshal.PtrToStringUni(path) ?? throw new IOException("LocalLow unavailable.");
        }
        finally { Marshal.FreeCoTaskMem(path); }
    }

    public Appearance Load()
    {
        AccountSession.ValidateStorage(paths, false);
        var saved = _store.Load();
        return Appearance.From(saved) with { Minutes = saved.RefreshIntervalMinutes };
    }

    public void Save(Appearance value)
    {
        var stage = Operation.SettingsFolder;
        try
        {
            AccountSession.ValidateStorage(paths, false);
            System.IO.Directory.CreateDirectory(paths.RootDirectory);
            AccountSession.ValidateStorage(paths, false);
            stage = Operation.SettingsCommit;
            var written = _store.Update(value.Merge);
            stage = Operation.SettingsVerify;
            if (!System.IO.File.Exists(paths.SettingsFile) ||
                Load() != (value with { Minutes = written.RefreshIntervalMinutes }))
                throw new System.IO.IOException("Settings verification failed.");
        }
        catch (Exception error)
        {
            App.Log.Record(stage, error);
            throw;
        }
    }
}
