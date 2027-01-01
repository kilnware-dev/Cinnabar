using System;
using System.IO;
using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Cinnabar.Tools
{
    internal sealed class LaunchMetadata
    {
        internal readonly bool Present;
        internal readonly bool Runnable;
        internal readonly bool RequiresLease;
        internal readonly bool ModeValid;
        internal readonly string Executable;
        internal readonly string Directory;
        internal readonly string OutputDirectory;

        internal LaunchMetadata(JObject values)
        {
            // A lease-capable compiler intentionally leaves launchArtifact
            // empty. The snapshot acknowledges destinations, not an image.
            Present = values?.Property("launchArtifact") != null ||
                values?.Property("launchWorkingDirectory") != null ||
                values?.Property("launchOutputDirectory") != null ||
                values?.Property("launchRequiresLease") != null ||
                values?.Property("launchRunnable") != null;
            ModeValid = values?.Property("launchRequiresLease") == null ||
                values["launchRequiresLease"].Type == JTokenType.Boolean;
            RequiresLease = ModeValid && values?["launchRequiresLease"]?.Type == JTokenType.Boolean &&
                values.Value<bool>("launchRequiresLease");
            Runnable = values?["launchRunnable"]?.Type == JTokenType.Boolean &&
                values.Value<bool>("launchRunnable");
            Executable = Text(values, "launchArtifact");
            Directory = Text(values, "launchWorkingDirectory");
            OutputDirectory = Text(values, "launchOutputDirectory");
        }

        internal static string Text(JObject values, string field) => values?[field]?.Type == JTokenType.String
            ? values.Value<string>(field) : null;

        internal static bool IsAbsolute(string path) =>
            !string.IsNullOrEmpty(path) && path.Length >= 3 &&
            !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal) &&
            (path[1] == ':' && (path[2] == '\\' || path[2] == '/') ||
             path.StartsWith(@"\\", StringComparison.Ordinal));

        internal static string Canonical(string path)
        {
            if (!IsAbsolute(path)) return null;
            try
            {
                var full = Path.GetFullPath(path);
                var root = Path.GetPathRoot(full);
                return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                ex is IOException || ex is System.Security.SecurityException) { return null; }
        }

        internal static bool SamePath(string first, string second)
        {
            var a = Canonical(first);
            var b = Canonical(second);
            return a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        internal bool CanLaunch => Present && ModeValid && Runnable && Canonical(Directory) != null &&
            System.IO.Directory.Exists(Directory) && (RequiresLease
                ? Canonical(OutputDirectory) != null && System.IO.Directory.Exists(OutputDirectory)
                : Canonical(Executable) != null && File.Exists(Executable));

        internal bool SameAs(LaunchMetadata other) => other != null &&
            Present == other.Present && Runnable == other.Runnable && RequiresLease == other.RequiresLease &&
            ModeValid == other.ModeValid &&
            string.Equals(Executable, other.Executable, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Directory, other.Directory, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(OutputDirectory, other.OutputDirectory, StringComparison.OrdinalIgnoreCase);
    }

    // The authoritative response carries the exact selected build's image.
    // Older supported compilers acknowledge a fixed path; modern compilers
    // acknowledge the output directory and lease a private generation file.
    internal static class LaunchResponse
    {
        private const string GenerationPrefix = ".crucible-exe-";
        private static bool NumericToken(string value) => !string.IsNullOrEmpty(value) &&
            ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

        internal static string LeaseToken(JObject result)
        {
            var lease = LaunchMetadata.Text(result, "launchLease");
            return NumericToken(lease) ? lease : null;
        }

        private static bool ExactGeneration(string path, string outputDirectory)
        {
            if (!LaunchMetadata.SamePath(Path.GetDirectoryName(path), outputDirectory)) return false;
            var name = Path.GetFileNameWithoutExtension(path);
            if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) ||
                !name.StartsWith(GenerationPrefix, StringComparison.Ordinal) ||
                !NumericToken(name.Substring(GenerationPrefix.Length))) return false;
            return OrdinaryImage(path);
        }

        private static bool OrdinaryImage(string path)
        {
            // Leased images are ordinary files, never a reparse point
            // redirecting an acknowledged destination to foreign storage.
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is System.Security.SecurityException) { return false; }
        }

        private static bool ExactLeasedImage(LaunchMetadata metadata, string path)
        {
            if (string.IsNullOrEmpty(metadata.Executable))
                return ExactGeneration(path, metadata.OutputDirectory);
            // A canonical lease producer explicitly acknowledges its one
            // executable path. The producer owns exclusion against replacing
            // that path while leased; never infer authority from its directory.
            return LaunchMetadata.SamePath(metadata.Executable, path) &&
                LaunchMetadata.SamePath(Path.GetDirectoryName(path), metadata.OutputDirectory) &&
                string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) && OrdinaryImage(path);
        }

        internal static bool TryConfirmFreshBuild<T>(ConfigurationSnapshot<T> selection, JObject build, out string message) where T : class
        {
            message = LaunchMetadata.Text(build, "message") ?? "Crucible did not report a successful current build.";
            if (selection == null || !selection.Launch.RequiresLease || !selection.Launch.Runnable)
            {
                message = "F5 requires a runnable target and a Crucible version with exact build leases.";
                return false;
            }
            if (build?["success"]?.Type != JTokenType.Boolean || !build.Value<bool>("success") ||
                build["runnable"]?.Type != JTokenType.Boolean || !build.Value<bool>("runnable")) return false;
            if (LaunchMetadata.Text(build, "target") != LaunchMetadata.Text(selection.Values, "target") ||
                !LaunchMetadata.SamePath(LaunchMetadata.Text(build, "workingDirectory"), selection.Launch.Directory))
            {
                message = "The selected configuration changed before the current build finished.";
                return false;
            }
            // Some compilers also identify profile/platform on build replies.
            // A present disagreement is never permission to resolve an old image.
            foreach (var field in new[] { "profile", "platform" })
                if (build.Property(field) != null && LaunchMetadata.Text(build, field) != LaunchMetadata.Text(selection.Values, field))
                {
                    message = "The selected configuration changed before the current build finished.";
                    return false;
                }
            var output = LaunchMetadata.Canonical(LaunchMetadata.Text(build, "executable"));
            if (output == null || !File.Exists(output) || !LaunchMetadata.SamePath(Path.GetDirectoryName(output), selection.Launch.OutputDirectory))
            {
                message = "Crucible did not publish the requested current build in the selected output directory.";
                return false;
            }
            return true;
        }

        internal static bool TryResolve<T>(ConfigurationSnapshot<T> selection, JObject result,
            out string executable, out string directory, out string message) where T : class
        {
            executable = directory = null;
            message = LaunchMetadata.Text(result, "message") ?? "Crucible did not return launch information.";
            if (result == null || selection == null) return false;
            if (result["awaitedBuild"]?.Type != JTokenType.Boolean)
            {
                message = "This Crucible version cannot wait for an active scheduled build. Update Crucible first.";
                return false;
            }
            foreach (var field in new[] { "target", "profile", "platform" })
                if (string.IsNullOrEmpty(LaunchMetadata.Text(selection.Values, field)) ||
                    LaunchMetadata.Text(result, field) != LaunchMetadata.Text(selection.Values, field))
                {
                    message = "The selected configuration changed before the target could launch.";
                    return false;
                }
            if (result["success"]?.Type != JTokenType.Boolean || !result.Value<bool>("success") ||
                result["runnable"]?.Type != JTokenType.Boolean || !result.Value<bool>("runnable")) return false;
            var lease = LeaseToken(result);
            var metadata = selection.Launch;
            if ((metadata.RequiresLease || result.Value<bool>("awaitedBuild")) &&
                string.IsNullOrWhiteSpace(LaunchMetadata.Text(result, "buildRevision")))
            {
                message = "Crucible did not identify the completed build revision.";
                return false;
            }
            var path = LaunchMetadata.Canonical(LaunchMetadata.Text(result, "executable"));
            var working = LaunchMetadata.Canonical(LaunchMetadata.Text(result, "workingDirectory"));
            if (path == null || working == null || !File.Exists(path) || !System.IO.Directory.Exists(working))
            {
                message = "The selected executable or working directory is unavailable. Save or build first.";
                return false;
            }
            bool matches = metadata.ModeValid && (!metadata.Present || (metadata.Runnable &&
                LaunchMetadata.SamePath(metadata.Directory, working) && (metadata.RequiresLease
                    ? lease != null && ExactLeasedImage(metadata, path)
                    : LaunchMetadata.SamePath(metadata.Executable, path))));
            // Never authorize a leased artifact without the acknowledged
            // output directory. Likewise, a modern snapshot must not silently
            // downgrade to the old canonical path if the lease is absent.
            if (!matches || (!metadata.RequiresLease && result.Property("launchLease") != null))
            {
                message = "Crucible returned an artifact outside the acknowledged selected configuration.";
                return false;
            }
            executable = path;
            directory = working;
            return true;
        }
    }

    internal sealed class ConfigurationSnapshot<T> where T : class
    {
        internal readonly T Connection;
        internal readonly JObject Values;
        internal readonly LaunchMetadata Launch;
        internal readonly long? Revision;

        internal ConfigurationSnapshot(T connection, JObject values)
        {
            Connection = connection;
            Values = (JObject)values.DeepClone();
            Launch = new LaunchMetadata(Values);
            Revision = Values["configurationRevision"]?.Type == JTokenType.Integer
                ? Values.Value<long?>("configurationRevision") : null;
        }

        internal bool SameBuildSelection(ConfigurationSnapshot<T> other) => other != null &&
            ReferenceEquals(Connection, other.Connection) &&
            Values.Value<string>("target") == other.Values.Value<string>("target") &&
            Values.Value<string>("profile") == other.Values.Value<string>("profile") &&
            Values.Value<string>("platform") == other.Values.Value<string>("platform");

        internal bool SameSelection(ConfigurationSnapshot<T> other) =>
            SameBuildSelection(other) && Launch.SameAs(other.Launch);
    }

    // One lock owns both connection and selection, so delayed RPC responses
    // cannot republish an older workspace or configuration.
    internal sealed class ConfigurationState<T> where T : class
    {
        private readonly object gate = new object();
        private T connection;
        private ConfigurationSnapshot<T> snapshot;
        // Publication can update launch metadata for the same configuration.
        // Explicit Build guards use this generation, not the artifact path.
        private long operationGeneration;
        internal T Connection { get { lock (gate) return connection; } }
        internal ConfigurationSnapshot<T> Current { get { lock (gate) return snapshot; } }

        internal void Connect(T value)
        {
            lock (gate)
            {
                if (ReferenceEquals(connection, value)) return;
                connection = value;
                snapshot = null;
                ++operationGeneration;
            }
        }

        internal bool Disconnect(T value)
        {
            lock (gate)
            {
                if (!ReferenceEquals(connection, value)) return false;
                connection = null;
                snapshot = null;
                ++operationGeneration;
                return true;
            }
        }

        internal bool Update(T value, JObject values)
        {
            if (value == null || values == null) return false;
            var next = new ConfigurationSnapshot<T>(value, values);
            lock (gate)
            {
                if (!ReferenceEquals(connection, value)) return false;
                if (snapshot?.Revision.HasValue == true &&
                    (!next.Revision.HasValue || next.Revision.Value <= snapshot.Revision.Value)) return false;
                if (snapshot == null || !snapshot.SameBuildSelection(next)) ++operationGeneration;
                snapshot = next;
                return true;
            }
        }

        internal bool CaptureOperation(T value, out ConfigurationSnapshot<T> selection, out long generation)
        {
            lock (gate)
            {
                selection = snapshot;
                generation = operationGeneration;
                return value != null && ReferenceEquals(connection, value);
            }
        }

        internal bool MatchesOperation(T value, long generation)
        {
            lock (gate)
                return value != null && ReferenceEquals(connection, value) && operationGeneration == generation;
        }

        internal bool Matches(T value, ConfigurationSnapshot<T> selection)
        {
            lock (gate)
                return ReferenceEquals(connection, value) &&
                    (ReferenceEquals(snapshot, selection) || selection?.SameSelection(snapshot) == true);
        }
    }
}
