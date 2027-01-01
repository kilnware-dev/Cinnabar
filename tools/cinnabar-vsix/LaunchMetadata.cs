using System;
using System.IO;
using Newtonsoft.Json.Linq;

namespace Cinnabar.Tools
{
    internal sealed class LaunchMetadata
    {
        internal readonly bool Present;
        internal readonly bool Runnable;
        internal readonly string Executable;
        internal readonly string Directory;

        internal LaunchMetadata(JObject values)
        {
            // The snapshot records the acknowledged configuration destination.
            // It is not a replacement for the authoritative active-build wait.
            Present = values?.Property("launchArtifact") != null ||
                values?.Property("launchWorkingDirectory") != null ||
                values?.Property("launchRunnable") != null;
            Runnable = values?["launchRunnable"]?.Type == JTokenType.Boolean &&
                values.Value<bool>("launchRunnable");
            Executable = values?["launchArtifact"]?.Type == JTokenType.String
                ? values.Value<string>("launchArtifact") : null;
            Directory = values?["launchWorkingDirectory"]?.Type == JTokenType.String
                ? values.Value<string>("launchWorkingDirectory") : null;
        }

        internal static bool IsAbsolute(string path) =>
            !string.IsNullOrEmpty(path) && path.Length >= 3 &&
            (path[1] == ':' && (path[2] == '\\' || path[2] == '/') ||
             path.StartsWith(@"\\", StringComparison.Ordinal));

        internal bool CanLaunch =>
            Present && Runnable && IsAbsolute(Executable) && IsAbsolute(Directory) &&
            File.Exists(Executable) && System.IO.Directory.Exists(Directory);

        internal bool SameAs(LaunchMetadata other) => other != null &&
            Present == other.Present && Runnable == other.Runnable &&
            string.Equals(Executable, other.Executable, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Directory, other.Directory, StringComparison.OrdinalIgnoreCase);
    }

    // A cached configuration identifies the intended artifact, but only the
    // compiler can know whether its automatic build is still in flight. Validate
    // the authoritative launch response; a failed/obsolete build is never a
    // license to launch the file that happened to exist before that build.
    internal static class LaunchResponse
    {
        internal static bool TryResolve<T>(ConfigurationSnapshot<T> selection, JObject result,
            out string executable, out string directory, out string message) where T : class
        {
            executable = directory = null;
            message = result?.Value<string>("message") ?? "Crucible did not return launch information.";
            if (result == null || selection == null) return false;
            if (result["awaitedBuild"]?.Type != JTokenType.Boolean)
            {
                message = "This Crucible version cannot wait for an active scheduled build. Update Crucible first.";
                return false;
            }
            foreach (var field in new[] { "target", "profile", "platform" })
                if (result.Value<string>(field) != selection.Values.Value<string>(field))
                {
                    message = "The selected configuration changed before the target could launch.";
                    return false;
                }
            if (result.Value<bool?>("success") != true || result.Value<bool?>("runnable") != true) return false;
            if (result.Value<bool>("awaitedBuild") && string.IsNullOrEmpty(result.Value<string>("buildRevision")))
            {
                message = "Crucible did not identify the completed build revision.";
                return false;
            }
            var path = result.Value<string>("executable");
            var working = result.Value<string>("workingDirectory");
            if (!LaunchMetadata.IsAbsolute(path) || !LaunchMetadata.IsAbsolute(working) ||
                !File.Exists(path) || !System.IO.Directory.Exists(working))
            {
                message = "The selected executable or working directory is unavailable. Save or build first.";
                return false;
            }
            if (selection.Launch.Present && (!selection.Launch.Runnable ||
                !string.Equals(selection.Launch.Executable, path, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(selection.Launch.Directory, working, StringComparison.OrdinalIgnoreCase)))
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
