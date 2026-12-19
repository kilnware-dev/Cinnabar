using System;
using System.ComponentModel.Design;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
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
    [ProvideMenuResource("Menus.ctmenu", 2)]
    [Guid("1B57D0D0-9BCC-4D14-911B-142A9E12E83B")]
    public sealed class CinnabarPackage : AsyncPackage
    {
        private static readonly Guid CommandSet = new Guid("5AB6D97B-B983-40BB-B239-CA0C921C3D98");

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
            CrucibleOutput.Write("Cinnabar build commands registered.");
        }

        private void AddCommand(OleMenuCommandService service, int id, string action)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var command = new OleMenuCommand((_, __) =>
            {
                _ = JoinableTaskFactory.RunAsync(() => BuildCommands.ExecuteAsync(action));
            }, new CommandID(CommandSet, id));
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
        internal static string Arguments { get; set; } = "";
        internal static void Connect(JsonRpc rpc) => Volatile.Write(ref server, rpc);
        internal static void Disconnect(JsonRpc rpc)
        {
            if (Interlocked.CompareExchange(ref server, null, rpc) == rpc)
                Volatile.Write(ref configurations, null);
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
            try
            {
                await CrucibleOutput.InitializeAsync();
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                CrucibleOutput.Activate();
                var rpc = Volatile.Read(ref server);
                if (rpc == null)
                {
                    CrucibleOutput.Write("Open a Cinnabar file in a project and wait for Crucible to initialize.");
                    return;
                }
                CrucibleOutput.Write("Building the active Crucible target...");
                // Keep VS responsive while the existing compiler daemon builds.
                var arguments = Arguments;
                var result = await rpc.InvokeWithParameterObjectAsync<JObject>("cinnabar/build", new { });
                CrucibleOutput.Write(result.Value<string>("message"));
                CrucibleOutput.WriteDiagnostics(result.Value<string>("diagnostics"));
                if (result.Value<bool>("success") != true)
                {
                    CrucibleOutput.Write("Build failed; no executable launched.");
                    return;
                }
                var executable = result.Value<string>("executable");
                CrucibleOutput.Write("Build succeeded: " + executable);
                if (action == "build") return;
                if (result.Value<bool?>("runnable") != true || string.IsNullOrEmpty(executable) || !File.Exists(executable))
                {
                    CrucibleOutput.Write("The selected target is not a runnable executable.");
                    return;
                }
                var directory = result.Value<string>("workingDirectory");
                if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) directory = Path.GetDirectoryName(executable);
                if (action == "run")
                {
                    // Reuse Crucible's existing console wrapper (keeps the window open on exit).
                    Process.Start(new ProcessStartInfo(LanguageClient.TrustedExecutable, "--console-child \"" + executable + "\" " + arguments)
                    {
                        WorkingDirectory = directory,
                        UseShellExecute = false,
                        CreateNoWindow = false
                    })?.Dispose();
                    return;
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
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
                debugger.LaunchDebugTargets4(1, new[] { target }, new VsDebugTargetProcessInfo[1]);
            }
            catch (Exception ex) { CrucibleOutput.Write("Crucible command failed: " + ex.Message); }
            finally { busy.Release(); }
        }
    }
}
