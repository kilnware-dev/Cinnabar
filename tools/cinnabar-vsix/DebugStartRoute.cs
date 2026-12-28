using System;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.OLE.Interop;

namespace Cinnabar.Tools
{
    // F5 is already Visual Studio's Debug.Start command. Route that command
    // through the selected Cinnabar target only in our workspace and only
    // before debugging begins; never rewrite the user's global keybindings.
    internal sealed class DebugStartRoute : IOleCommandTarget
    {
        // Standard IOleCommandTarget results from OLECMDERR in docobj.h.
        internal const int CommandNotSupported = unchecked((int)0x80040100);
        internal const int CommandDisabled = unchecked((int)0x80040101);

        private readonly Func<bool> ownsWorkspace;
        private readonly Func<bool> designMode;
        private readonly Func<bool> ready;
        private readonly Action launch;

        internal DebugStartRoute(Func<bool> ownsWorkspace, Func<bool> designMode,
            Func<bool> ready, Action launch)
        {
            this.ownsWorkspace = ownsWorkspace;
            this.designMode = designMode;
            this.ready = ready;
            this.launch = launch;
        }

        private bool Handles(Guid group, uint id) =>
            group == VSConstants.GUID_VSStandardCommandSet97 &&
            id == (uint)VSConstants.VSStd97CmdID.Start &&
            ownsWorkspace() && designMode();

        public int QueryStatus(ref Guid group, uint count, OLECMD[] commands, IntPtr text)
        {
            if (count != 1 || commands == null || commands.Length == 0 ||
                !Handles(group, commands[0].cmdID))
                return CommandNotSupported;

            var flags = OLECMDF.OLECMDF_SUPPORTED;
            if (ready()) flags |= OLECMDF.OLECMDF_ENABLED;
            commands[0].cmdf = (uint)flags;
            return VSConstants.S_OK;
        }

        public int Exec(ref Guid group, uint id, uint options, IntPtr input, IntPtr output)
        {
            if (!Handles(group, id)) return CommandNotSupported;
            if (!ready()) return CommandDisabled;
            launch();
            return VSConstants.S_OK;
        }
    }
}