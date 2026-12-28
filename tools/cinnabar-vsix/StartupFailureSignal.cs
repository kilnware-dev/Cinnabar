using System;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace Cinnabar.Tools
{
    // One signal per owned compiler launch. The child can signal failure, but
    // neither the editor nor toolbar may accidentally restart that failed
    // launch. Only the explicit workspace lifecycle owns replacement.
    internal sealed class StartupFailureSignal : IDisposable
    {
        private const string Prefix = @"Local\Crucible.StartupFailed.";
        private readonly object gate = new object();
        private EventWaitHandle signal;
        private RegisteredWaitHandle monitor;
        private IDisposable adoptedPipe;
        private bool failed, connected;
        private readonly TaskCompletionSource<bool> failure =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Token { get; }
        internal Task Failure => failure.Task;

        internal StartupFailureSignal()
        {
            Token = Guid.NewGuid().ToString("N");
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var user = identity.User ?? throw new InvalidOperationException("Cannot identify the workspace launcher.");
                var security = new EventWaitHandleSecurity();
                security.SetOwner(user);
                security.SetAccessRuleProtection(true, false);
                security.AddAccessRule(new EventWaitHandleAccessRule(user, EventWaitHandleRights.FullControl, AccessControlType.Allow));
                var created = new EventWaitHandle(false, EventResetMode.ManualReset, Prefix + Token, out bool createdNew, security);
                if (!createdNew)
                {
                    created.Dispose();
                    throw new InvalidOperationException("Workspace startup event already exists.");
                }
                signal = created;
                try
                {
                    monitor = ThreadPool.RegisterWaitForSingleObject(signal, (_, __) => HasFailed(),
                        null, Timeout.Infinite, executeOnlyOnce: true);
                }
                catch
                {
                    created.Dispose();
                    signal = null;
                    throw;
                }
            }
        }

        // Called only under gate. Capture this launch's stream before releasing
        // ownership; neither the callback nor its cleanup touches global state.
        private void LatchFailureLocked()
        {
            if (failed)
            {
                return;
            }
            failed = true;
            var pipe = adoptedPipe;
            adoptedPipe = null;
            // Do not dispose a transport while a caller may hold the workspace
            // gate. RPC disconnection and initialization can race this failure.
            _ = Task.Run(() =>
            {
                try
                {
                    pipe?.Dispose();
                    failure.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    failure.TrySetException(ex);
                }
            });
        }

        // An older executable can exit without signaling the new protocol.
        // Treat that as terminal startup failure rather than retrying forever.
        internal bool HasFailed(bool exited = false)
        {
            lock (gate)
            {
                if (signal == null) return true;
                if (signal.WaitOne(0) || (exited && !connected))
                {
                    LatchFailureLocked();
                }
                return failed;
            }
        }

        // The workspace gate serializes ordinary command/editor handoff, which
        // closes the old stream first. Keep only the last adopted stream, so a
        // signal after pipe discovery also aborts its pending RPC initialization.
        internal bool TryAdopt(IDisposable pipe)
        {
            if (pipe == null)
            {
                throw new ArgumentNullException(nameof(pipe));
            }
            lock (gate)
            {
                if (signal == null || failed)
                {
                    return false;
                }
                if (signal.WaitOne(0))
                {
                    LatchFailureLocked();
                    return false;
                }
                connected = true;
                adoptedPipe = pipe;
                return true;
            }
        }

        public void Dispose()
        {
            RegisteredWaitHandle registration;
            EventWaitHandle handle;
            lock (gate)
            {
                registration = monitor;
                monitor = null;
                handle = signal;
                signal = null;
                adoptedPipe = null;
                if (!failed)
                {
                    failure.TrySetCanceled();
                }
            }
            // Unregister without waiting on the callback (which also locks gate).
            registration?.Unregister(null);
            handle?.Dispose();
        }
    }
}
