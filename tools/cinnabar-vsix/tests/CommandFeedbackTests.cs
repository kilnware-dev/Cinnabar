using System;
using Cinnabar.Tools;
using Newtonsoft.Json.Linq;

internal static class CommandFeedbackTests
{
    private static void Require(bool expected, string message)
    {
        if (!expected) throw new InvalidOperationException(message);
    }

    private static JObject Config(long revision, string target = "triangle", string profile = "debug",
        string platform = "host", string artifact = @"C:\product.exe") => new JObject
    {
        ["configurationRevision"] = revision, ["target"] = target, ["profile"] = profile,
        ["platform"] = platform, ["launchArtifact"] = artifact,
        ["launchWorkingDirectory"] = @"C:\", ["launchRunnable"] = true
    };

    private static int Main()
    {
        var rpc = new object();
        var replacement = new object();
        var configurations = new ConfigurationState<object>();
        var status = new CommandFeedbackState();
        configurations.Connect(rpc);
        Require(configurations.CaptureOperation(rpc, out var initial, out var initialEpoch) && initial == null,
            "Uninitialized configuration operation capture");
        Require(configurations.Update(rpc, Config(1)), "Initial configuration");
        Require(!configurations.MatchesOperation(rpc, initialEpoch), "Configuration arrival must invalidate unknown selection");
        Require(configurations.CaptureOperation(rpc, out var selection, out var epoch), "Snapshot and generation captured atomically");
        var build = new CommandFeedback(() => configurations.MatchesOperation(rpc, epoch),
            "build", "triangle", "debug", "host");
        var run = new CommandFeedback(() => configurations.MatchesOperation(rpc, epoch) &&
            configurations.Matches(rpc, selection), "run", "triangle", "debug", "host");
        var f5 = new CommandFeedback(() => configurations.MatchesOperation(rpc, epoch), "debug-current", "triangle", "debug", "host");
        Require(f5.Preparing.Contains("building current revision"), "F5 explicitly builds selected current source");
        Require(run.Preparing.Contains("resolving existing or scheduled artifact"), "Run must not claim implicit build");
        Require(run.LaunchRequested(12, 31, true).Contains("artifact lookup 12.0 ms, waited for scheduled build"), "Scheduled build timing identified");
        Require(!run.LaunchRequested(12, 31, false).Contains("build RPC"), "Run timing is not build RPC");
        Require(run.LaunchRequested(12, 31, false).Contains("launch requested"), "Must not claim application startup");
        Require(build.Preparing.StartsWith("Cinnabar Build [triangle / debug / host]"), "Selected target/profile/platform explicit");
        Require(build.Ready(20).Contains("build RPC 20.0 ms"), "Explicit build labeled");
        Require(run.Failed(21).Contains("artifact lookup 21.0 ms"), "Lookup failure labeled");
        status.Begin(build);
        Require(status.IsCurrent(build), "Current feedback rejected");
        Require(!status.OwnsText("Ready"), "Foreign status not owned");
        status.RecordText(build.Preparing);
        Require(status.OwnsText(build.Preparing), "Own status recognized");
        Require(!status.OwnsText("Other extension status"), "Foreign status cannot be overwritten");
        Require(configurations.Update(rpc, Config(2, artifact: @"C:\new.exe")), "Artifact publication revision accepted");
        Require(build.Current, "Explicit build may itself update artifact metadata");
        Require(!run.Current, "Run/F5 still requires exact acknowledged launch metadata");
        Require(configurations.Update(rpc, Config(3, profile: "release")), "Profile change accepted");
        Require(!build.Current && ReferenceEquals(status.Invalidated, build), "Stale profile diagnostics and status rejected");
        Require(configurations.Update(rpc, Config(4)), "Return to old selection");
        Require(!build.Current, "Obsolete operation must not revive after profile changes away and back");
        Require(configurations.CaptureOperation(rpc, out _, out var newEpoch), "Fresh command capture");
        var newer = new CommandFeedback(() => configurations.MatchesOperation(rpc, newEpoch), "debug", "triangle", "debug", "host");
        status.Begin(newer);
        Require(status.IsCurrent(newer) && !status.IsCurrent(build), "Older response cannot replace newer command");
        status.Complete(build);
        Require(status.IsCurrent(newer), "Older response cannot clear newer command");
        configurations.Connect(replacement);
        Require(!newer.Current && ReferenceEquals(status.Invalidated, newer), "Reconnect invalidates old operation");
        Require(!configurations.CaptureOperation(rpc, out _, out _), "Stale connection cannot capture");
        Require(!configurations.Disconnect(rpc), "Stale disconnect cannot clear replacement connection");
        status.Complete(newer);
        Require(status.Invalidated == null && !status.OwnsText(newer.Preparing), "Completed operation owns no status");
        Console.WriteLine("Cinnabar command feedback, operation identity, stale diagnostics and Run/F5 timing passed.");
        return 0;
    }
}
