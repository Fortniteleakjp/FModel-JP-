using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Serilog;

namespace FModel.Framework;

/// <summary>
/// Finds the shipping executable static mapping generation reads, from the game FModel has loaded, without asking.
/// <list type="bullet">
/// <item>An archive directory on disk: its project's Binaries\Win64, walking up from the paks</item>
/// <item>No directory (Fortnite [LIVE] reads a manifest): the Epic Games Launcher installation holding the project</item>
/// </list>
/// A Binaries\Win64 folder often has several executables (Fortnite: FortniteClient-Win64-Shipping.exe next to
/// UnrealEditorFortnite-Win64-Shipping.exe and anti-cheat launchers), so the game's own one is picked instead of giving up.
/// </summary>
public static class ShippingExecutableLocator
{
    private static readonly string LauncherInstalledPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");

    /// <param name="archiveDirectory">the loaded game directory (UserSettings CurrentDir.GameDirectory)</param>
    /// <param name="projectName">the loaded project, e.g. FortniteGame, to find an installation when there is no directory</param>
    /// <exception cref="FileNotFoundException">no shipping executable could be found</exception>
    public static string Find(string archiveDirectory, string projectName)
    {
        var tried = new List<string>();

        if (!string.IsNullOrWhiteSpace(archiveDirectory) && Directory.Exists(archiveDirectory))
        {
            for (var directory = new DirectoryInfo(archiveDirectory); directory != null; directory = directory.Parent)
            {
                if (Search(directory, tried) is { } executable)
                    return executable;
            }
        }

        if (!string.IsNullOrWhiteSpace(projectName))
        {
            foreach (var installation in EnumerateLauncherInstallations())
            {
                if (Search(new DirectoryInfo(Path.Combine(installation, projectName)), tried) is { } executable)
                    return executable;
            }
        }

        throw new FileNotFoundException(tried.Count == 0
            ? $"No Binaries\\Win64 folder was found for '{archiveDirectory}' ({projectName})."
            : $"No shipping executable was found in: {string.Join(", ", tried)}.");
    }

    /// <summary>
    /// The executable of <paramref name="project"/>'s Binaries\Win64, the game's own one first
    /// </summary>
    private static string Search(DirectoryInfo project, List<string> tried)
    {
        var binaries = Path.Combine(project.FullName, "Binaries", "Win64");
        if (!Directory.Exists(binaries))
            return null;
        tried.Add(binaries);

        string[] preferred = [$"{project.Name}-Win64-Shipping.exe", $"{project.Name}.exe"];
        foreach (var name in preferred)
        {
            var path = Path.Combine(binaries, name);
            if (File.Exists(path))
                return path;
        }

        var candidates = Directory.EnumerateFiles(binaries, "*-Shipping.exe")
            .Select(path => new FileInfo(path))
            // editors (UEFN) are modular and launchers/anti-cheat wrappers hold no reflection data
            .Where(file => !file.Name.StartsWith("UnrealEditor", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (candidates.Count == 0)
            return null;

        var picked = candidates
            .OrderByDescending(file => file.Name.Contains("Client", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(file => file.Length)
            .First();
        if (candidates.Count > 1)
            Log.Information("Picked {Executable} among {Count} shipping executables in {Directory}", picked.Name, candidates.Count, binaries);
        return picked.FullName;
    }

    /// <summary>
    /// Install folders the Epic Games Launcher knows (ProgramData\Epic\UnrealEngineLauncher\LauncherInstalled.dat)
    /// </summary>
    private static IEnumerable<string> EnumerateLauncherInstallations()
    {
        List<string> locations = [];
        try
        {
            if (!File.Exists(LauncherInstalledPath))
                return locations;

            using var document = JsonDocument.Parse(File.ReadAllText(LauncherInstalledPath));
            if (!document.RootElement.TryGetProperty("InstallationList", out var list) || list.ValueKind != JsonValueKind.Array)
                return locations;

            foreach (var installation in list.EnumerateArray())
            {
                if (installation.TryGetProperty("InstallLocation", out var location) && location.ValueKind == JsonValueKind.String &&
                    location.GetString() is { Length: > 0 } path && Directory.Exists(path))
                    locations.Add(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning(e, "Could not read the Epic Games Launcher installations");
        }

        return locations.Distinct(StringComparer.OrdinalIgnoreCase);
    }
}
