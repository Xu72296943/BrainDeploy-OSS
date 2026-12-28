using System.IO;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace BrainDeploy;

internal sealed record InstallationLocation(string Path, bool Registered = false);

internal static class InstallationLocations
{
    public static IEnumerable<InstallationLocation> Find(Package package, DeploymentSettings settings,
        string gitPath, bool systemLocations)
    {
        if (package == Package.Git)
        {
            yield return new(settings.Git);
            yield return new(Path.Combine(settings.LocalAppData, "Programs", "Git", "cmd", "git.exe"));
            yield return new(Path.Combine(settings.Home, "Tools", "PortableGit", "cmd", "git.exe"));
        }
        else if (package == Package.Crypt)
        {
            yield return new(settings.GitCrypt);
            yield return new(Path.Combine(settings.Home, "Tools", package.Executable));
            yield return new(Path.Combine(Path.GetDirectoryName(gitPath)!, package.Executable));
            yield return new(Path.Combine(settings.Home, "Tools", "PortableGit", "cmd", package.Executable));
        }
        else
        {
            yield return new(settings.Obsidian);
            yield return new(Path.Combine(settings.LocalAppData, "Obsidian", package.Executable));
        }

        if (!systemLocations)
            yield break;

        if (package != Package.Obsidian && Path.GetPathRoot(settings.Vault) is { } drive)
        {
            yield return new(Path.Combine(drive, "PortableGit", "cmd", package.Executable));
            if (package == Package.Crypt)
                yield return new(Path.Combine(drive, "Tools", package.Executable));
        }
        if (package != Package.Crypt)
        {
            foreach (string root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }.Where(path => path.Length != 0))
                yield return new(package == Package.Git
                    ? Path.Combine(root, "Git", "cmd", "git.exe")
                    : Path.Combine(root, "Obsidian", package.Executable));
        }

        foreach (InstallationLocation location in Registered(package))
            yield return location;
        foreach (string? pathList in new[] { Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.User),
            Environment.GetEnvironmentVariable("Path", EnvironmentVariableTarget.Machine) })
        {
            foreach (string folder in (pathList ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
                if (Normalize(folder) is { } path)
                    yield return new(Path.Combine(path, package.Executable));
        }
    }

    internal static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        string path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
            return null;
        try { return Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or IOException or NotSupportedException) { return null; }
    }

    private static IEnumerable<InstallationLocation> Registered(Package package)
    {
        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            IReadOnlyList<InstallationLocation> locations;
            try { locations = ReadRegistry(package, hive, view); }
            catch (Exception error) when (error is IOException or SecurityException or UnauthorizedAccessException) { continue; }
            foreach (InstallationLocation location in locations)
                yield return location;
        }
    }

    private static List<InstallationLocation> ReadRegistry(Package package, RegistryHive hive, RegistryView view)
    {
        const string windows = @"SOFTWARE\Microsoft\Windows\CurrentVersion";
        using var registry = RegistryKey.OpenBaseKey(hive, view);
        var locations = new List<InstallationLocation>();
        using var appPath = registry.OpenSubKey($@"{windows}\App Paths\{package.Executable}");
        if (Normalize(appPath?.GetValue(null) as string) is { } executable)
            locations.Add(new(executable, true));

        if (package == Package.Git)
        {
            using var git = registry.OpenSubKey(@"SOFTWARE\GitForWindows");
            if (Normalize(git?.GetValue("InstallPath") as string) is { } root)
                locations.Add(new(Path.Combine(root, "cmd", package.Executable), true));
        }

        using var uninstall = registry.OpenSubKey($@"{windows}\Uninstall");
        foreach (string key in uninstall?.GetSubKeyNames() ?? [])
        {
            using var app = uninstall!.OpenSubKey(key);
            string name = app?.GetValue("DisplayName") as string ?? "";
            string pattern = package == Package.Git ? @"^Git(?: for Windows)?(?: version [\d.]+)?$"
                : $"^{Regex.Escape(package.Name)}(?: [\\d.]+)?$";
            if (!Regex.IsMatch(name, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                continue;
            if (Normalize(app?.GetValue("InstallLocation") as string) is { } folder)
                locations.Add(new(package == Package.Git ? Path.Combine(folder, "cmd", package.Executable)
                    : Path.Combine(folder, package.Executable), true));

            string icon = app?.GetValue("DisplayIcon") as string ?? "";
            if (Normalize(Regex.Replace(icon, @",\s*-?\d+\s*$", "")) is { } iconPath &&
                Path.GetFileName(iconPath).Equals(package.Executable, StringComparison.OrdinalIgnoreCase))
                locations.Add(new(iconPath, true));
        }
        return locations;
    }
}
