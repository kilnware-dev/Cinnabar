using System;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell.Events;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;

namespace Cinnabar.Tools
{
    // Explicitly emit CodeBase even when CreatePkgDef ignores RegisterUsing.
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class CinnabarCodeBaseAttribute : RegistrationAttribute
    {
        public override void Register(RegistrationContext context)
        {
            using (var key = context.CreateKey(@"Packages\" + context.ComponentType.GUID.ToString("B")))
            {
                key.SetValue("CodeBase", @"$PackageFolder$\Cinnabar.dll");
            }
        }

        public override void Unregister(RegistrationContext context)
        {
            // PackageRegistration removes the entire package key.
        }
    }

    [CinnabarCodeBase]
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true,
        RegisterUsing = RegistrationMethod.CodeBase)]
    [ProvideMenuResource("Menus.ctmenu", 4)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.SolutionExists_string, PackageAutoLoadFlags.BackgroundLoad)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.FolderOpened_string, PackageAutoLoadFlags.BackgroundLoad)]
    [Guid("1B57D0D0-9BCC-4D14-911B-142A9E12E83B")]
    public sealed class CinnabarPackage : AsyncPackage
    {
        private static readonly Guid CommandSet = new Guid("5AB6D97B-B983-40BB-B239-CA0C921C3D98");

        private readonly SemaphoreSlim workspaceGate = new SemaphoreSlim(1, 1);
        private readonly object workspaceRequests = new object();
        private CancellationTokenSource workspaceCancellation;
        private IVsRegisterPriorityCommandTarget debugCommandService;
        private DebugStartRoute debugRoute;
        private uint debugCommandCookie;
        private bool debugCommandRegistered;

        protected override async Task InitializeAsync(CancellationToken cancellationToken,
            IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var service = await GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
            if (service == null)
                throw new InvalidOperationException("Visual Studio's command service is unavailable.");
            AddCommand(service, 0x0101, "run");
            AddCommand(service, 0x0102, BuildCommands.DebugCurrentAction);
            await RegisterDebugShortcutAsync(cancellationToken);
            service.AddCommand(new OleMenuCommand((_, __) => QueueWorkspaceUpdate(null, false, console: true),
                new CommandID(CommandSet, 0x0103)));
            AddCombo(service, 0x0110, 0x0111, "platform");
            AddCombo(service, 0x0112, 0x0113, "profile");
            AddCombo(service, 0x0114, 0x0115, "target");
            service.AddCommand(new OleMenuCommand((_, e) =>
            {
                if (!(e is OleMenuCmdEventArgs args)) return;
                if (args.OutValue != IntPtr.Zero)
                    Marshal.GetNativeVariantForObject(BuildCommands.Arguments, args.OutValue);
                else if (args.InValue is string value) BuildCommands.Arguments = value;
            }, new CommandID(CommandSet, 0x0116)));
            service.AddCommand(new OleMenuCommand((_, e) =>
            {
                if (e is OleMenuCmdEventArgs args && args.OutValue != IntPtr.Zero)
                    Marshal.GetNativeVariantForObject(Array.Empty<string>(), args.OutValue);
            }, new CommandID(CommandSet, 0x0117)));
            await CrucibleOutput.InitializeAsync();
            CrucibleOutput.Write("Cinnabar selected-target commands registered.");

            SolutionEvents.OnAfterOpenSolution += OnWorkspaceOpened;
            SolutionEvents.OnAfterOpenFolder += OnFolderOpened;
            SolutionEvents.OnAfterCloseSolution += OnWorkspaceClosed;
            SolutionEvents.OnAfterCloseFolder += OnFolderClosed;
            // The autoload context may already be active before our package
            // subscribes to workspace events. Check the current workspace too.
            QueueWorkspaceUpdate(null, false);
        }

        private async Task RegisterDebugShortcutAsync(CancellationToken cancellationToken)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            debugCommandService = await GetServiceAsync(typeof(SVsRegisterPriorityCommandTarget))
                as IVsRegisterPriorityCommandTarget;
            var dte = await GetServiceAsync(typeof(EnvDTE.DTE)) as EnvDTE.DTE;
            if (debugCommandService == null || dte == null)
            {
                CrucibleOutput.Write("The workspace-scoped F5 shortcut could not be registered.");
                return;
            }

            debugRoute = new DebugStartRoute(
                () => WorkspaceSession.CurrentManifest != null,
                () =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    try { return dte.Debugger.CurrentMode == EnvDTE.dbgDebugMode.dbgDesignMode; }
                    catch (COMException) { return false; }
                },
                () => BuildCommands.IsReady,
                () =>
                {
                    var routeTimestamp = Stopwatch.GetTimestamp();
                    _ = JoinableTaskFactory.RunAsync(() => BuildCommands.ExecuteAsync(BuildCommands.DebugCurrentAction, routeTimestamp));
                });
            ErrorHandler.ThrowOnFailure(debugCommandService.RegisterPriorityCommandTarget(0, debugRoute,
                out debugCommandCookie));
            debugCommandRegistered = true;
        }

        private void OnWorkspaceOpened(object sender, OpenSolutionEventArgs e) =>
            QueueWorkspaceUpdate(null, false);

        private void OnFolderOpened(object sender, FolderEventArgs e) =>
            QueueWorkspaceUpdate(e.FolderPath, false);

        private void OnWorkspaceClosed(object sender, EventArgs e) =>
            QueueWorkspaceUpdate(null, true);

        private void OnFolderClosed(object sender, FolderEventArgs e) =>
            QueueWorkspaceUpdate(null, true);

        private void QueueWorkspaceUpdate(string folder, bool closing, bool console = false)
        {
            var next = CancellationTokenSource.CreateLinkedTokenSource(DisposalToken);
            lock (workspaceRequests)
            {
                workspaceCancellation?.Cancel();
                workspaceCancellation = next;
            }
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                try { await UpdateWorkspaceAsync(folder, closing, console, next.Token); }
                finally
                {
                    lock (workspaceRequests)
                    {
                        if (ReferenceEquals(workspaceCancellation, next)) workspaceCancellation = null;
                        next.Dispose();
                    }
                }
            });
        }

        private async Task UpdateWorkspaceAsync(string folder, bool closing, bool console, CancellationToken cancellationToken)
        {
            try
            {
                await workspaceGate.WaitAsync(cancellationToken);
                try
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                    var manifest = closing ? null : await LanguageClient.WorkspaceManifestAsync(cancellationToken, folder);
                    if (console)
                    {
                        manifest = manifest ?? WorkspaceSession.CurrentManifest ??
                            await LanguageClient.WorkspaceManifestAsync(cancellationToken, includeActiveDocument: true);
                        if (manifest == null) { LanguageClient.Log("No Cinnabar workspace for Console."); return; }
                        await LanguageClient.EnsureWorkspaceEditorAsync(manifest, cancellationToken, focusConsole: true);
                    }
                    else if (manifest != null)
                        await LanguageClient.EnsureWorkspaceEditorAsync(manifest, cancellationToken, focusConsole: false);
                    else await WorkspaceSession.SelectAsync(null, cancellationToken);
                }
                finally { workspaceGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { CrucibleOutput.Write((console ? "Crucible console connection failed: " : "Cinnabar workspace startup failed: ") + ex.Message); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (debugCommandRegistered)
                {
                    JoinableTaskFactory.Run(async () =>
                    {
                        await JoinableTaskFactory.SwitchToMainThreadAsync();
                        debugCommandService.UnregisterPriorityCommandTarget(debugCommandCookie);
                        debugCommandRegistered = false;
                        debugRoute = null;
                        debugCommandService = null;
                    });
                }
                SolutionEvents.OnAfterOpenSolution -= OnWorkspaceOpened;
                SolutionEvents.OnAfterOpenFolder -= OnFolderOpened;
                SolutionEvents.OnAfterCloseSolution -= OnWorkspaceClosed;
                SolutionEvents.OnAfterCloseFolder -= OnFolderClosed;
                lock (workspaceRequests) workspaceCancellation?.Cancel();
                _ = WorkspaceSession.ShutdownAsync();
            }
            base.Dispose(disposing);
        }

        private void AddCommand(OleMenuCommandService service, int id, string action)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var command = new OleMenuCommand((_, __) =>
            {
                _ = JoinableTaskFactory.RunAsync(() => BuildCommands.ExecuteAsync(action));
            }, new CommandID(CommandSet, id));
            command.BeforeQueryStatus += (_, __) => command.Enabled = BuildCommands.IsReady;
            service.AddCommand(command);
        }

        private void AddCombo(OleMenuCommandService service, int id, int listId, string field)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            service.AddCommand(new OleMenuCommand((_, e) =>
            {
                if (!(e is OleMenuCmdEventArgs args)) return;
                if (args.OutValue != IntPtr.Zero)
                    Marshal.GetNativeVariantForObject(BuildCommands.Selection(field), args.OutValue);
                else if (args.InValue is string value)
                    _ = JoinableTaskFactory.RunAsync(() => BuildCommands.ConfigureAsync(field, value));
            }, new CommandID(CommandSet, id)));
            service.AddCommand(new OleMenuCommand((_, e) =>
            {
                if (e is OleMenuCmdEventArgs args && args.OutValue != IntPtr.Zero)
                    Marshal.GetNativeVariantForObject(BuildCommands.Choices(field), args.OutValue);
            }, new CommandID(CommandSet, listId)));
        }
    }

    internal static class BuildCommands
    {
        internal const string DebugCurrentAction = "debug-current";
        private static readonly ConfigurationState<JsonRpc> configurationState = new ConfigurationState<JsonRpc>();
        private static readonly SemaphoreSlim busy = new SemaphoreSlim(1, 1);
        private static int automaticDiagnostics;
        private static CancellationTokenSource pendingLaunch;
        private static void CancelPendingLaunch()
        {
            var cancellation = Volatile.Read(ref pendingLaunch);
            if (cancellation == null) return;
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        internal static void MarkAutomaticDiagnostics() => Volatile.Write(ref automaticDiagnostics, 1);
        private static bool HasAutomaticDiagnostics => Volatile.Read(ref automaticDiagnostics) != 0;
        internal static string Arguments { get; set; } = "";
        internal static bool IsReady
        {
            get
            {
                var current = configurationState.Current;
                return configurationState.Connection != null && busy.CurrentCount != 0 &&
                    current?.Launch.Runnable == true && current.Launch.ModeValid;
            }
        }
        internal static async Task WaitForIdleAsync(CancellationToken token)
        {
            await busy.WaitAsync(token);
            CommandStatus.RefreshCommands();
        }
        internal static void ReleaseIdle()
        {
            busy.Release();
            CommandStatus.RefreshCommands();
        }
        internal static void Connect(JsonRpc rpc)
        {
            if (!ReferenceEquals(configurationState.Connection, rpc)) CancelPendingLaunch();
            configurationState.Connect(rpc);
            CommandStatus.RefreshCommands();
        }
        internal static void Disconnect(JsonRpc rpc)
        {
            if (configurationState.Disconnect(rpc))
            {
                CancelPendingLaunch();
                Volatile.Write(ref automaticDiagnostics, 0);
                CommandStatus.RefreshCommands();
                _ = CrucibleOutput.ClearBuildErrorsAsync(() =>
                    configurationState.Connection == null && !HasAutomaticDiagnostics);
            }
        }
        internal static void SetConfigurations(JsonRpc rpc, JObject values)
        {
            var previous = configurationState.Current;
            if (!configurationState.Update(rpc, values)) return;
            if (previous != null && !configurationState.Matches(rpc, previous)) CancelPendingLaunch();
            var error = values.Value<string>("error");
            if (!string.IsNullOrEmpty(error)) CrucibleOutput.Write("Manifest configuration: " + error);
            CommandStatus.RefreshCommands();
        }
        internal static string Selection(string field) => configurationState.Current?.Values?.Value<string>(field) ?? "";
        internal static string[] Choices(string field) =>
            configurationState.Current?.Values?[field + "s"]?.Values<string>().ToArray() ?? Array.Empty<string>();
        internal static async Task RefreshSafelyAsync()
        {
            try { await RefreshAsync(); }
            catch (Exception ex) { LanguageClient.Log("Configuration read failed: " + ex.Message); }
        }

        internal static async Task RefreshAsync()
        {
            var rpc = configurationState.Connection;
            if (rpc == null) return;
            var values = await rpc.InvokeWithParameterObjectAsync<JObject>("cinnabar/configurations", new { });
            SetConfigurations(rpc, values);
        }
        internal static async Task ConfigureAsync(string field, string value)
        {
            if (!Choices(field).Contains(value) || Selection(field) == value) return;
            // Do not wait behind an obsolete F5 request before changing target.
            CancelPendingLaunch();
            await busy.WaitAsync();
            try
            {
                CommandStatus.RefreshCommands();
                var rpc = configurationState.Connection;
                if (rpc == null || !Choices(field).Contains(value)) return;
                var values = await rpc.InvokeWithParameterObjectAsync<JObject>("cinnabar/configure", new JObject { [field] = value });
                SetConfigurations(rpc, values);
            }
            catch (Exception ex) { CrucibleOutput.Write("Configuration failed: " + ex.Message); }
            finally { ReleaseIdle(); }
        }

        private static async Task ReleaseLeaseAsync(JsonRpc rpc, string lease)
        {
            if (rpc == null || lease == null) return;
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    await rpc.InvokeWithParameterObjectAsync<JObject>("cinnabar/releaseLaunch", new { lease }, timeout.Token);
            }
            catch (Exception ex) { LanguageClient.Log("Crucible launch lease release failed: " + ex.Message); }
        }

        private static async Task ReleaseWhenExitedAsync(JsonRpc rpc, string lease, Process process)
        {
            using (process)
            {
                try
                {
                    var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    process.Exited += (_, __) => exited.TrySetResult(true);
                    process.EnableRaisingEvents = true;
                    if (process.HasExited) exited.TrySetResult(true);
                    await exited.Task.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // The launcher already created a process. Do not release
                    // an image whose delayed load or symbols could be in use.
                    LanguageClient.Log("Could not observe the launched process; preserving its Crucible lease: " + ex.Message);
                    return;
                }
            }
            await ReleaseLeaseAsync(rpc, lease).ConfigureAwait(false);
        }

        private static void SaveWorkspaceSources()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var manifest = LaunchMetadata.Canonical(WorkspaceSession.CurrentManifest);
            var root = manifest == null ? null : Path.GetDirectoryName(manifest);
            var dte = ServiceProvider.GlobalProvider.GetService(typeof(EnvDTE.DTE)) as EnvDTE.DTE;
            if (root == null || dte == null) throw new InvalidOperationException("The selected Cinnabar workspace is unavailable.");
            var prefix = root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            foreach (EnvDTE.Document document in dte.Documents)
            {
                if (document.Saved) continue;
                var path = LaunchMetadata.Canonical(document.FullName);
                if (path == null) continue;
                var extension = Path.GetExtension(path);
                bool source = string.Equals(extension, ".cb", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(extension, ".cbi", StringComparison.OrdinalIgnoreCase);
                if (!source && !LaunchMetadata.SamePath(path, manifest)) continue;
                // Do not save unrelated documents outside the active workspace.
                // A dirty possible external Cinnabar dependency must be saved
                // deliberately before a current-source build.
                if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Save the open Cinnabar source outside this workspace before launching: " + path);
                document.Save();
                if (!document.Saved) throw new InvalidOperationException("Save was cancelled; the selected target was not launched.");
            }
        }

        internal static async Task ExecuteAsync(string action, long routeTimestamp = 0)
        {
            if (action != "run" && action != DebugCurrentAction)
                throw new ArgumentException("Unknown Cinnabar command.", nameof(action));
            if (routeTimestamp == 0) routeTimestamp = Stopwatch.GetTimestamp();
            Func<double> elapsed = () => (Stopwatch.GetTimestamp() - routeTimestamp) * 1000.0 / Stopwatch.Frequency;
            if (!await busy.WaitAsync(0)) { CrucibleOutput.Write("Another Cinnabar command is running."); return; }
            JsonRpc rpc = null;
            CancellationTokenSource launchCancellation = null;
            CommandFeedback feedback = null;
            double? operationMilliseconds = null;
            string launchLease = null;
            bool launchStarted = false;
            try
            {
                CommandStatus.RefreshCommands();
                await CrucibleOutput.InitializeAsync();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                rpc = configurationState.Connection;
                if (rpc == null)
                {
                    CrucibleOutput.Write("Open a folder or solution containing cinnabar.yaml and wait for Crucible to initialize. Check the Crucible output pane if startup failed.");
                    CrucibleOutput.Activate();
                    return;
                }
                if (!configurationState.CaptureOperation(rpc, out var selection, out var generation)) return;
                feedback = new CommandFeedback(() => configurationState.MatchesOperation(rpc, generation) &&
                    configurationState.Matches(rpc, selection),
                    action, selection?.Values?.Value<string>("target"), selection?.Values?.Value<string>("profile"),
                    selection?.Values?.Value<string>("platform"));
                CommandStatus.Begin(feedback);
                CrucibleOutput.Write(feedback.Preparing);
                // Both launch commands save the current editor sources. The
                // daemon owns the current build and its publication receipt;
                // neither command invokes a separate build RPC.
                var arguments = Arguments;
                if (selection == null || !feedback.Current)
                {
                    CrucibleOutput.Write("Wait for the selected Crucible configuration to initialize.");
                    CommandStatus.Finish(feedback, feedback.Failed(null), failed: true);
                    return;
                }
                launchCancellation = new CancellationTokenSource();
                Volatile.Write(ref pendingLaunch, launchCancellation);
                if (!feedback.Current) return;
                if (!selection.Launch.RequiresLease || !selection.Launch.CurrentSource || !selection.Launch.Runnable)
                {
                    CrucibleOutput.Write("The selected target requires a current-source Crucible launch connection. Update Crucible and use Console to reconnect.");
                    CommandStatus.Finish(feedback, feedback.Failed(null), failed: true);
                    return;
                }
                SaveWorkspaceSources();
                launchCancellation.Token.ThrowIfCancellationRequested();
                if (!feedback.Current) return;
                var lookup = Stopwatch.StartNew();
                // One request asks the daemon to settle and authorize the
                // current selected saved source; a failed/busy/stale build
                // must never fall back to an earlier executable.
                JObject result;
                try
                {
                    result = await rpc.InvokeWithParameterObjectAsync<JObject>("cinnabar/launchArtifact", new JObject
                    {
                        ["target"] = selection.Values.Value<string>("target"),
                        ["profile"] = selection.Values.Value<string>("profile"),
                        ["platform"] = selection.Values.Value<string>("platform"),
                        ["currentSource"] = true
                    }, launchCancellation.Token);
                }
                finally { operationMilliseconds = lookup.Elapsed.TotalMilliseconds; lookup.Stop(); }
                launchLease = LaunchResponse.LeaseToken(result);
                launchCancellation.Token.ThrowIfCancellationRequested();
                if (!feedback.Current) return;
                CrucibleOutput.Write("Artifact resolution (" + (result?.Value<bool?>("awaitedBuild") == true ?
                    "waited for scheduled build" : "idle lookup") + "): " + lookup.Elapsed.TotalMilliseconds.ToString("F1") +
                    " ms; command to resolved path: " + elapsed().ToString("F1") + " ms.");
                if (!LaunchResponse.TryResolve(selection, result, out string executable, out string directory, out string message, requireCurrentSource: true))
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (!feedback.Current || launchCancellation.IsCancellationRequested) return;
                    CrucibleOutput.Write(message);
                    CrucibleOutput.WriteDiagnostics(LaunchMetadata.Text(result, "diagnostics"));
                    CommandStatus.Finish(feedback, feedback.Failed(operationMilliseconds), failed: true);
                    return;
                }
                if (!feedback.Current || launchCancellation.IsCancellationRequested) return;
                if (action == "run")
                {
                    // Reuse Crucible's existing console wrapper (keeps the window open on exit).
                    var launch = Stopwatch.StartNew();
                    var process = WorkspaceSession.StartConsole(LanguageClient.TrustedExecutable,
                        "--console-child \"" + executable + "\" " + arguments, directory,
                        onStarted: () => launchStarted = true);
                    if (launchLease == null) process.Dispose();
                    else
                    {
                        // The wrapper waits for the application (and keeps its
                        // window open on exit). Holding until wrapper exit is
                        // conservative and never races the initial child load.
                        _ = ReleaseWhenExitedAsync(rpc, launchLease, process);
                        launchLease = null;
                    }
                    CrucibleOutput.Write("Console process creation returned: " + launch.Elapsed.TotalMilliseconds.ToString("F1") +
                        " ms; command total: " + elapsed().ToString("F1") + " ms (not application startup).");
                    CommandStatus.Finish(feedback, feedback.LaunchRequested(operationMilliseconds.Value, elapsed(),
                        result.Value<bool>("awaitedBuild")));
                    return;
                }
                if (!NativeDebugSymbols.TryFind(executable, out var pdb))
                {
                    CrucibleOutput.Write("The selected executable has no usable source-debug PDB. Set debug: true in the selected cinnabar.yaml profile, then let Crucible publish the current target before debugging.");
                    CommandStatus.Finish(feedback, feedback.Failed(operationMilliseconds), failed: true);
                    return;
                }
                CrucibleOutput.Write("Debug symbols: " + pdb);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                launchCancellation.Token.ThrowIfCancellationRequested();
                if (!feedback.Current) return;
                var debugger = ServiceProvider.GlobalProvider.GetService(typeof(SVsShellDebugger)) as IVsDebugger4;
                if (debugger == null) throw new InvalidOperationException("The Visual Studio native debugger is unavailable.");
                var target = new VsDebugTargetInfo4
                {
                    dlo = (uint)DEBUG_LAUNCH_OPERATION.DLO_CreateProcess,
                    bstrExe = executable,
                    bstrArg = arguments,
                    bstrCurDir = directory,
                    guidLaunchDebugEngine = VSConstants.DebugEnginesGuids.NativeOnly
                };
                // The SDK projects LaunchDebugTargets4 as void; COM failures throw.
                var debuggerLaunch = Stopwatch.StartNew();
                var processInfo = new VsDebugTargetProcessInfo[1];
                try
                {
                    debugger.LaunchDebugTargets4(1, new[] { target }, processInfo);
                    launchStarted = true;
                }
                finally
                {
                    // A partially successful COM launch can supply a PID
                    // even when a later debugger operation fails.
                    if (processInfo[0].dwProcessId != 0) launchStarted = true;
                }
                if (launchLease != null && processInfo[0].dwProcessId != 0)
                {
                    try
                    {
                        var process = Process.GetProcessById((int)processInfo[0].dwProcessId);
                        _ = ReleaseWhenExitedAsync(rpc, launchLease, process);
                        launchLease = null;
                    }
                    catch (ArgumentException)
                    {
                        // A supplied debugger PID no longer exists: the process
                        // has already exited, including its initial image load.
                        await ReleaseLeaseAsync(rpc, launchLease);
                        launchLease = null;
                    }
                }
                else if (launchLease != null)
                    LanguageClient.Log("Native debugger did not return a process ID; preserving its Crucible lease.");
                CrucibleOutput.Write("Native debugger LaunchDebugTargets4 returned: " + debuggerLaunch.Elapsed.TotalMilliseconds.ToString("F1") +
                    " ms; F5/Debug command total: " + elapsed().ToString("F1") + " ms (not first application frame).");
                CommandStatus.Finish(feedback, feedback.LaunchRequested(operationMilliseconds.Value, elapsed(),
                    result.Value<bool>("awaitedBuild")));
            }
            catch (OperationCanceledException) when (launchCancellation?.IsCancellationRequested == true)
            {
                if (feedback != null) CommandStatus.Finish(feedback, feedback.Cancelled);
            }
            catch (Exception ex)
            {
                if (launchCancellation?.IsCancellationRequested == true || (rpc != null && rpc != configurationState.Connection) ||
                    (feedback != null && !feedback.Current)) return;
                CrucibleOutput.Write("Crucible command failed: " + ex.Message);
                // Daemon diagnostics belong to the current source, not a
                // failed launch. Leave the automatic diagnostic stream intact.
                if (feedback != null) CommandStatus.Finish(feedback, feedback.Failed(operationMilliseconds), failed: true);
                else
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (rpc == configurationState.Connection) CrucibleOutput.Activate();
                }
            }
            finally
            {
                // A received but unused authorization belongs to this RPC,
                // even if the configuration or active connection changed.
                if (launchLease != null && !launchStarted) await ReleaseLeaseAsync(rpc, launchLease);
                if (launchCancellation != null)
                {
                    Interlocked.CompareExchange(ref pendingLaunch, null, launchCancellation);
                    launchCancellation.Dispose();
                }
                ReleaseIdle();
            }
        }
    }
}
