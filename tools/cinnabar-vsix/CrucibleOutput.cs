using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Shell.TableManager;
using Microsoft.VisualStudio.Shell.TableControl;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Newtonsoft.Json.Linq;

namespace Cinnabar.Tools
{
    internal static class CrucibleOutput
    {
        private static readonly Guid PaneId = new Guid("E15412FD-3D4B-48E3-8DE1-3694526B14D0");
        private static IVsOutputWindowPane pane;
        private static DiagnosticSource buildErrors, liveErrors;

        // The legacy ErrorTask API exposes only a description. The Error List's
        // Code column requires a separate StandardTableKeyNames.ErrorCode value.
        private sealed class DiagnosticEntry : ITableEntry
        {
            internal string Code, Text, Path;
            internal int Line, Column;
            internal bool Warning, Live;
            public object Identity => this;
            public bool CanSetValue(string keyName) => false;
            public bool TrySetValue(string keyName, object value) => false;
            public bool TryGetValue(string keyName, out object value)
            {
                switch (keyName)
                {
                    case StandardTableKeyNames.ErrorCode: value = Code; break;
                    case StandardTableKeyNames.Text: value = Text; break;
                    case StandardTableKeyNames.DocumentName: value = Path; break;
                    case StandardTableKeyNames.Line: value = Line; break;
                    case StandardTableKeyNames.Column: value = Column; break;
                    case StandardTableKeyNames.ErrorSource: value = Live ? ErrorSource.Other : ErrorSource.Build; break;
                    case StandardTableKeyNames.ErrorSeverity: value = Warning ? __VSERRORCATEGORY.EC_WARNING : __VSERRORCATEGORY.EC_ERROR; break;
                    case StandardTableKeyNames.BuildTool: value = "Crucible"; break;
                    default: value = null; return false;
                }
                return value != null;
            }
        }

        private sealed class DiagnosticSource : ITableDataSource
        {
            private readonly object gate = new object();
            private readonly List<ITableDataSink> sinks = new List<ITableDataSink>();
            private ITableEntry[] entries = Array.Empty<ITableEntry>();
            internal DiagnosticSource(bool live)
            {
                Identifier = live ? "Cinnabar.LiveDiagnostics" : "Cinnabar.BuildDiagnostics";
                DisplayName = live ? "Crucible IntelliSense" : "Crucible Build";
            }
            public string Identifier { get; }
            public string DisplayName { get; }
            public string SourceTypeIdentifier => StandardTableDataSources.ErrorTableDataSource;
            public IDisposable Subscribe(ITableDataSink sink)
            {
                lock (gate)
                {
                    sinks.Add(sink);
                    sink.AddEntries(entries, true);
                    sink.IsStable = true;
                }
                return new Subscription(() => { lock (gate) sinks.Remove(sink); });
            }
            internal void Replace(ITableEntry[] next)
            {
                lock (gate)
                {
                    entries = next;
                    foreach (var sink in sinks.ToArray()) sink.AddEntries(entries, true);
                }
            }
            private sealed class Subscription : IDisposable
            {
                private Action remove;
                internal Subscription(Action remove) { this.remove = remove; }
                public void Dispose() => Interlocked.Exchange(ref remove, null)?.Invoke();
            }
        }

        private static DiagnosticSource GetSource(bool live)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var source = live ? liveErrors : buildErrors;
            if (source != null) return source;
            var components = ServiceProvider.GlobalProvider.GetService(typeof(SComponentModel)) as IComponentModel;
            var manager = components?.GetService<ITableManagerProvider>()?.GetTableManager(StandardTables.ErrorsTable);
            if (manager == null) throw new InvalidOperationException("Visual Studio Error List table is unavailable.");
            source = new DiagnosticSource(live);
            manager.AddSource(source, StandardTableColumnDefinitions.ErrorSeverity, StandardTableColumnDefinitions.ErrorCode,
                StandardTableColumnDefinitions.Text, StandardTableColumnDefinitions.DocumentName,
                StandardTableColumnDefinitions.Line, StandardTableColumnDefinitions.ErrorSource);
            if (live) liveErrors = source; else buildErrors = source;
            return source;
        }

        internal static async Task InitializeAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (pane != null) return;
            try
            {
                var output = ServiceProvider.GlobalProvider.GetService(typeof(SVsOutputWindow)) as IVsOutputWindow;
                if (output == null) return;
                var id = PaneId;
                ErrorHandler.ThrowOnFailure(output.CreatePane(ref id, "Crucible", 1, 0));
                ErrorHandler.ThrowOnFailure(output.GetPane(ref id, out var created));
                Volatile.Write(ref pane, created);
            }
            catch (Exception ex) { Trace.WriteLine(ex, "Cinnabar"); }
        }

        internal static void Write(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            try { Volatile.Read(ref pane)?.OutputStringThreadSafe(message + Environment.NewLine); }
            catch (Exception ex) { Trace.WriteLine(ex, "Cinnabar"); }
        }

        internal static void WriteDiagnostics(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return;
            try
            {
                var items = JObject.Parse(json)["diagnostics"] as JArray;
                if (items == null) { Write(json); return; }
                foreach (var item in items)
                {
                    var location = item["location"];
                    var path = location?.Value<string>("path");
                    var line = (location?.Value<int?>("line") ?? 0) + 1;
                    var column = (location?.Value<int?>("column") ?? 0) + 1;
                    Write((string.IsNullOrEmpty(path) ? "" : path + "(" + line + "," + column + "): ") +
                          item.Value<string>("severity") + " " + item["code"] + ": " + item.Value<string>("message"));
                }
            }
            catch (Exception) { Write(json); }
        }

        // A separate provider for editor analysis also covers unopened
        // dependencies and project-level errors, which VS may not surface
        // from textDocument/publishDiagnostics.
        internal static Task ReplaceBuildErrorsAsync(string json, string fallback = null, Func<bool> current = null) =>
            ReplaceErrorsAsync(false, json, fallback, current);

        internal static Task ReplaceLiveErrorsAsync(string json, string fallback = null) =>
            ReplaceErrorsAsync(true, json, fallback);

        private static async Task ReplaceErrorsAsync(bool live, string json, string fallback, Func<bool> current = null)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (current != null && !current()) return;
                var entries = new List<ITableEntry>();
                var items = string.IsNullOrWhiteSpace(json) ? null : JObject.Parse(json)["diagnostics"] as JArray;
                if (items != null)
                {
                    DiagnosticEntry previous = null;
                    foreach (var item in items)
                    {
                        var severity = item.Value<string>("severity");
                        if (severity == "help" && previous != null)
                        {
                            previous.Text += " " + item.Value<string>("message");
                            continue;
                        }
                        if (severity != "error" && severity != "warning") continue;
                        var location = item["location"];
                        previous = new DiagnosticEntry
                        {
                            Live = live,
                            Warning = severity == "warning",
                            Code = item.Value<string>("code"),
                            Text = item.Value<string>("message"),
                            Path = location?.Value<string>("path"),
                            Line = Math.Max(0, location?.Value<int?>("line") ?? 0),
                            Column = Math.Max(0, location?.Value<int?>("column") ?? 0)
                        };
                        entries.Add(previous);
                    }
                }
                if (entries.Count == 0 && !string.IsNullOrWhiteSpace(fallback))
                    entries.Add(new DiagnosticEntry { Live = live, Text = fallback });
                if (current != null && !current()) return;
                var source = GetSource(live);
                if (current == null || current()) source.Replace(entries.ToArray());
            }
            catch (Exception ex)
            {
                if (current == null || current()) Write("Could not display diagnostics: " + ex.Message);
            }
        }

        internal static async Task ClearBuildErrorsAsync(Func<bool> current = null)
        {
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (current == null || current()) buildErrors?.Replace(Array.Empty<ITableEntry>());
            }
            catch (Exception ex) { Trace.WriteLine(ex, "Cinnabar"); }
        }

        internal static async Task ClearLiveErrorsAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            liveErrors?.Replace(Array.Empty<ITableEntry>());
        }

        internal static void Activate()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            pane?.Activate();
        }
    }
}
