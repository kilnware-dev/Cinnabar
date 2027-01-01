using System;
using System.Globalization;

namespace Cinnabar.Tools
{
    // One label and validity predicate per explicit operation; operation
    // identity distinguishes consecutive commands even on the same connection.
    internal sealed class CommandFeedback
    {
        private readonly Func<bool> current;
        private readonly bool build, freshDebug;
        private readonly string action, context;

        internal CommandFeedback(Func<bool> current, string action, string target, string profile, string platform)
        {
            this.current = current ?? throw new ArgumentNullException(nameof(current));
            build = action == "build";
            freshDebug = action == "debug-current";
            this.action = action == "run" ? "Run" : freshDebug ? "F5" : action == "debug" ? "Debug Last Built" : "Build";
            context = (string.IsNullOrEmpty(target) ? "selected target" : target) +
                (string.IsNullOrEmpty(profile) ? "" : " / " + profile) +
                (string.IsNullOrEmpty(platform) ? "" : " / " + platform);
        }

        internal bool Current => current();
        private string Prefix => "Cinnabar " + action + " [" + context + "]: ";
        private string Operation => build ? "build RPC" : freshDebug ? "build or artifact lookup" : "artifact lookup";
        private static string Milliseconds(double value) => value.ToString("F1", CultureInfo.InvariantCulture) + " ms";

        internal string Preparing => Prefix + (build || freshDebug ? "building current revision..." : "resolving existing or scheduled artifact...");
        internal string Ready(double milliseconds) => Prefix + "build succeeded (" + Operation + " " + Milliseconds(milliseconds) + ")";
        internal string LaunchRequested(double lookupMilliseconds, double commandMilliseconds, bool awaited) =>
            Prefix + "launch requested in " + Milliseconds(commandMilliseconds) +
                " (artifact lookup " + Milliseconds(lookupMilliseconds) + (awaited ? ", waited for scheduled build" : "") + ")";
        internal string Failed(double? milliseconds) =>
            Prefix + "failed" + (milliseconds.HasValue ? " (" + Operation + " " + Milliseconds(milliseconds.Value) + ")" : "") +
                "; see Crucible output";
        internal string Cancelled => Prefix + "cancelled";
        internal string Changed => Prefix + "workspace or selection changed";
    }

    // Accessed only by the UI thread. Completion updates only the text
    // recorded by the current operation, never another extension's text.
    internal sealed class CommandFeedbackState
    {
        private CommandFeedback active;
        private string ownedText;

        internal void Begin(CommandFeedback feedback)
        {
            active = feedback;
            ownedText = null;
        }

        internal bool IsCurrent(CommandFeedback feedback) =>
            feedback != null && ReferenceEquals(active, feedback) && feedback.Current;

        internal bool OwnsText(string text) => ownedText != null && ownedText == text;
        internal void RecordText(string text) => ownedText = text;

        internal void Complete(CommandFeedback feedback)
        {
            if (!ReferenceEquals(active, feedback)) return;
            active = null;
            ownedText = null;
        }

        internal CommandFeedback Invalidated => active != null && !active.Current ? active : null;
    }
}
