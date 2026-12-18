using System.IO;

namespace AppRoute.UI;

/// <summary>
/// Locates the standalone AppRouteTestApp.exe binary across installed and development layouts.
/// </summary>
public static class TestBenchLocator
{
    public const string ExecutableFileName = "AppRouteTestApp.exe";

    public static bool IsTestBenchExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            return string.Equals(Path.GetFileName(path.Trim()), ExecutableFileName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string? FindExecutablePath()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>();

        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            var fullBase = Path.GetFullPath(baseDir);
            var parent = Directory.GetParent(fullBase.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;

            if (!string.IsNullOrWhiteSpace(parent))
                candidates.Add(Path.Combine(parent, "TestBench", ExecutableFileName));

            candidates.Add(Path.Combine(fullBase, "TestBench", ExecutableFileName));
            candidates.Add(Path.Combine(fullBase, ExecutableFileName));

            // Walk upward in development/repo environments to locate `test application\run\AppRouteTestApp.exe`.
            var cur = new DirectoryInfo(fullBase);
            for (var depth = 0; depth < 7 && cur is not null; depth++)
            {
                candidates.Add(Path.Combine(cur.FullName, "test application", "run", ExecutableFileName));
                candidates.Add(Path.Combine(cur.FullName, "test application", "bin", "Release", "net10.0-windows", ExecutableFileName));
                candidates.Add(Path.Combine(cur.FullName, "test application", "bin", "Debug", "net10.0-windows", ExecutableFileName));
                candidates.Add(Path.Combine(cur.FullName, "TestBench", ExecutableFileName));
                cur = cur.Parent;
            }
        }

        foreach (var path in candidates)
        {
            try
            {
                if (File.Exists(path))
                    return Path.GetFullPath(path);
            }
            catch { }
        }

        return null;
    }
}
