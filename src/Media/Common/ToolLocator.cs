namespace Media.Common;

public static class ToolLocator
{
    public static string? ResolveTool(string name)
    {
        var exeName = OperatingSystem.IsWindows() ? $"{name}.exe" : name;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // Ignore malformed PATH entries
            }
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
            {
                var wingetLink = Path.Combine(localAppData, "Microsoft", "WinGet", "Links", exeName);
                if (File.Exists(wingetLink))
                    return wingetLink;

                var pkgRoot = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(pkgRoot))
                {
                    try
                    {
                        var found = Directory.EnumerateFiles(pkgRoot, exeName, SearchOption.AllDirectories)
                            .FirstOrDefault();
                        if (found is not null)
                            return found;
                    }
                    catch
                    {
                        // Ignore inaccessible package subdirectories
                    }
                }
            }
        }

        return null;
    }

    public static string? ResolveMkvPropEdit()
    {
        var found = ResolveTool("mkvpropedit");
        if (found is not null)
            return found;

        if (OperatingSystem.IsWindows())
        {
            string[] commonPaths =
            [
                @"C:\Program Files\MKVToolNix\mkvpropedit.exe",
                @"C:\Program Files (x86)\MKVToolNix\mkvpropedit.exe"
            ];
            foreach (var candidate in commonPaths)
            {
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return null;
    }
}
