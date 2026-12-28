using System;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace Cinnabar.Tools
{
    internal static class StartupFailureSignalTests
    {
        private const string Prefix = @"Local\Crucible.StartupFailed.";

        private static void Check(bool condition)
        {
            if (!condition) throw new InvalidOperationException("Startup failure signal assertion failed.");
        }

        private sealed class CountingPipe : IDisposable
        {
            private int count;
            internal int Count => Volatile.Read(ref count);
            public void Dispose() => Interlocked.Increment(ref count);
        }

        private static void Signal(StartupFailureSignal launch)
        {
            using (var child = EventWaitHandle.OpenExisting(Prefix + launch.Token, EventWaitHandleRights.Modify))
            {
                Check(child.Set());
            }
        }

        private static void WaitForFailure(StartupFailureSignal launch)
        {
            // Do not call HasFailed first: exercise the registered wait, rather
            // than letting synchronous observation complete the task for it.
            Check(launch.Failure.Wait(TimeSpan.FromSeconds(5)));
            Check(launch.HasFailed());
        }

        private static void TestPendingPipe()
        {
            using (var launch = new StartupFailureSignal())
            {
                string name = "Cinnabar.StartupFailure.Test." + Guid.NewGuid().ToString("N");
                using (var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
                using (var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous))
                {
                    var connection = server.WaitForConnectionAsync();
                    client.Connect(5000);
                    Check(connection.Wait(TimeSpan.FromSeconds(5)));
                    Check(launch.TryAdopt(client));
                    var pendingRead = client.ReadAsync(new byte[1], 0, 1);
                    Check(!pendingRead.IsCompleted);
                    // The server intentionally remains alive without sending an
                    // initialization response: the signal must break this read.
                    Signal(launch);
                    WaitForFailure(launch);
                    Check(Task.WhenAny(pendingRead, Task.Delay(5000)).GetAwaiter().GetResult() == pendingRead);
                    if (pendingRead.IsFaulted)
                    {
                        Check(pendingRead.Exception != null);
                    }
                    else
                    {
                        Check(pendingRead.IsCanceled || pendingRead.Result == 0);
                    }
                    Check(!client.IsConnected);
                }
            }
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
                // A compiler needs only event-modification access. A failure
                // before adoption latches independently, leaving the caller's
                // unadopted stream for that caller to dispose.
                Signal(launch);
                WaitForFailure(launch);
                var unadopted = new CountingPipe();
                Check(!launch.TryAdopt(unadopted));
                Check(unadopted.Count == 0);
                Check(launch.HasFailed(exited: true));
                Check(!unrelated.HasFailed());
            }
            using (var racing = new StartupFailureSignal())
            {
                var pipe = new CountingPipe();
                Signal(racing);
                // Even if the registered wait has not run yet, adoption must
                // observe the set event synchronously and fail closed.
                Check(!racing.TryAdopt(pipe));
                WaitForFailure(racing);
                Check(pipe.Count == 0);
            }
            using (var stale = new StartupFailureSignal())
            {
                Check(stale.HasFailed(exited: true)); // old compiler exited without signal
                WaitForFailure(stale);
                Check(!stale.TryAdopt(new CountingPipe()));
            }
            using (var ready = new StartupFailureSignal())
            {
                var pipe = new CountingPipe();
                Check(ready.TryAdopt(pipe));
                Check(!ready.HasFailed(exited: true)); // normal established session exit
                Check(!ready.Failure.IsCompleted);
                Check(pipe.Count == 0);
                Signal(ready); // explicit startup signal must also win after adoption
                WaitForFailure(ready);
                Check(pipe.Count == 1);
                Check(!ready.TryAdopt(new CountingPipe()));
            }
            using (var oldLaunch = new StartupFailureSignal())
            using (var replacement = new StartupFailureSignal())
            {
                var oldCommand = new CountingPipe();
                var oldEditor = new CountingPipe();
                var newEditor = new CountingPipe();
                Check(oldLaunch.TryAdopt(oldCommand));
                oldCommand.Dispose(); // serialized command -> editor handoff
                Check(oldLaunch.TryAdopt(oldEditor));
                Check(replacement.TryAdopt(newEditor));
                Signal(oldLaunch);
                WaitForFailure(oldLaunch);
                Check(oldCommand.Count == 1 && oldEditor.Count == 1);
                Check(newEditor.Count == 0 && !replacement.Failure.IsCompleted);
                Signal(replacement);
                WaitForFailure(replacement);
                Check(newEditor.Count == 1);
            }
            TestPendingPipe();
            var disposed = new StartupFailureSignal();
            string token = disposed.Token;
            disposed.Dispose();
            disposed.Dispose();
            Check(!disposed.TryAdopt(new CountingPipe()));
            Check(disposed.Failure.IsCanceled);
            // Registered wait unregistration intentionally does not wait on
            // the callback. Require eventual handle removal, without racing
            // that worker's short cleanup interval.
            Check(SpinWait.SpinUntil(() =>
            {
                try
                {
                    using (EventWaitHandle.OpenExisting(Prefix + token)) { }
                    return false;
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                    return true;
                }
            }, TimeSpan.FromSeconds(5)));
            Console.WriteLine("PASS startup failure event ACL, independent wait, late named-pipe failure, handoff, replacement, stale exit and disposal");
            return 0;
        }
    }
}
