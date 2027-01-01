using System;
using System.ComponentModel.Composition;
using System.Threading.Tasks;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;

namespace Cinnabar.Tools
{
    // Visual Studio Open Folder and debugger-opened sources can acquire the
    // generic text content type before the extension mapping is consulted.
    // Repair only the actual document buffer, never a projection or a foreign
    // file type. VS then owns normal MEF language-client activation, without
    // registering another client or opening another compiler connection.
    [Export(typeof(IWpfTextViewCreationListener))]
    [ContentType("text")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    internal sealed class CinnabarEditorActivation : IWpfTextViewCreationListener
    {
        [Import] internal ITextDocumentFactoryService Documents = null;
        [Import] internal IContentTypeRegistryService ContentTypes = null;

        public void TextViewCreated(IWpfTextView textView)
        {
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                // Do not change buffer associations while the view's creation
                // callbacks are still being composed.
                await Task.Yield();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                try { EnsureDocumentType(textView, Documents, ContentTypes); }
                catch (Exception ex) { LanguageClient.Log("Cinnabar editor type: " + ex.Message); }
            });
        }

        internal static bool EnsureActiveDocumentType()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var service = ServiceProvider.GlobalProvider.GetService(typeof(SVsTextManager)) as IVsTextManager;
            var components = ServiceProvider.GlobalProvider.GetService(typeof(SComponentModel)) as IComponentModel;
            if (service == null || components == null || service.GetActiveView(0, null, out var adapter) < 0 || adapter == null)
                return false;
            var view = components.GetService<IVsEditorAdaptersFactoryService>()?.GetWpfTextView(adapter);
            return EnsureDocumentType(view, components.GetService<ITextDocumentFactoryService>(),
                components.GetService<IContentTypeRegistryService>());
        }

        private static bool EnsureDocumentType(IWpfTextView view, ITextDocumentFactoryService documents,
            IContentTypeRegistryService contentTypes)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (view == null || view.IsClosed || documents == null || contentTypes == null) return false;
            // TextDataModel.DocumentBuffer is the actual persisted buffer, not
            // a view/projection that may expose debugger-generated material.
            var buffer = view.TextDataModel.DocumentBuffer;
            if (buffer == null || !documents.TryGetTextDocument(buffer, out var document) ||
                !CinnabarEditorActivationPolicy.IsCinnabarDocument(document.FilePath)) return false;
            var current = buffer.ContentType;
            if (current.IsOfType("Cinnabar")) return true;
            if (!CinnabarEditorActivationPolicy.ShouldRepair(document.FilePath, current.TypeName, false))
            {
                LanguageClient.Log("Cinnabar document has a specialized editor content type: " + current.TypeName);
                return false;
            }
            var cinnabar = contentTypes.GetContentType("Cinnabar");
            if (cinnabar == null)
            {
                LanguageClient.Log("Cinnabar editor content type is not registered by Visual Studio.");
                return false;
            }
            buffer.ChangeContentType(cinnabar, null);
            var repaired = buffer.ContentType.IsOfType("Cinnabar");
            LanguageClient.Log("Cinnabar editor content type: " + current.TypeName + " -> " + buffer.ContentType.TypeName);
            return repaired;
        }
    }
}
