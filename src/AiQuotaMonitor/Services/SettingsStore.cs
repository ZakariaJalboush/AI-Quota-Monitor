using System.IO;
using AiQuotaMonitor.Models;

namespace AiQuotaMonitor.Services;

/// <summary>
/// Loads and saves non-secret application settings. A missing file yields defaults;
/// a corrupt or unsupported file is reported instead of being silently overwritten.
/// </summary>
public sealed class SettingsStore
{
    private readonly string _filePath;

    public SettingsStore(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new ArgumentException("Settings file path is required.", nameof(filePath));
        }

        _filePath = Path.GetFullPath(filePath);
    }

    public AppSettings Load()
    {
        if (!File.Exists(_filePath))
        {
            return new AppSettings();
        }

        var settings = AtomicJsonFile.Read<AppSettings>(_filePath);
        try
        {
            settings.Validate();
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Settings failed validation.", ex);
        }

        return settings;
    }

    public void Save(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.Validate();
        AtomicJsonFile.Write(_filePath, settings);
    }

    /// <summary>
    /// Applies a read-modify-write mutation while holding the file lock, so concurrent updates
    /// to different settings cannot overwrite each other with stale values.
    /// </summary>
    public AppSettings Update(Func<AppSettings, AppSettings> mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        return AtomicJsonFile.WithLock(_filePath, () =>
        {
            var current = Load();
            var updated = mutation(current)
                ?? throw new InvalidOperationException("The settings update returned no value.");

            updated.Validate();
            AtomicJsonFile.Write(_filePath, updated);

            return updated;
        });
    }
}
