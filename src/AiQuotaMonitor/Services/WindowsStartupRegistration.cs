using System.IO;
using Microsoft.Win32;

namespace AiQuotaMonitor.Services;

/// <summary>
/// Manages optional per-user Windows sign-in startup registration under HKCU\...\Run.
/// OWNER AUTHORIZATION 2026-12-16: owner requested opt-in, reversible Start with Windows
/// in Settings without administrator rights. Tests must inject an in-memory IRunKeyStore
/// so unit tests never touch the host Windows Registry.
/// </summary>
public interface IStartupRegistration
{
    bool IsEnabled();
    bool TrySetEnabled(bool enabled, out Exception? error);
}

public interface IRunKeyStore
{
    string? ReadValue(string valueName);
    void WriteValue(string valueName, string value);
    void DeleteValue(string valueName);
}

public sealed class WindowsStartupRegistration : IStartupRegistration
{
    public const string RunSubKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "AI QUOTA MONITOR";

    private readonly Func<string?> _executablePathProvider;
    private readonly IRunKeyStore _store;

    public WindowsStartupRegistration(
        Func<string?>? executablePathProvider = null,
        IRunKeyStore? store = null)
    {
        _executablePathProvider = executablePathProvider ?? (() => Environment.ProcessPath);
        _store = store ?? new CurrentUserRunKeyStore();
    }

    public static string? FormatCommand(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath))
            return null;

        string fullPath;
        try
        {
            if (!Path.IsPathFullyQualified(executablePath))
                return null;
            fullPath = Path.GetFullPath(executablePath);
        }
        catch (Exception)
        {
            return null;
        }

        if (!fullPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;

        var fileName = Path.GetFileName(fullPath);
        if (string.Equals(fileName, "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return null;

        return $"\"{fullPath}\"";
    }

    public static bool MatchesCommand(string? registeredValue, string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(registeredValue))
            return false;

        var expected = FormatCommand(executablePath);
        if (expected is null)
            return false;

        var normalized = registeredValue.Trim();
        var unquotedExpected = expected[1..^1];
        return string.Equals(normalized, expected, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, unquotedExpected, StringComparison.OrdinalIgnoreCase);
    }

    public bool IsEnabled()
    {
        try
        {
            var registered = _store.ReadValue(ValueName);
            return MatchesCommand(registered, _executablePathProvider());
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool TrySetEnabled(bool enabled, out Exception? error)
    {
        error = null;
        try
        {
            if (enabled)
            {
                var command = FormatCommand(_executablePathProvider());
                if (command is null)
                {
                    error = new InvalidOperationException("Standalone application executable path is unavailable.");
                    return false;
                }

                _store.WriteValue(ValueName, command);
                return MatchesCommand(_store.ReadValue(ValueName), _executablePathProvider());
            }

            _store.DeleteValue(ValueName);
            return string.IsNullOrWhiteSpace(_store.ReadValue(ValueName));
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    private sealed class CurrentUserRunKeyStore : IRunKeyStore
    {
        public string? ReadValue(string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: false);
            return key?.GetValue(valueName) as string;
        }

        public void WriteValue(string valueName, string value)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: true)
                ?? throw new IOException("Windows Run registry key is unavailable.");
            key.SetValue(valueName, value, RegistryValueKind.String);
        }

        public void DeleteValue(string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunSubKeyPath, writable: true);
            key?.DeleteValue(valueName, throwOnMissingValue: false);
        }
    }
}
