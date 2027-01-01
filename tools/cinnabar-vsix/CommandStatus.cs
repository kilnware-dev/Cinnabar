using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Cinnabar.Tools
{
    internal static class CommandStatus
    {
        private static readonly CommandFeedbackState state = new CommandFeedbackState();

        private static void TrySetText(string text, bool initial = false)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var bar = ServiceProvider.GlobalProvider.GetService(typeof(SVsStatusbar)) as IVsStatusbar;
                if (bar == null || ErrorHandler.Failed(bar.IsFrozen(out var frozen)) || frozen != 0) return;
                if (!initial && (ErrorHandler.Failed(bar.GetText(out var previous)) || !state.OwnsText(previous))) return;
                if (ErrorHandler.Succeeded(bar.SetText(text))) state.RecordText(text);
            }
            catch (Exception ex) { Trace.WriteLine(ex, "Cinnabar"); }
        }

        internal static void Begin(CommandFeedback feedback)
        {
            try
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if (!feedback.Current) return;
                state.Begin(feedback);
                TrySetText(feedback.Preparing, initial: true);
            }
            catch (Exception ex) { Trace.WriteLine(ex, "Cinnabar"); }
        }

        // UI feedback is best-effort. In particular, scheduler exceptions at
        // shutdown must not leak the command semaphore or fail a launch.
        private static void Schedule(Func<Task> work)
        {
            try
            {
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    try { await work(); }
                    catch (Exception ex) { Trace.WriteLine(ex, "Cinnabar"); }
                });
            }
            catch (Exception ex) { Trace.WriteLine(ex, "Cinnabar"); }
        }

        internal static void Finish(CommandFeedback feedback, string text, bool failed = false)
        {
            try
            {
                if (feedback == null || !feedback.Current) return;
                CrucibleOutput.Write(text);
                Schedule(async () =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (!state.IsCurrent(feedback)) return;
                    TrySetText(text);
                    if (failed)
                    {
                        try { CrucibleOutput.Activate(); }
                        catch (Exception ex) { Trace.WriteLine(ex, "Cinnabar"); }
                    }
                    state.Complete(feedback);
                });
            }
            catch (Exception ex) { Trace.WriteLine(ex, "Cinnabar"); }
        }

        internal static void RefreshCommands()
        {
            Schedule(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var changed = state.Invalidated;
                if (changed != null)
                {
                    TrySetText(changed.Changed);
                    state.Complete(changed);
                }
                var shell = ServiceProvider.GlobalProvider.GetService(typeof(SVsUIShell)) as IVsUIShell;
                shell?.UpdateCommandUI(0);
            });
        }
    }
}
