using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;

namespace AiQuotaMonitor.Services;

/// <summary>
/// Small JSON files with atomic replacement: the new content is fully written and flushed
/// to a temporary file in the same directory, then moved over the destination. A failed
/// write therefore leaves the previous file untouched.
///
/// Same-path operations are serialized in-process, and readers open with FileShare.Delete so
/// a concurrent atomic replacement cannot fail on a sharing violation. <see cref="WithLock"/>
/// extends the same lock across a read-modify-write sequence used by the store Update methods.
/// </summary>
internal static class AtomicJsonFile
{
    public const long MaxFileBytes = 1024 * 1024;

    private static readonly ConcurrentDictionary<string, object> PathLocks =
        new(StringComparer.OrdinalIgnoreCase);

    public static T Read<T>(string path) where T : class
    {
        var fullPath = Path.GetFullPath(path);

        lock (GetLock(fullPath))
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                throw new FileNotFoundException("JSON file does not exist.", fullPath);
            }

            if (info.Length > MaxFileBytes)
            {
                throw new InvalidDataException("JSON file is larger than the supported limit.");
            }

            using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete);

            try
            {
                return JsonSerializer.Deserialize<T>(stream, StorageJson.Options)
                    ?? throw new InvalidDataException("JSON file did not contain a value.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("JSON file is not valid for its expected schema.", ex);
            }
        }
    }

    public static void Write<T>(string path, T value) where T : class
    {
        ArgumentNullException.ThrowIfNull(value);

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("Target path has no directory.");

        lock (GetLock(fullPath))
        {
            Directory.CreateDirectory(directory);

            var tempPath = Path.Combine(
                directory,
                "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                using (var stream = new FileStream(
                    tempPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 4096,
                    FileOptions.WriteThrough))
                {
                    JsonSerializer.Serialize(stream, value, StorageJson.Options);
                    stream.Flush(flushToDisk: true);
                }

                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (IOException)
                    {
                        // Best-effort cleanup only; the destination file is never affected.
                    }
                }
            }
        }
    }

    private static object GetLock(string fullPath) =>
        PathLocks.GetOrAdd(fullPath, static _ => new object());

    /// <summary>
    /// Holds the same per-path lock used by <see cref="Read{T}"/> and <see cref="Write{T}"/>
    /// across a read-modify-write sequence. The lock is reentrant, so the inner operations are safe.
    /// </summary>
    internal static T WithLock<T>(string path, Func<T> action)
    {
        ArgumentNullException.ThrowIfNull(action);

        var fullPath = Path.GetFullPath(path);
        lock (GetLock(fullPath))
        {
            return action();
        }
    }
}
