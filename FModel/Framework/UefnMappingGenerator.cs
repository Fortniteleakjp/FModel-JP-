using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.MappingsProvider.Usmap;
using FModel.Services;
using Serilog;

namespace FModel.Framework;

/// <summary>
/// Static mappings for Fortnite. Its client executable is protected and can't be read statically, so like fnexportAPIv2 the
/// mapping comes from the UEFN modules installed next to it (UnrealEditorFortnite-Engine/Common-Win64-Shipping.dll),
/// through fnexportAPIv2's UEFNStaticMappingsGenerator.exe. The generator also fills the row structs only the game has
/// (RowStructInferrer.exe next to it), so the result matches what the API generates.
/// </summary>
public static class UefnMappingGenerator
{
    public const string GeneratorName = "UEFNStaticMappingsGenerator.exe";
    private const string EngineModule = "UnrealEditorFortnite-Engine-Win64-Shipping.dll";
    private const string CommonModule = "UnrealEditorFortnite-Common-Win64-Shipping.dll";
    private const string VersionFile = "UnrealEditorFortnite-Win64-Shipping.version";

    // building the type tables and guessing the row structs of a whole Fortnite install takes a couple of minutes
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(30);

    /// <summary>Whether <paramref name="binariesDirectory"/> (a Binaries\Win64 folder) holds the UEFN modules</summary>
    public static bool IsUefnInstall(string binariesDirectory)
        => !string.IsNullOrEmpty(binariesDirectory) &&
           new[] { EngineModule, CommonModule, VersionFile }.All(file => File.Exists(Path.Combine(binariesDirectory, file)));

    /// <summary>
    /// The generator: USMAP_GENERATOR_PATH, the one bundled in FModel's MappingsGenerator folder, next to FModel or in its
    /// data folder, or a fnexportAPIv2 checkout (libs, then MappingsGenerator\build) on any fixed drive
    /// </summary>
    public static string FindGenerator()
    {
        var configured = Environment.GetEnvironmentVariable("USMAP_GENERATOR_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return Path.GetFullPath(configured);

        List<string> candidates =
        [
            // bundled with FModel-JP (the release ZIP builds it from fnexportAPIv2), RowStructInferrer.exe next to it
            Path.Combine(AppContext.BaseDirectory, "MappingsGenerator", GeneratorName),
            Path.Combine(AppContext.BaseDirectory, GeneratorName),
            Path.Combine(CacheService.DataDirectory, GeneratorName)
        ];
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady))
        {
            var checkout = Path.Combine(drive.RootDirectory.FullName, "fnexportAPIv2");
            candidates.Add(Path.Combine(checkout, "libs", GeneratorName));
            candidates.Add(Path.Combine(checkout, "MappingsGenerator", "build", GeneratorName));
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>The installed build, "++Fortnite+Release-43.12-CL-60598086", from the UEFN .version file</summary>
    public static string ReadBuild(string binariesDirectory)
    {
        using var version = JsonDocument.Parse(File.ReadAllText(Path.Combine(binariesDirectory, VersionFile)));
        var root = version.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("BranchName", out var branch) || branch.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(branch.GetString()) ||
            !root.TryGetProperty("Changelist", out var changelist) || !changelist.TryGetInt64(out var cl) || cl <= 0)
            throw new InvalidDataException("The UEFN version file has no valid branch or changelist.");
        return $"{branch.GetString()}-CL-{cl}";
    }

    /// <returns>the generated .usmap in <paramref name="mappingsDirectory"/></returns>
    public static async Task<string> GenerateAsync(string generator, string binariesDirectory, string mappingsDirectory,
        EUsmapCompressionMethod compression, CancellationToken cancellationToken = default)
    {
        var (argument, suffix) = compression switch
        {
            EUsmapCompressionMethod.ZStandard => ("zstd", "_zs"),
            EUsmapCompressionMethod.Brotli => ("brotli", "_br"),
            EUsmapCompressionMethod.None => ("none", ""),
            _ => throw new NotSupportedException($"{compression} mappings can't be generated from UEFN.")
        };

        var build = ReadBuild(binariesDirectory);
        var directory = Directory.CreateDirectory(mappingsDirectory).FullName;
        var fileName = string.Join("_", (build + suffix + ".usmap").Split(Path.GetInvalidFileNameChars()));
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.usmap");

        try
        {
            var start = new ProcessStartInfo(generator)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = Path.GetDirectoryName(generator)!
            };
            // without --no-infer the generator runs the RowStructInferrer.exe next to it on the installed game
            foreach (var value in new[] { "--dir", binariesDirectory, "--out", temporary, "--compression", argument, "--no-wait" })
                start.ArgumentList.Add(value);

            Log.Information("Generating {Build} mapping with {Generator} from {Directory}", build, generator, binariesDirectory);
            using var process = new Process { StartInfo = start };
            var output = new StringBuilder();
            process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
            if (!process.Start())
                throw new InvalidOperationException("Could not start the UEFN mapping generator.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var timeout = new CancellationTokenSource(Timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* already exited */ }
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"UEFN mapping generation exceeded {Timeout.TotalMinutes:F0} minutes.");
            }

            string log;
            lock (output) log = output.ToString();
            Log.Information("UEFN mapping generator output:{NewLine}{Output}", Environment.NewLine, log.TrimEnd());
            if (process.ExitCode != 0 || !File.Exists(temporary))
                throw new InvalidOperationException($"The UEFN mapping generator failed (exit code {process.ExitCode}).");

            if (!string.Equals(build, ReadBuild(binariesDirectory), StringComparison.Ordinal))
                throw new InvalidOperationException("Fortnite was updated during the mapping generation, generate it again.");

            // read back before replacing anything
            await using (var stream = File.OpenRead(temporary))
            {
                var mappings = new UsmapParser(stream, comparer: StringComparer.Ordinal).Mappings;
                if (mappings is not { Types.Count: > 0 })
                    throw new InvalidDataException("The generated mapping holds no types.");
                Log.Information("Generated {Build} mapping holds {Types} types and {Enums} enums", build, mappings.Types.Count, mappings.Enums.Count);
            }

            var path = Path.Combine(directory, fileName);
            File.Move(temporary, path, overwrite: true);
            return path;
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning(e, "Could not remove temporary mapping {Path}", temporary);
            }
        }
    }
}
