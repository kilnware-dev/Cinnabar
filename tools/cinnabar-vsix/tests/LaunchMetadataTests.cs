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

    private static void CheckLeasedResponse()
    {
        var root = Path.Combine(Path.GetTempPath(), "CinnabarLeaseProof-" + Guid.NewGuid().ToString("N"));
        var output = Path.Combine(root, "debug");
        var sibling = Path.Combine(root, "release");
        Directory.CreateDirectory(output);
        Directory.CreateDirectory(sibling);
        var image = Path.Combine(output, ".crucible-exe-123456789.exe");
        var foreign = Path.Combine(sibling, ".crucible-exe-123456789.exe");
        var canonical = Path.Combine(output, "triangle.exe");
        var badGeneration = Path.Combine(output, ".crucible-exe-not-an-id.exe");
        foreach (var path in new[] { image, foreign, canonical, badGeneration }) File.WriteAllBytes(path, new byte[] { 1 });
        try
        {
            var state = new ConfigurationState<object>();
            var rpc = new object();
            state.Connect(rpc);
            var modern = Config(1, "triangle", "", root, true);
            modern["launchRequiresLease"] = true;
            modern["launchOutputDirectory"] = output;
            Require(state.Update(rpc, modern), "modern configuration acknowledged");
            var selected = state.Current;
            Require(selected.Launch.Present && selected.Launch.RequiresLease && selected.Launch.CanLaunch,
                "lease metadata is a destination, not a fixed artifact");
            var response = new JObject { ["target"]="triangle", ["profile"]="debug", ["platform"]="host",
                ["success"]=true, ["runnable"]=true, ["awaitedBuild"]=false, ["buildRevision"]="77",
                ["launchLease"]="1234", ["executable"]=image, ["workingDirectory"]=root };
            Require(LaunchResponse.TryResolve(selected, response, out var actual, out var working, out _) &&
                actual==image && working==root, "exact idle leased generation");
            var waited = (JObject)response.DeepClone(); waited["awaitedBuild"] = true;
            Require(LaunchResponse.TryResolve(selected, waited, out _, out _, out _), "waited leased generation");
            void Reject(string field, JToken value, string name)
            {
                var changed = (JObject)response.DeepClone();
                if (value == null) changed.Remove(field); else changed[field] = value;
                Require(!LaunchResponse.TryResolve(selected, changed, out _, out _, out _), name);
            }
            Reject("launchLease", null, "missing lease");
            Reject("launchLease", "", "empty lease");
            Reject("launchLease", "not-numeric", "malformed lease");
            Reject("buildRevision", null, "idle missing revision");
            Reject("buildRevision", " ", "idle empty revision");
            Reject("target", "other", "wrong target");
            Reject("profile", "release", "wrong profile");
            Reject("platform", "linux", "wrong platform");
            Reject("success", false, "failed publication");
            Reject("runnable", false, "not executable");
            Reject("executable", canonical, "convenience app.exe is not a lease image");
            Reject("executable", foreign, "foreign generation output directory");
            Reject("executable", badGeneration, "non-generation image name");
            Reject("workingDirectory", sibling, "wrong working directory");
            Reject("executable", ".crucible-exe-123456789.exe", "relative artifact");
            Reject("executable", Path.Combine(output, ".crucible-exe-999999.exe"), "missing generation");
            Require(LaunchResponse.LeaseToken(response)=="1234", "received lease remains identifiable for cancellation cleanup");
            var equivalent = (JObject)modern.DeepClone(); equivalent["configurationRevision"] = 2;
            Require(state.Update(rpc, equivalent) && state.Matches(rpc, selected), "same destination preserves waiting request");
            var changedOutput = (JObject)equivalent.DeepClone(); changedOutput["configurationRevision"] = 3;
            changedOutput["launchOutputDirectory"] = sibling;
            Require(state.Update(rpc, changedOutput) && !state.Matches(rpc, selected), "output directory changes invalidate lease request");
            var malformed = (JObject)modern.DeepClone(); malformed["launchRequiresLease"]="true";
            Require(!LaunchResponse.TryResolve(new ConfigurationSnapshot<object>(rpc, malformed), response, out _, out _, out _), "malformed lease mode never falls back");
            var legacy = Config(4, "triangle", canonical, root, true);
            var old = new ConfigurationSnapshot<object>(rpc, legacy);
            Require(!LaunchResponse.TryResolve(old, response, out _, out _, out _), "unacknowledged leased response rejected by legacy snapshot");
            var fixedResponse = (JObject)response.DeepClone(); fixedResponse.Remove("launchLease"); fixedResponse.Remove("buildRevision");
            fixedResponse["executable"] = canonical;
            Require(LaunchResponse.TryResolve(old, fixedResponse, out _, out _, out _), "older idle fixed-path compiler remains compatible");
        }
        finally
        {
            foreach (var path in new[] { image, foreign, canonical, badGeneration }) File.Delete(path);
            Directory.Delete(output); Directory.Delete(sibling); Directory.Delete(root);
        }
    }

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
            CheckLeasedResponse();
            Console.WriteLine("Cinnabar cached Run/F5 fixed-path and leased launch metadata passed.");
            return 0;
        }
        finally { File.Delete(executable); }
    }
}
