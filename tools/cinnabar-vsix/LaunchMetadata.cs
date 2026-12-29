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
            // No launch fields means an older compiler. Partial or malformed
            // metadata is not permission to fall back to a potentially stale RPC.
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

        private static bool IsAbsolute(string path) =>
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

        internal bool SameSelection(ConfigurationSnapshot<T> other) => other != null &&
            ReferenceEquals(Connection, other.Connection) &&
            Values.Value<string>("target") == other.Values.Value<string>("target") &&
            Values.Value<string>("profile") == other.Values.Value<string>("profile") &&
            Values.Value<string>("platform") == other.Values.Value<string>("platform") &&
            Launch.SameAs(other.Launch);
    }

    // One lock owns both connection and selection, so delayed RPC responses
    // cannot republish an older workspace or configuration.
    internal sealed class ConfigurationState<T> where T : class
    {
        private readonly object gate = new object();
        private T connection;
        private ConfigurationSnapshot<T> snapshot;
        internal T Connection { get { lock (gate) return connection; } }
        internal ConfigurationSnapshot<T> Current { get { lock (gate) return snapshot; } }

        internal void Connect(T value)
        {
            lock (gate)
            {
                if (ReferenceEquals(connection, value)) return;
                connection = value;
                snapshot = null;
            }
        }

        internal bool Disconnect(T value)
        {
            lock (gate)
            {
                if (!ReferenceEquals(connection, value)) return false;
                connection = null;
                snapshot = null;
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
                snapshot = next;
                return true;
            }
        }

        internal bool Matches(T value, ConfigurationSnapshot<T> selection)
        {
            lock (gate)
                return ReferenceEquals(connection, value) &&
                    (ReferenceEquals(snapshot, selection) || selection?.SameSelection(snapshot) == true);
        }
    }
}
