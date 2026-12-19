// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Diagnostics;
using System.Text;
using Robust.Packaging.Utility;

namespace Content.Packaging;

/// <summary>
/// Replaces the patched sources only in the server publish, without changing the engine checkout.
/// Remove this and the patch when updating to an engine with the upstream fix.
/// </summary>
internal static class ServerEnginePatch
{
    private const string ExpectedEngine = "e9a3c0b1aaa6424f79a9acc28a07e330d6bb4c3f";

    private static readonly HashSet<string> SupportedSources = new(StringComparer.Ordinal)
    {
        "Robust.Server/GameStates/PvsData.cs",
        "Robust.Server/GameStates/PvsSystem.Ack.cs",
        "Robust.Server/GameStates/PvsSystem.Send.cs",
        "Robust.Server/GameStates/PvsSystem.Session.cs",
    };

    public static async Task Publish(ProcessStartInfo publish)
    {
        var engine = Path.GetFullPath("RobustToolbox");
        var patch = Path.GetFullPath("Tools/engine-patches/v299-pvs.patch");
        var targets = Path.GetFullPath("Tools/engine-patches/v299-pvs.targets");
        var revision = await ReadGitText(Git(engine, "rev-parse", "HEAD"));
        if (!string.Equals(revision.Trim(), ExpectedEngine, StringComparison.Ordinal))
            throw new InvalidOperationException("Remove or review the temporary v299 PVS patch for the new engine revision.");

        var sources = Directory.CreateTempSubdirectory("ss14-v299-pvs-");
        try
        {
            await StageSources(engine, sources.FullName, patch);
            publish.ArgumentList.Add($"/p:CustomAfterMicrosoftCommonTargets={targets}");
            publish.ArgumentList.Add($"/p:ArcaneServerPatchSources={sources.FullName}");
            await ProcessHelpers.RunCheck(publish);
        }
        finally
        {
            sources.Delete(recursive: true);
        }
    }

    private static async Task StageSources(string engine, string staging, string patch)
    {
        var stats = await ReadGitText(Git(staging, "apply", "--no-index", "--numstat", "-z", patch));
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in stats.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = entry[(entry.LastIndexOf('\t') + 1)..];
            if (!SupportedSources.Contains(path) || !sources.Add(path))
                throw new InvalidOperationException("The temporary v299 PVS patch includes an unexpected source.");

            var stagedPath = Path.Combine(staging, path);
            Directory.CreateDirectory(Path.GetDirectoryName(stagedPath)!);
            await using var output = File.Create(stagedPath);
            await ReadGit(Git(engine, "show", $"{ExpectedEngine}:{path}"), output);
        }

        if (sources.Count == 0)
            throw new InvalidOperationException("The temporary v299 PVS patch is empty.");

        await ProcessHelpers.RunCheck(Git(staging, "apply", "--no-index", patch));
        foreach (var path in sources)
        {
            if (!File.Exists(Path.Combine(staging, path)))
                throw new InvalidOperationException("The temporary v299 PVS patch must not remove engine sources.");
        }
    }

    private static async Task<string> ReadGitText(ProcessStartInfo info)
    {
        using var buffer = new MemoryStream();
        await ReadGit(info, buffer);
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static async Task ReadGit(ProcessStartInfo info, Stream output)
    {
        info.RedirectStandardOutput = true;
        using var process = Process.Start(info)
            ?? throw new InvalidOperationException("Could not run Git for the temporary v299 PVS patch.");
        await process.StandardOutput.BaseStream.CopyToAsync(output);
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Could not prepare the temporary v299 PVS patch (git exited with {process.ExitCode}).");
    }

    private static ProcessStartInfo Git(string directory, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false };
        // Do not let inherited Git settings direct the temporary apply into a checkout.
        info.Environment.Remove("GIT_DIR");
        info.Environment.Remove("GIT_WORK_TREE");
        info.Environment.Remove("GIT_COMMON_DIR");
        info.Environment.Remove("GIT_INDEX_FILE");
        info.Environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(directory)!;
        info.ArgumentList.Add($"--work-tree={directory}");
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        return info;
    }
}
