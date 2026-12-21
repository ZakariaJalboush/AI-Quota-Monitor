using System.IO;

namespace AiQuotaMonitor.Tests.Support;

internal static class TestRepository
{
    public static string Root { get; } = FindRoot();

    public static string ProductionSourceDirectory =>
        Path.Combine(Root, "src", "AiQuotaMonitor");

    /// <summary>
    /// Returns production source lines with comment-only lines removed. This is a simple
    /// supplementary tripwire, not a C# parser: it deliberately errs toward flagging code and
    /// never treats a static scan as proof of runtime isolation.
    /// </summary>
    public static IEnumerable<(string File, int Line, string Text)> ProductionCodeLines()
    {
        foreach (var file in Directory.EnumerateFiles(
            ProductionSourceDirectory,
            "*.cs",
            SearchOption.AllDirectories))
        {
            if (IsBuildOutput(file))
            {
                continue;
            }

            var inBlockComment = false;
            var lines = File.ReadAllLines(file);

            for (var index = 0; index < lines.Length; index++)
            {
                var trimmed = lines[index].TrimStart();

                if (inBlockComment)
                {
                    if (trimmed.Contains("*/", StringComparison.Ordinal))
                    {
                        inBlockComment = false;
                    }

                    continue;
                }

                if (trimmed.StartsWith("/*", StringComparison.Ordinal))
                {
                    if (!trimmed.Contains("*/", StringComparison.Ordinal))
                    {
                        inBlockComment = true;
                    }

                    continue;
                }

                if (trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                yield return (file, index + 1, lines[index]);
            }
        }
    }

    private static bool IsBuildOutput(string path)
    {
        var segments = path.Split(
            new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);

        return segments.Any(segment =>
            string.Equals(segment, "obj", StringComparison.OrdinalIgnoreCase)
            || string.Equals(segment, "bin", StringComparison.OrdinalIgnoreCase));
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AiQuotaMonitor.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("The repository root could not be located.");
    }
}
