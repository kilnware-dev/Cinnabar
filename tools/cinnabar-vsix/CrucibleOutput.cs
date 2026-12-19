using System;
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
                    var path = item["location"]?.Value<string>("path");
                    Write((string.IsNullOrEmpty(path) ? "" : path + ": ") +
                          item.Value<string>("severity") + " " + item["code"] + ": " + item.Value<string>("message"));
                }
            }
            catch (Exception) { Write(json); }
        }

        internal static void Activate()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            pane?.Activate();
        }
    }
}
