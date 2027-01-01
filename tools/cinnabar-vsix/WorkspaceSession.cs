using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;

namespace Cinnabar.Tools
{
    // One session per opened workspace, owned by the extension rather than
    // the editor's document-triggered language client.
    internal static class WorkspaceSession
    {
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);
        private static readonly object StartupLock = new object();
        private static CancellationTokenSource commandStartup;
        private static int editorWaiters;
        private sealed class WorkspaceProcess
        {
            internal readonly Process Child;
            internal readonly StartupFailureSignal Startup;
            internal WorkspaceProcess(Process child, StartupFailureSignal startup)
            {
                Child = child;
                Startup = startup;
            }
        }
        private static WorkspaceProcess process;
        private static string manifest;
        private static NamedPipeClientStream editorPipe;
        private static JsonRpc commandRpc;
        private static FileSystemWatcher watcher;
        private static volatile bool shuttingDown;
        private static volatile string requestedManifest;
        internal static string CurrentManifest => Volatile.Read(ref manifest);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public uint cb;
            public string lpReserved, lpDesktop, lpTitle;
            public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public ushort wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess, hThread;
            public uint dwProcessId, dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateProcessW(string application, StringBuilder commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags,
            IntPtr environment, string currentDirectory, ref StartupInfo startup, out ProcessInformation information);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("kernel32.dll")]
        private static extern bool TerminateProcess(IntPtr processHandle, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);

        internal static Process StartConsole(string executable, string arguments, string directory, bool workspace = false, Action onStarted = null)
        {
            const uint createNewConsole = 0x00000010;
            var startup = new StartupInfo { cb = (uint)Marshal.SizeOf(typeof(StartupInfo)) };
            var command = new StringBuilder("\"" + executable + "\" " + arguments);
            if (!CreateProcessW(executable, command, IntPtr.Zero, IntPtr.Zero, false,
                    createNewConsole, IntPtr.Zero, directory, ref startup, out var information))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                onStarted?.Invoke();
                var child = Process.GetProcessById((int)information.dwProcessId);
                try
                {
                    // Hold a real process handle before releasing CreateProcess's
                    // handle, so a quickly exiting child cannot become a stale PID.
                    if (workspace || onStarted != null) _ = child.Handle;
                    return child;
                }
                catch { child.Dispose(); throw; }
            }
            catch
            {
                // On an attachment failure, only this newly created workspace
                // child may be terminated. Never leave an unowned paused console.
                if (workspace) TerminateProcess(information.hProcess, 2);
                throw;
            }
            finally { CloseHandle(information.hThread); CloseHandle(information.hProcess); }
        }

        private const string StartupFailureMessage =
            "Crucible workspace startup failed. Check its console, ensure the compiler is current, and use Console to reconnect.";

        private static async Task ObserveStartupFailureAsync(WorkspaceProcess owner)
        {
            string detail = null;
            try
            {
                await owner.Startup.Failure.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                detail = " Workspace transport close failed: " + ex.Message;
            }
            if (!shuttingDown && ReferenceEquals(Volatile.Read(ref process), owner))
            {
                LanguageClient.Log(StartupFailureMessage + detail);
            }
        }

        private static void StartLocked(string path)
        {
            if (shuttingDown) throw new OperationCanceledException();
            var previous = Volatile.Read(ref process);
            if (previous != null && string.Equals(manifest, path, StringComparison.OrdinalIgnoreCase))
            {
                bool exited = previous.Child == null || previous.Child.HasExited;
                if (previous.Startup.HasFailed(exited) || !exited) return;
            }
            StopLocked();
            var executable = LanguageClient.TrustedExecutable;
            manifest = path;
            LanguageClient.Log("Starting Crucible console: " + executable + " \"" + manifest + "\"");
            var startup = new StartupFailureSignal();
            Process child;
            try
            {
                child = StartConsole(executable, "--workspace-console " + startup.Token + " \"" + manifest + "\"",
                    Path.GetDirectoryName(manifest), workspace: true);
            }
            catch
            {
                // A stale compiler may exit before a managed Process can be
                // attached. Keep a terminal launch record even with no child.
                startup.HasFailed(exited: true);
                var failedLaunch = new WorkspaceProcess(null, startup);
                Volatile.Write(ref process, failedLaunch);
                _ = ObserveStartupFailureAsync(failedLaunch);
                if (shuttingDown) Terminate(Interlocked.Exchange(ref process, null));
                throw;
            }
            var owner = new WorkspaceProcess(child, startup);
            Volatile.Write(ref process, owner);
            _ = ObserveStartupFailureAsync(owner);
            if (shuttingDown)
            {
                Terminate(Interlocked.Exchange(ref process, null));
                throw new OperationCanceledException();
            }
            child.Exited += (_, __) =>
            {
                if (ReferenceEquals(Volatile.Read(ref process), owner))
                {
                    owner.Startup.HasFailed(exited: true);
                    try
                    {
                        var code = child.ExitCode;
                        LanguageClient.Log("Crucible console exited with code " + code +
                            " (0x" + code.ToString("X8") + "). Use Console to reconnect.");
                    }
                    catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception)
                    {
                        // Explicit shutdown may have disposed the owned process.
                        if (ReferenceEquals(Volatile.Read(ref process), owner)) LanguageClient.Log(ex.Message);
                    }
                }
            };
            child.EnableRaisingEvents = true;
            LanguageClient.Log("Crucible PID " + child.Id + "; waiting for its private LSP endpoint.");

            watcher = new FileSystemWatcher(Path.GetDirectoryName(manifest), Path.GetFileName(manifest));
            watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
            watcher.Changed += (_, __) => RefreshManifest();
            watcher.Created += (_, __) => RefreshManifest();
            watcher.Renamed += (_, __) => RefreshManifest();
            watcher.Deleted += (_, __) => RefreshManifest();
            watcher.EnableRaisingEvents = true;
        }

        private static void RefreshManifest()
        {
            _ = Task.Run(async () =>
            {
                try { await BuildCommands.RefreshAsync(); }
                catch (Exception ex) { LanguageClient.Log("Manifest refresh: " + ex.Message); }
            });
        }

        private static async Task<NamedPipeClientStream> ConnectAsync(CancellationToken token)
        {
            var owner = Volatile.Read(ref process);
            var waiting = Stopwatch.StartNew();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (shuttingDown || !ReferenceEquals(owner, Volatile.Read(ref process)))
                    throw new OperationCanceledException();
                if (owner == null) throw new InvalidOperationException("Crucible exited before exposing its workspace endpoint.");
                bool exited = owner.Child == null || owner.Child.HasExited;
                if (owner.Startup.HasFailed(exited)) throw new InvalidOperationException(StartupFailureMessage);
                if (exited) throw new InvalidOperationException("Crucible exited before exposing its workspace endpoint.");
                var pipe = new NamedPipeClientStream(".", "Crucible.Lsp." + owner.Child.Id, PipeDirection.InOut,
                    PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
                try
                {
                    await Task.Run(() => pipe.Connect(250), token);
                    if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid) || pid != (uint)owner.Child.Id)
                        throw new InvalidOperationException("The pipe does not belong to the newly started Crucible process.");
                    token.ThrowIfCancellationRequested();
                    if (shuttingDown || !ReferenceEquals(owner, Volatile.Read(ref process)))
                        throw new OperationCanceledException();
                    if (!owner.Startup.TryAdopt(pipe)) throw new InvalidOperationException(StartupFailureMessage);
                    return pipe;
                }
                catch (Exception ex) when (ex is TimeoutException ||
                    (ex is IOException && ((ex.HResult & 0xffff) == 121 || (ex.HResult & 0xffff) == 231 ||
                        (ex.HResult & 0xffff) == 233 || (ex.HResult & 0xffff) == 2)))
                {
                    pipe.Dispose();
                    await Task.Delay(250, token);
                    if (waiting.Elapsed >= TimeSpan.FromSeconds(30))
                    {
                        LanguageClient.Log("Still waiting for the running Crucible process to expose its endpoint.");
                        waiting.Restart();
                    }
                }
                catch { pipe.Dispose(); throw; }
            }
        }

        // Until VS needs document services, the toolbar uses a command-only
        // connection. It is handed off to the real language client, never to
        // another Crucible process.
        private static async Task StartCommandsLockedAsync(CancellationToken token)
        {
            var owner = Volatile.Read(ref process);
            if (commandRpc != null || editorPipe != null || owner == null) return;
            var pipe = await ConnectAsync(token);
            JsonRpc rpc = null;
            try
            {
                var target = new SemanticNotifications();
                rpc = new JsonRpc(pipe, pipe, target);
                target.Bind(rpc);
                commandRpc = rpc;
                rpc.Disconnected += (_, __) =>
                {
                    target.Retire();
                    if (Interlocked.CompareExchange(ref commandRpc, null, rpc) == rpc)
                        pipe.Dispose();
                    BuildCommands.Disconnect(rpc);
                };
                rpc.StartListening();
                var initialize = rpc.InvokeWithParameterObjectAsync<JObject>("initialize", new
                {
                    processId = Process.GetCurrentProcess().Id,
                    rootUri = new Uri(Path.GetDirectoryName(manifest) + Path.DirectorySeparatorChar).AbsoluteUri,
                    capabilities = new { },
                    initializationOptions = new { cinnabarWorkspaceOnly = true }
                });
                await Task.WhenAny(initialize, Task.Delay(Timeout.Infinite, token));
                token.ThrowIfCancellationRequested();
                await initialize;
                using (token.Register(() => rpc.Dispose()))
                    await rpc.NotifyWithParameterObjectAsync("initialized", new { });
                token.ThrowIfCancellationRequested();
                BuildCommands.Connect(rpc);
                if (!ReferenceEquals(commandRpc, rpc)) BuildCommands.Disconnect(rpc);
                _ = BuildCommands.RefreshSafelyAsync();
                LanguageClient.Log("Crucible toolbar connected: " + manifest);
            }
            catch
            {
                if (rpc != null) { BuildCommands.Disconnect(rpc); rpc.Dispose(); }
                else pipe.Dispose();
                commandRpc = null;
                throw;
            }
        }

        private static void StopCommandsLocked()
        {
            var rpc = commandRpc;
            commandRpc = null;
            if (rpc == null) return;
            BuildCommands.Disconnect(rpc);
            rpc.Dispose();
        }

        private static void CancelCommandStartup()
        {
            lock (StartupLock) commandStartup?.Cancel();
        }

        // Toolbar initialization is optional and must yield to the editor.
        // The task owns its cancellation source until it releases the gate.
        private static void QueueCommandsLocked()
        {
            if (shuttingDown || Volatile.Read(ref editorWaiters) != 0 ||
                editorPipe != null || commandRpc != null || Volatile.Read(ref process)?.Startup.HasFailed() == true) return;
            lock (StartupLock)
            {
                if (commandStartup != null && !commandStartup.IsCancellationRequested) return;
                var startup = new CancellationTokenSource();
                commandStartup = startup;
                _ = Task.Run(async () =>
                {
                    bool held = false;
                    try
                    {
                        await Gate.WaitAsync(startup.Token);
                        held = true;
                        startup.Token.ThrowIfCancellationRequested();
                        if (!shuttingDown && Volatile.Read(ref editorWaiters) == 0 &&
                            string.Equals(manifest, requestedManifest, StringComparison.OrdinalIgnoreCase))
                            await StartCommandsLockedAsync(startup.Token);
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex) { LanguageClient.Log("Crucible command connection: " + ex.Message + ". Use Console to reconnect."); }
                    finally
                    {
                        lock (StartupLock)
                        {
                            if (ReferenceEquals(commandStartup, startup)) commandStartup = null;
                            startup.Dispose();
                        }
                        if (held) Gate.Release();
                    }
                });
            }
        }

        internal static bool IsHealthy(string path)
        {
            var owner = Volatile.Read(ref process);
            if (owner?.Child == null || !string.Equals(CurrentManifest, path, StringComparison.OrdinalIgnoreCase)) return false;
            try { return !owner.Child.HasExited && !owner.Startup.HasFailed() && ReferenceEquals(owner, Volatile.Read(ref process)); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception) { return false; }
        }

        internal static void FocusConsole()
        {
            var owner = Volatile.Read(ref process);
            if (owner?.Child == null) return;
            try
            {
                owner.Child.Refresh();
                var window = owner.Child.HasExited ? IntPtr.Zero : owner.Child.MainWindowHandle;
                if (window != IntPtr.Zero && ReferenceEquals(owner, Volatile.Read(ref process)))
                {
                    ShowWindowAsync(window, 9); // SW_RESTORE
                    SetForegroundWindow(window); // Best effort under Windows focus rules.
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception)
            { LanguageClient.Log("Crucible console focus: " + ex.Message); }
        }

        internal static async Task SelectAsync(string path, CancellationToken token)
        {
            if (!string.Equals(path, requestedManifest, StringComparison.OrdinalIgnoreCase))
                CancelCommandStartup();
            requestedManifest = path;
            await Gate.WaitAsync(token);
            try
            {
                if (!string.Equals(path, requestedManifest, StringComparison.OrdinalIgnoreCase)) return;
                if (path == null) { StopLocked(); return; }
                StartLocked(path);
                QueueCommandsLocked();
            }
            finally { Gate.Release(); }
        }

        internal static async Task RestartAsync(string path, CancellationToken token)
        {
            CancelCommandStartup();
            requestedManifest = path;
            await Gate.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                StopLocked();
                StartLocked(path);
                QueueCommandsLocked();
            }
            finally { Gate.Release(); }
        }

        internal static async Task<NamedPipeClientStream> ConnectEditorAsync(string path, CancellationToken token)
        {
            Interlocked.Increment(ref editorWaiters);
            CancelCommandStartup();
            bool held = false;
            try
            {
                await Gate.WaitAsync(token);
                held = true;
                if (requestedManifest == null) requestedManifest = path;
                StartLocked(path);
                // Don't tear down a command connection in the middle of a build.
                await BuildCommands.WaitForIdleAsync(token);
                try { StopCommandsLocked(); }
                finally { BuildCommands.ReleaseIdle(); }
                if (editorPipe != null) throw new InvalidOperationException("Crucible already has an editor connection.");
                editorPipe = await ConnectAsync(token);
                return editorPipe;
            }
            finally
            {
                Interlocked.Decrement(ref editorWaiters);
                if (held)
                {
                    if (editorPipe == null) QueueCommandsLocked();
                    Gate.Release();
                }
            }
        }

        internal static async Task ReleaseEditorAsync(NamedPipeClientStream pipe)
        {
            if (pipe == null) return;
            await Gate.WaitAsync();
            try
            {
                if (!ReferenceEquals(editorPipe, pipe)) return;
                editorPipe = null;
                pipe.Dispose();
                var owner = Volatile.Read(ref process);
                if (!shuttingDown && owner?.Child != null && !owner.Child.HasExited && !owner.Startup.HasFailed() &&
                    string.Equals(manifest, requestedManifest, StringComparison.OrdinalIgnoreCase))
                    QueueCommandsLocked();
            }
            catch (Exception ex) { LanguageClient.Log("Crucible command connection: " + ex.Message); }
            finally { Gate.Release(); }
        }

        private static void StopLocked()
        {
            watcher?.Dispose(); watcher = null;
            StopCommandsLocked();
            editorPipe?.Dispose(); editorPipe = null;
            manifest = null;
            Terminate(Interlocked.Exchange(ref process, null));
        }

        private static void Terminate(WorkspaceProcess owner)
        {
            if (owner == null) return;
            try { if (owner.Child != null && !owner.Child.HasExited) owner.Child.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException || ex is Win32Exception)
            { LanguageClient.Log("Crucible console close: " + ex.Message); }
            finally
            {
                owner.Startup.Dispose();
                owner.Child?.Dispose();
            }
        }

        internal static async Task ShutdownAsync()
        {
            shuttingDown = true;
            CancelCommandStartup();
            // Do not depend on the asynchronous package teardown finishing
            // before devenv exits to stop the console it owns.
            Terminate(Interlocked.Exchange(ref process, null));
            await Gate.WaitAsync();
            try { StopLocked(); }
            finally { Gate.Release(); }
        }
    }
}
