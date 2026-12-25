using System;
using System.ComponentModel.Composition;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;

namespace Cinnabar.Tools
{
    // Use the compiler's LSP definition request for F12 even when VS does
    // not route its built-in navigation command to a remote content type.
    [Export(typeof(IVsTextViewCreationListener))]
    [ContentType("Cinnabar")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    internal sealed class DefinitionCommandProvider : IVsTextViewCreationListener
    {
        [Import] internal IVsEditorAdaptersFactoryService Adapters = null;
        [Import] internal ITextDocumentFactoryService Documents = null;

        public void VsTextViewCreated(IVsTextView adapter)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var view = Adapters.GetWpfTextView(adapter);
            if (view == null || !Documents.TryGetTextDocument(view.TextBuffer, out var document)) return;
            var filter = new DefinitionCommand(view, document);
            if (adapter.AddCommandFilter(filter, out var next) >= 0)
                filter.Next = next;
        }
    }

    internal sealed class DefinitionCommand : IOleCommandTarget
    {
        private readonly IWpfTextView view;
        private readonly ITextDocument document;
        internal IOleCommandTarget Next;

        internal DefinitionCommand(IWpfTextView view, ITextDocument document)
        {
            this.view = view;
            this.document = document;
        }

        private static bool IsDefinition(Guid group, uint id) =>
            group == VSConstants.GUID_VSStandardCommandSet97 && id == (uint)VSConstants.VSStd97CmdID.GotoDefn;

        public int QueryStatus(ref Guid group, uint count, OLECMD[] commands, IntPtr text)
        {
            if (count == 1 && IsDefinition(group, commands[0].cmdID) && LanguageClient.EditorRpc != null)
            {
                commands[0].cmdf = (uint)(OLECMDF.OLECMDF_SUPPORTED | OLECMDF.OLECMDF_ENABLED);
                return VSConstants.S_OK;
            }
            return Next.QueryStatus(ref group, count, commands, text);
        }

        public int Exec(ref Guid group, uint id, uint options, IntPtr input, IntPtr output)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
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
