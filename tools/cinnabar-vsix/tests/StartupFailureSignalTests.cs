using System;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace Cinnabar.Tools
{
    internal static class StartupFailureSignalTests
    {
        private const string Prefix = @"Local\Crucible.StartupFailed.";

        private static void Check(bool condition)
        {
            if (!condition) throw new InvalidOperationException("Startup failure signal assertion failed.");
        }

        public static int Main()
        {
            using (var launch = new StartupFailureSignal())
            using (var unrelated = new StartupFailureSignal())
            {
                Check(launch.Token.Length == 32 && Guid.TryParseExact(launch.Token, "N", out _));
                Check(launch.Token != unrelated.Token);
                Check(!launch.HasFailed());
                using (var inspection = EventWaitHandle.OpenExisting(Prefix + launch.Token, EventWaitHandleRights.ReadPermissions))
                using (var user = WindowsIdentity.GetCurrent())
                {
                    var security = inspection.GetAccessControl();
                    Check(security.AreAccessRulesProtected);
                    var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
                    Check(rules.Count == 1);
                    var rule = (EventWaitHandleAccessRule)rules[0];
                    Check(rule.IdentityReference.Equals(user.User));
                    Check(rule.AccessControlType == AccessControlType.Allow);
                }
                // A compiler needs only event-modification access.
                using (var child = EventWaitHandle.OpenExisting(Prefix + launch.Token, EventWaitHandleRights.Modify))
                    Check(child.Set());
                Check(launch.HasFailed());
                Check(!launch.TryMarkConnected());
                Check(launch.HasFailed(exited: true));
                Check(!unrelated.HasFailed());
            }
            using (var stale = new StartupFailureSignal())
            {
                Check(stale.HasFailed(exited: true)); // old compiler exited without signal
                Check(!stale.TryMarkConnected());
            }
            using (var ready = new StartupFailureSignal())
            {
                Check(ready.TryMarkConnected());
                Check(!ready.HasFailed(exited: true)); // normal established session exit
                using (var child = EventWaitHandle.OpenExisting(Prefix + ready.Token, EventWaitHandleRights.Modify))
                    Check(child.Set());
                Check(ready.HasFailed());
            }
            var disposed = new StartupFailureSignal();
            string token = disposed.Token;
            disposed.Dispose();
            disposed.Dispose();
            Check(!disposed.TryMarkConnected());
            try
            {
                using (EventWaitHandle.OpenExisting(Prefix + token)) { }
                throw new InvalidOperationException("Disposed event still exists.");
            }
            catch (WaitHandleCannotBeOpenedException) { }
            Console.WriteLine("PASS startup failure event ACL, per-launch state, stale exit, ownership and disposal");
            return 0;
        }
    }
}
