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
        var run = new CommandFeedback(() => configurations.MatchesOperation(rpc, epoch) &&
            configurations.Matches(rpc, selection), "run", "triangle", "debug", "host");
        var f5 = new CommandFeedback(() => configurations.MatchesOperation(rpc, epoch) &&
            configurations.Matches(rpc, selection), "debug-current", "triangle", "debug", "host");
        Require(run.Preparing.Contains("waiting for current target from Crucible"), "Run requests current daemon target");
        Require(f5.Preparing.StartsWith("Cinnabar Debug Selected Target") && f5.Preparing.Contains("waiting for current target from Crucible"),
            "Toolbar and F5 use current daemon target");
        Require(run.LaunchRequested(12, 31, true).Contains("artifact lookup 12.0 ms, waited for Crucible"), "Daemon wait timing identified");
        Require(run.LaunchRequested(12, 31, false).Contains("launch requested"), "Must not claim application startup");
        Require(run.Failed(21).Contains("target request 21.0 ms"), "Launch failure labeled");
        status.Begin(run);
        Require(status.IsCurrent(run), "Current feedback rejected");
        Require(!status.OwnsText("Ready"), "Foreign status not owned");
        status.RecordText(run.Preparing);
        Require(status.OwnsText(run.Preparing), "Own status recognized");
        Require(!status.OwnsText("Other extension status"), "Foreign status cannot be overwritten");
        Require(configurations.Update(rpc, Config(2)), "Equivalent current selection accepted");
        Require(run.Current && f5.Current, "Equivalent snapshot preserves current launch");
        Require(configurations.Update(rpc, Config(3, artifact: @"C:\new.exe")), "Artifact destination changes");
        Require(!run.Current && !f5.Current, "Both actions reject changed acknowledged launch metadata");
        Require(configurations.Update(rpc, Config(4, profile: "release")), "Profile change accepted");
        Require(ReferenceEquals(status.Invalidated, run), "Stale profile status rejected");
        Require(configurations.Update(rpc, Config(5)), "Return to old selection");
        Require(!run.Current && !f5.Current, "Obsolete operation must not revive after profile changes away and back");
        Require(configurations.CaptureOperation(rpc, out _, out var newEpoch), "Fresh command capture");
        var newer = new CommandFeedback(() => configurations.MatchesOperation(rpc, newEpoch), "debug-current", "triangle", "debug", "host");
        status.Begin(newer);
        Require(status.IsCurrent(newer) && !status.IsCurrent(run), "Older response cannot replace newer command");
        status.Complete(run);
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
