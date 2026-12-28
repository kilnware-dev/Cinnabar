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
    [ProvideMenuResource("Menus.ctmenu", 3)]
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
            AddCommand(service, 0x0100, "build");
            AddCommand(service, 0x0101, "run");
            AddCommand(service, 0x0102, "debug");
            await RegisterDebugShortcutAsync(cancellationToken);
            service.AddCommand(new OleMenuCommand((_, __) => QueueWorkspaceUpdate(null, false),
                new CommandID(CommandSet, 0x0103)));
            service.AddCommand(new OleMenuCommand((_, __) => QueueWorkspaceUpdate(null, false, reconnect: true),
                new CommandID(CommandSet, 0x0104)));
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
            CrucibleOutput.Write("Cinnabar build commands registered.");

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
                () => _ = JoinableTaskFactory.RunAsync(() => BuildCommands.ExecuteAsync("debug")));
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

        private void QueueWorkspaceUpdate(string folder, bool closing, bool reconnect = false)
        {
            var next = CancellationTokenSource.CreateLinkedTokenSource(DisposalToken);
            lock (workspaceRequests)
            {
                workspaceCancellation?.Cancel();
                workspaceCancellation = next;
            }
            _ = JoinableTaskFactory.RunAsync(async () =>
            {
                try { await UpdateWorkspaceAsync(folder, closing, reconnect, next.Token); }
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

        private async Task UpdateWorkspaceAsync(string folder, bool closing, bool reconnect, CancellationToken cancellationToken)
        {
            try
            {
                await workspaceGate.WaitAsync(cancellationToken);
                try
                {
                    await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                    var manifest = closing ? null : await LanguageClient.WorkspaceManifestAsync(cancellationToken, folder);
                    if (reconnect)
                    {
                        manifest = manifest ?? WorkspaceSession.CurrentManifest ??
                            await LanguageClient.WorkspaceManifestAsync(cancellationToken, includeActiveDocument: true);
                        if (manifest == null) { LanguageClient.Log("No Cinnabar workspace to reconnect."); return; }
                        await LanguageClient.ReconnectAsync(manifest, cancellationToken);
                    }
                    else await WorkspaceSession.SelectAsync(manifest, cancellationToken);
                }
                finally { workspaceGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { CrucibleOutput.Write((reconnect ? "Crucible reconnect failed: " : "Cinnabar workspace startup failed: ") + ex.Message); }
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
        private static JsonRpc server;
        private static readonly SemaphoreSlim busy = new SemaphoreSlim(1, 1);
        private static JObject configurations;
        private static int automaticDiagnostics;
        internal static void MarkAutomaticDiagnostics() => Volatile.Write(ref automaticDiagnostics, 1);
        private static bool HasAutomaticDiagnostics => Volatile.Read(ref automaticDiagnostics) != 0;
        internal static string Arguments { get; set; } = "";
        internal static bool IsReady => Volatile.Read(ref server) != null && busy.CurrentCount != 0;
        internal static Task WaitForIdleAsync(CancellationToken token) => busy.WaitAsync(token);
        internal static void ReleaseIdle() => busy.Release();
        internal static void Connect(JsonRpc rpc) => Volatile.Write(ref server, rpc);
        internal static void Disconnect(JsonRpc rpc)
        {
            if (Interlocked.CompareExchange(ref server, null, rpc) == rpc)
            {
                Volatile.Write(ref configurations, null);
                Volatile.Write(ref automaticDiagnostics, 0);
                _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (Volatile.Read(ref server) == null && !HasAutomaticDiagnostics)
                        await CrucibleOutput.ClearBuildErrorsAsync();
                });
            }
        }
        internal static void SetConfigurations(JObject values)
        {
            Volatile.Write(ref configurations, values);
            var error = values.Value<string>("error");
            if (!string.IsNullOrEmpty(error)) CrucibleOutput.Write("Manifest configuration: " + error);
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var shell = ServiceProvider.GlobalProvider.GetService(typeof(SVsUIShell)) as IVsUIShell;
                shell?.UpdateCommandUI(0);
            });
        }
        internal static string Selection(string field) => Volatile.Read(ref configurations)?.Value<string>(field) ?? "";
        internal static string[] Choices(string field) =>
            Volatile.Read(ref configurations)?[field + "s"]?.Values<string>().ToArray() ?? Array.Empty<string>();
        internal static async Task RefreshSafelyAsync()
        {
            try { await RefreshAsync(); }
            catch (Exception ex) { LanguageClient.Log("Configuration read failed: " + ex.Message); }
        }

        internal static async Task RefreshAsync()
        {
            var rpc = Volatile.Read(ref server);
            if (rpc == null) return;
            var values = await rpc.InvokeWithParameterObjectAsync<JObject>("cinnabar/configurations", new { });
            if (rpc == Volatile.Read(ref server)) SetConfigurations(values);
        }
        internal static async Task ConfigureAsync(string field, string value)
        {
            await busy.WaitAsync();
            try
            {
                var rpc = Volatile.Read(ref server);
                if (rpc == null || !Choices(field).Contains(value)) return;
                var values = await rpc.InvokeWithParameterObjectAsync<JObject>("cinnabar/configure", new JObject { [field] = value });
                if (rpc == Volatile.Read(ref server)) SetConfigurations(values);
            }
            catch (Exception ex) { CrucibleOutput.Write("Configuration failed: " + ex.Message); }
            finally { busy.Release(); }
        }

        internal static async Task ExecuteAsync(string action)
        {
            if (!await busy.WaitAsync(0)) { CrucibleOutput.Write("Another Cinnabar command is running."); return; }
            JsonRpc rpc = null;
            try
            {
                await CrucibleOutput.InitializeAsync();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (action == "build") CrucibleOutput.Activate();
                rpc = Volatile.Read(ref server);
                if (rpc == null)
                {
                    CrucibleOutput.Write("Open a folder or solution containing cinnabar.yaml and wait for Crucible to initialize. Check the Crucible output pane if startup failed.");
                    return;
                }
                if (action == "build")
                {
                    CrucibleOutput.Write("Building the active Crucible target...");
                    var preparation = Stopwatch.StartNew();
                    var build = await rpc.InvokeWithParameterObjectAsync<JObject>("cinnabar/build", new { });
                    preparation.Stop();
                    if (rpc != Volatile.Read(ref server)) return;
                    CrucibleOutput.Write(build.Value<string>("message"));
                    CrucibleOutput.Write("Target preparation: " + preparation.ElapsedMilliseconds + " ms.");
                    CrucibleOutput.WriteDiagnostics(build.Value<string>("diagnostics"));
                    if (!HasAutomaticDiagnostics)
                        await CrucibleOutput.ReplaceBuildErrorsAsync(build.Value<string>("diagnostics"),
                            build.Value<bool>("success") ? null : build.Value<string>("message") ?? "Build failed.");
                    if (build.Value<bool>("success"))
                        CrucibleOutput.Write("Build succeeded: " + build.Value<string>("executable"));
                    return;
                }

                // Save/Build publishes artifacts. Run and F5 deliberately
                // launch the existing product, without a build or diagnostic
                // reset, even when the editor contains newer unsaved text.
                var arguments = Arguments;
                var lookup = Stopwatch.StartNew();
                var result = await rpc.InvokeWithParameterObjectAsync<JObject>("cinnabar/launchArtifact", new { });
                lookup.Stop();
                if (rpc != Volatile.Read(ref server)) return;
                CrucibleOutput.Write(result.Value<string>("message"));
                CrucibleOutput.Write("Artifact lookup: " + lookup.ElapsedMilliseconds + " ms.");
                if (!result.Value<bool>("success"))
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    CrucibleOutput.Activate();
                    CrucibleOutput.Write("Save or build the selected executable target first.");
                    return;
                }
                var executable = result.Value<string>("executable");
                if (result.Value<bool?>("runnable") != true || string.IsNullOrEmpty(executable) || !File.Exists(executable))
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    CrucibleOutput.Activate();
                    CrucibleOutput.Write("The built executable is unavailable. Save or build the selected target first.");
                    return;
                }
                var directory = result.Value<string>("workingDirectory");
                if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) directory = Path.GetDirectoryName(executable);
                if (rpc != Volatile.Read(ref server)) return;
                if (action == "run")
                {
                    // Reuse Crucible's existing console wrapper (keeps the window open on exit).
                    WorkspaceSession.StartConsole(LanguageClient.TrustedExecutable,
                        "--console-child \"" + executable + "\" " + arguments, directory)?.Dispose();
                    return;
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (rpc != Volatile.Read(ref server)) return;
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
                debugger.LaunchDebugTargets4(1, new[] { target }, new VsDebugTargetProcessInfo[1]);
            }
            catch (Exception ex)
            {
                if (rpc != null && rpc != Volatile.Read(ref server)) return;
                CrucibleOutput.Write("Crucible command failed: " + ex.Message);
                // Launch failures must not erase diagnostics from the last save.
                if (action == "build" && !HasAutomaticDiagnostics)
                    await CrucibleOutput.ReplaceBuildErrorsAsync(null, ex.Message);
                else
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    CrucibleOutput.Activate();
                }
            }
            finally { busy.Release(); }
        }
    }
}
