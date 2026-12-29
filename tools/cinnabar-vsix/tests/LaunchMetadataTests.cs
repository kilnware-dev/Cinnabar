using System;
using System.IO;
using Cinnabar.Tools;
using Newtonsoft.Json.Linq;

internal static class LaunchMetadataTests
{
    private static void Require(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }

    private static JObject Config(long revision, string target, string executable, string directory, bool runnable) =>
        new JObject
        {
            ["configurationRevision"] = revision,
            ["target"] = target,
            ["profile"] = "debug",
            ["platform"] = "host",
            ["launchArtifact"] = executable,
            ["launchWorkingDirectory"] = directory,
            ["launchRunnable"] = runnable
        };

    private static int Main()
    {
        var state = new ConfigurationState<object>();
        var first = new object();
        var second = new object();
        string directory = Path.GetTempPath();
        string executable = Path.Combine(directory, "cinnabar-" + Guid.NewGuid().ToString("N") + ".exe");
        File.WriteAllBytes(executable, new byte[] { 0 });
        try
        {
            state.Connect(first);
            Require(state.Update(first, Config(1, "triangle", executable, directory, true)), "initial configuration");
            var selected = state.Current;
            Require(selected.Launch.Present && selected.Launch.CanLaunch, "existing product metadata valid");
            Require(state.Matches(first, selected), "same connection and configuration");
            Require(state.Update(first, Config(2, "triangle", executable, directory, true)), "new equivalent selection");
            Require(state.Matches(first, selected), "equivalent newer selection does not cancel launch");
            Require(!state.Update(first, Config(1, "old", executable, directory, true)), "stale revision rejected");
            Require(state.Update(first, Config(3, "voxel", executable, directory, true)), "new target accepted");
            Require(!state.Matches(first, selected), "changed target invalidates pending launch");
            Require(state.Update(first, Config(4, "library", "", "", false)), "non-runnable metadata accepted");
            Require(state.Current.Launch.Present && !state.Current.Launch.CanLaunch, "no legacy fallback for a library");
            Require(state.Update(first, Config(5, "invalid", "relative.exe", directory, true)), "malformed path packet");
            Require(state.Current.Launch.Present && !state.Current.Launch.CanLaunch, "relative executable rejected");
            Require(state.Update(first, Config(6, "missing", executable + ".missing", directory, true)), "missing artifact packet");
            Require(state.Current.Launch.Present && !state.Current.Launch.CanLaunch, "missing artifact metadata retained for authoritative wait");

            state.Connect(second);
            Require(state.Current == null && !state.Matches(first, selected), "new connection invalidates old snapshot");
            Require(!state.Update(first, Config(100, "stale", executable, directory, true)), "old RPC cannot publish");
            Require(state.Update(second, new JObject { ["target"] = "legacy" }), "old compiler configuration");
            Require(!state.Current.Launch.Present, "missing metadata identified as legacy");
            Require(!state.Disconnect(first), "old disconnection cannot clear new connection");
            Require(state.Update(second, new JObject { ["target"] = "partial", ["launchRunnable"] = true }), "partial metadata");
            Require(state.Current.Launch.Present && !state.Current.Launch.CanLaunch, "partial metadata cannot launch or fallback");
            Require(state.Disconnect(second) && state.Current == null, "active disconnection clears configuration");
            Console.WriteLine("Cinnabar cached Run/F5 launch metadata passed.");
            return 0;
        }
        finally { File.Delete(executable); }
    }
}
