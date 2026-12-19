// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Diagnostics;
using Robust.Packaging.Utility;

namespace Content.Packaging;

/// <summary>
/// Applies the temporary v299 snapshot fix only while publishing the server engine.
/// Remove this and the patch when updating to an engine with the upstream fix.
/// </summary>
internal static class ServerEnginePatch
{
    private const string ExpectedEngine = "e9a3c0b1aaa6424f79a9acc28a07e330d6bb4c3f";

    public static async Task Publish(ProcessStartInfo publish)
    {
        var engine = Path.GetFullPath("RobustToolbox");
        var patch = Path.GetFullPath("Tools/engine-patches/v299-pvs.patch");
        var inspect = Git(engine, "rev-parse", "HEAD");
        inspect.RedirectStandardOutput = true;
        using var git = Process.Start(inspect)
            ?? throw new InvalidOperationException("Could not check the server engine revision.");
        var revision = (await git.StandardOutput.ReadToEndAsync()).Trim();
        await git.WaitForExitAsync();
        if (git.ExitCode != 0 || !string.Equals(revision, ExpectedEngine, StringComparison.Ordinal))
            throw new InvalidOperationException("Remove or review the temporary v299 PVS patch for the new engine revision.");

        await ProcessHelpers.RunCheck(Git(engine, "apply", patch));
        try
        {
            await ProcessHelpers.RunCheck(publish);
        }
        finally
        {
            await ProcessHelpers.RunCheck(Git(engine, "apply", "--reverse", patch));
        }
    }

    private static ProcessStartInfo Git(string engine, params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = engine, UseShellExecute = false };
        info.ArgumentList.Add($"--work-tree={engine}");
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        return info;
    }
}
