using System;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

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
        private bool failed, connected;
        internal string Token { get; }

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
            }
        }

        // An older executable can exit without signaling the new protocol.
        // Treat that as terminal startup failure rather than retrying forever.
        internal bool HasFailed(bool exited = false)
        {
            lock (gate)
            {
                if (signal == null) return true;
                failed |= signal.WaitOne(0) || (exited && !connected);
                return failed;
            }
        }

        internal bool TryMarkConnected()
        {
            lock (gate)
            {
                if (signal == null || failed || signal.WaitOne(0)) return false;
                connected = true;
                return true;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                signal?.Dispose();
                signal = null;
            }
        }
    }
}
