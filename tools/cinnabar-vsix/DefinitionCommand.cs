using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Outlining;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;

namespace Cinnabar.Tools
{
    // Route definition navigation and collapse-to-definitions for the remote
    // Cinnabar content type while leaving all other editor commands to VS.
    [Export(typeof(IVsTextViewCreationListener))]
    [ContentType("Cinnabar")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    internal sealed class DefinitionCommandProvider : IVsTextViewCreationListener
    {
        [Import] internal IVsEditorAdaptersFactoryService Adapters = null;
        [Import] internal ITextDocumentFactoryService Documents = null;
        [Import] internal IClassificationTypeRegistryService Types = null;
        [Import] internal IOutliningManagerService Outlining = null;

        public void VsTextViewCreated(IVsTextView adapter)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var view = Adapters.GetWpfTextView(adapter);
            if (view == null || !Documents.TryGetTextDocument(view.TextBuffer, out var document)) return;
            var classifier = view.TextBuffer.Properties.GetOrCreateSingletonProperty(() =>
                new SemanticClassifier(view.TextBuffer, document.FilePath, Types));
            var filter = new DefinitionCommand(view, document, classifier, Outlining);
            if (adapter.AddCommandFilter(filter, out var next) >= 0)
                filter.Next = next;
        }
    }

    internal sealed class DefinitionCommand : IOleCommandTarget
    {
        private readonly IWpfTextView view;
        private readonly ITextDocument document;
        private readonly SemanticClassifier classifier;
        private readonly IOutliningManagerService outlining;
        internal IOleCommandTarget Next;

        internal DefinitionCommand(IWpfTextView view, ITextDocument document,
            SemanticClassifier classifier, IOutliningManagerService outlining)
        {
            this.view = view;
            this.document = document;
            this.classifier = classifier;
            this.outlining = outlining;
        }

        private static bool IsDefinition(Guid group, uint id) =>
            group == VSConstants.GUID_VSStandardCommandSet97 && id == (uint)VSConstants.VSStd97CmdID.GotoDefn;

        private static bool IsCollapseToDefinitions(Guid group, uint id) =>
            group == VSConstants.VSStd2K && id == (uint)VSConstants.VSStd2KCmdID.OUTLN_COLLAPSE_TO_DEF;

        private bool TryGetImplementationCollapse(out IOutliningManager manager, out SnapshotSpan extent,
            out Predicate<ICollapsible> matches)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            manager = null;
            extent = default;
            matches = null;
            if (view.IsClosed)
            {
                return false;
            }
            var snapshot = view.TextSnapshot;
            if (snapshot != view.TextBuffer.CurrentSnapshot)
            {
                return false;
            }
            manager = outlining.GetOutliningManager(view);
            if (manager == null || !manager.Enabled)
            {
                return false;
            }
            var implementations = new HashSet<SnapshotSpan>();
            foreach (var region in classifier.GetOutliningRegions(snapshot))
            {
                if (region.IsImplementation)
                {
                    implementations.Add(region.Span);
                }
            }
            if (implementations.Count == 0)
            {
                return false;
            }
            extent = new SnapshotSpan(snapshot, 0, snapshot.Length);
            // Match the compiler-confirmed extent, not the editor tag's classification:
            // a native LSP tag for the same body may lack IsImplementation.
            Predicate<ICollapsible> isImplementation = region =>
                region.Extent.TextBuffer == snapshot.TextBuffer &&
                implementations.Contains(region.Extent.GetSpan(snapshot));
            matches = isImplementation;
            return manager.GetAllRegions(extent, false).Any(region => isImplementation(region));
        }

        public int QueryStatus(ref Guid group, uint count, OLECMD[] commands, IntPtr text)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (count == 1 &&
                ((IsDefinition(group, commands[0].cmdID) && LanguageClient.EditorRpc != null) ||
                 (IsCollapseToDefinitions(group, commands[0].cmdID) &&
                  TryGetImplementationCollapse(out _, out _, out _))))
            {
                commands[0].cmdf = (uint)(OLECMDF.OLECMDF_SUPPORTED | OLECMDF.OLECMDF_ENABLED);
                return VSConstants.S_OK;
            }
            return Next.QueryStatus(ref group, count, commands, text);
        }

        public int Exec(ref Guid group, uint id, uint options, IntPtr input, IntPtr output)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (IsCollapseToDefinitions(group, id) &&
                TryGetImplementationCollapse(out var manager, out var extent, out var matches))
            {
                manager.CollapseAll(extent, matches);
                return VSConstants.S_OK;
            }

            var rpc = LanguageClient.EditorRpc;
            if (!IsDefinition(group, id) || rpc == null)
                return Next.Exec(ref group, id, options, input, output);

            var caret = view.Caret.Position.BufferPosition;
            var line = caret.GetContainingLine();
            var parameters = new
            {
                textDocument = new { uri = new Uri(document.FilePath).AbsoluteUri },
                position = new { line = line.LineNumber, character = caret.Position - line.Start.Position }
            };
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(() => NavigateAsync(rpc, parameters, caret.Snapshot));
            return VSConstants.S_OK;
        }

        private async Task NavigateAsync(JsonRpc rpc, object parameters, ITextSnapshot snapshot)
        {
            try
            {
                var response = await rpc.InvokeWithParameterObjectAsync<JToken>("textDocument/definition", parameters);
                var location = response is JArray locations ? locations.First : response;
                if (location == null || location.Type == JTokenType.Null) return;
                if (!Uri.TryCreate(location.Value<string>("uri"), UriKind.Absolute, out var uri) || !uri.IsFile) return;
                var start = location["range"]?["start"];
                if (start == null) return;
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (view.IsClosed || view.TextSnapshot != snapshot || LanguageClient.EditorRpc != rpc) return;
                VsShellUtilities.OpenDocument(ServiceProvider.GlobalProvider, uri.LocalPath, VSConstants.LOGVIEWID_Code,
                    out _, out _, out _, out var destination);
                if (destination == null) return;
                int line = start.Value<int>("line"), column = start.Value<int>("character");
                destination.SetCaretPos(line, column);
                destination.CenterLines(line, 1);
            }
            catch (Exception ex) { LanguageClient.Log("Go to definition: " + ex.Message); }
        }
    }
}
