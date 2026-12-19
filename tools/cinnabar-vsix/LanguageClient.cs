using System;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using StreamJsonRpc;
using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using DTE = EnvDTE.DTE;

namespace Cinnabar.Tools
{
    internal static class ContentTypes
    {
        [Export(typeof(ContentTypeDefinition))]
        [Name("Cinnabar")]
        [BaseDefinition(CodeRemoteContentDefinition.CodeRemoteContentTypeName)]
        internal static ContentTypeDefinition Cinnabar;

        [Export(typeof(FileExtensionToContentTypeDefinition))]
        [ContentType("Cinnabar")]
        [FileExtension(".cb")]
        internal static FileExtensionToContentTypeDefinition Extension;

        [Export(typeof(FileExtensionToContentTypeDefinition))]
        [ContentType("Cinnabar")]
        [FileExtension(".cbi")]
        internal static FileExtensionToContentTypeDefinition IncludeExtension;
    }

    [Export(typeof(ILanguageClient))]
    [ContentType("Cinnabar")]
    public sealed class LanguageClient : ILanguageClient, ILanguageClientCustomMessage2, IDisposable
    {
        private Process process;
        private JsonRpc rpc;
        private FileSystemWatcher manifestWatcher;
        private CancellationTokenSource watchDelay;
        private string manifestPath;
        // A user-configured executable or installed Crucible is trusted, never
        // an arbitrary executable specified by an opened project's YAML.
        internal static string TrustedExecutable
        {
            get
            {
                var configured = Environment.GetEnvironmentVariable("CINNABAR_CRUCIBLE");
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    if (!Path.IsPathRooted(configured) || !File.Exists(configured))
                        throw new InvalidOperationException("CINNABAR_CRUCIBLE must be an absolute path to the installed compiler.");
                    return configured;
                }
                var kilnware = Environment.GetEnvironmentVariable("KILNWARE_ROOT");
                if (!string.IsNullOrEmpty(kilnware) && Path.IsPathRooted(kilnware))
                {
                    var path = Path.Combine(kilnware, "bin", "crucible.exe");
                    if (File.Exists(path)) return path;
                }
                foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                {
                    var path = directory.Trim().Trim('"');
                    if (!Path.IsPathRooted(path)) continue;
                    var candidate = Path.Combine(path, "crucible.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                throw new FileNotFoundException("Install Crucible on PATH, or set CINNABAR_CRUCIBLE to its full path.");
            }
        }
        public object CustomMessageTarget { get; } = new SemanticNotifications();
        public object MiddleLayer => null;
        public Task AttachForCustomMessageAsync(JsonRpc connection)
        {
            rpc = connection;
            return Task.CompletedTask;
        }
        private readonly object processLock = new object();
        private static readonly object logLock = new object();

        // Optional diagnostic file; never write protocol or source text to stdout.
        private static void Log(string message)
        {
            Trace.WriteLine(message, "Cinnabar");
            CrucibleOutput.Write(message);
            var logPath = Environment.GetEnvironmentVariable("CINNABAR_LSP_LOG");
            if (string.IsNullOrWhiteSpace(logPath)) return;
            try
            {
                lock (logLock)
                    File.AppendAllText(logPath, DateTimeOffset.Now.ToString("O") + " " + message + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                Trace.WriteLine(ex, "Cinnabar");
            }
        }
        public string Name => "Cinnabar Language Services";
        public System.Collections.Generic.IEnumerable<string> ConfigurationSections => null;
        public object InitializationOptions => new { cinnabarVisualStudio = true };
        public bool ShowNotificationOnInitializeFailed => true;
        public System.Collections.Generic.IEnumerable<string> FilesToWatch => new[] { "**/cinnabar.yaml", "**/*.cb", "**/*.cbi" };
        public event AsyncEventHandler<EventArgs> StartAsync;
        public event AsyncEventHandler<EventArgs> StopAsync;

        public async Task OnLoadedAsync()
        {
            await CrucibleOutput.InitializeAsync();
            Log("Cinnabar language client loaded.");
            // MEF and the command package are separate VSIX assets. Loading
            // the language client must also activate the registered package,
            // including in Open Folder where solution UI contexts may not fire.
            try
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                var shell = ServiceProvider.GlobalProvider.GetService(typeof(SVsShell)) as IVsShell;
                if (shell == null) throw new InvalidOperationException("Visual Studio shell is unavailable.");
                var packageId = typeof(CinnabarPackage).GUID;
                Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(shell.LoadPackage(ref packageId, out IVsPackage package));
                if (package == null) throw new InvalidOperationException("Cinnabar command package was not loaded.");
                Log("Cinnabar command package loaded.");
            }
            catch (Exception ex) { Log("Cinnabar toolbar initialization failed: " + ex.Message); }
            if (StartAsync != null) await StartAsync.InvokeAsync(this, EventArgs.Empty);
        }

        public async Task OnServerInitializedAsync()
        {
            BuildCommands.Connect(rpc);
            Log("Crucible LSP initialized.");
            lock (processLock)
            {
                if (manifestPath != null && process != null)
                {
                    manifestWatcher = new FileSystemWatcher(Path.GetDirectoryName(manifestPath), Path.GetFileName(manifestPath));
                    manifestWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                    manifestWatcher.Changed += (_, __) => ManifestChanged();
                    manifestWatcher.Created += (_, __) => ManifestChanged();
                    manifestWatcher.Deleted += (_, __) => ManifestChanged();
                    manifestWatcher.Renamed += (_, __) => ManifestChanged();
                    manifestWatcher.EnableRaisingEvents = true;
                }
            }
            try { await BuildCommands.RefreshAsync(); }
            catch (Exception ex) { Log("Configuration read failed: " + ex.Message); }
        }

        private void ManifestChanged()
        {
            CancellationTokenSource delay;
            JsonRpc connection;
            string path;
            lock (processLock)
            {
                if (manifestWatcher == null || rpc == null) return;
                watchDelay?.Cancel();
                watchDelay = delay = new CancellationTokenSource();
                connection = rpc; path = manifestPath;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(100, delay.Token);
                    await connection.NotifyWithParameterObjectAsync("workspace/didChangeWatchedFiles",
                        new { changes = new[] { new { uri = new Uri(path).AbsoluteUri, type = 2 } } });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { Log("Manifest reload notification failed: " + ex.Message); }
                finally
                {
                    lock (processLock) { if (watchDelay == delay) watchDelay = null; }
                    delay.Dispose();
                }
            });
        }
        public Task OnServerInitializeFailedAsync(Exception exception)
        {
            Log("LSP initialization failed: " + exception);
            Dispose();
            return Task.CompletedTask;
        }

        public Task<InitializationFailureContext> OnServerInitializeFailedAsync(
            ILanguageClientInitializationInfo initializationState)
        {
            var exception = initializationState?.InitializationException;
            Log("LSP initialization failed: " + exception);
            Dispose();
            return Task.FromResult(new InitializationFailureContext
            {
                FailureMessage = "Could not initialize Crucible language services. " +
                    "Ensure crucible.exe is on PATH and check CINNABAR_WORKSPACE. " +
                    (exception?.Message ?? string.Empty)
            });
        }

        // Visual Studio's process working directory is normally the IDE's install
        // directory, not the opened project. Prefer an explicit override, then
        // the solution/active document and search upward for the actual manifest.
        private static string FindManifest(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return null;
            var current = new DirectoryInfo(directory);
            while (current != null)
            {
                var candidate = Path.Combine(current.FullName, "cinnabar.yaml");
                if (File.Exists(candidate)) return candidate;
                current = current.Parent;
            }
            return null;
        }

        private static async Task<string> WorkspaceManifestAsync(CancellationToken cancellationToken)
        {
            var configured = Environment.GetEnvironmentVariable("CINNABAR_WORKSPACE");
            if (!string.IsNullOrWhiteSpace(configured))
                return File.Exists(configured) ? Path.GetFullPath(configured) : FindManifest(configured);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var dte = ServiceProvider.GlobalProvider.GetService(typeof(DTE)) as DTE;
            var active = dte?.ActiveDocument?.FullName;
            var solution = dte?.Solution?.FullName;
            return FindManifest(string.IsNullOrEmpty(active) ? null : Path.GetDirectoryName(active))
                ?? FindManifest(string.IsNullOrEmpty(solution) ? null :
                    Directory.Exists(solution) ? solution : Path.GetDirectoryName(solution))
                ?? FindManifest(Environment.CurrentDirectory);
        }

        public async Task<Connection> ActivateAsync(CancellationToken cancellationToken)
        {
            await CrucibleOutput.InitializeAsync();
            cancellationToken.ThrowIfCancellationRequested();
            var executable = TrustedExecutable;
            var manifest = await WorkspaceManifestAsync(cancellationToken);
            Log("Workspace manifest: " + (manifest ?? "(not found)"));
            var arguments = Environment.GetEnvironmentVariable("CINNABAR_LSP_ARGUMENTS");
            if (arguments == null)
            {
                if (manifest == null)
                    throw new InvalidOperationException("No cinnabar.yaml found. Open a Cinnabar solution or set CINNABAR_WORKSPACE.");
                arguments = "--lsp \"" + manifest + "\"";
            }
            var root = manifest == null ? Environment.CurrentDirectory : Path.GetDirectoryName(manifest);
            cancellationToken.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(executable, arguments)
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            lock (processLock)
            {
                StopProcess();
                manifestPath = manifest;
                var child = new Process { StartInfo = start };
                try
                {
                    child.ErrorDataReceived += (_, e) => { if (e.Data != null) Log("Crucible stderr: " + e.Data); };
                    if (!child.Start()) throw new InvalidOperationException("Could not start language server.");
                    Log("Started crucible.exe, PID " + child.Id);
                    child.BeginErrorReadLine();
                    cancellationToken.ThrowIfCancellationRequested();
                    process = child;
                    child.EnableRaisingEvents = true;
                    child.Exited += (_, __) =>
                    {
                        lock (processLock)
                        {
                            if (process != child) return;
                            Log("Crucible language server exited.");
                            if (rpc != null) BuildCommands.Disconnect(rpc);
                        }
                    };
                    // The VS LSP client owns didOpen/didChange and semantic-token
                    // requests; the extension must not send a second document stream.
                    return new Connection(child.StandardOutput.BaseStream, child.StandardInput.BaseStream);
                }
                catch (Exception ex)
                {
                    Log("Crucible startup failed: " + ex);
                    try { if (!child.HasExited) child.Kill(); } catch (InvalidOperationException) { }
                    child.Dispose();
                    throw;
                }
            }
        }

        private void StopProcess()
        {
            manifestWatcher?.Dispose();
            manifestWatcher = null;
            watchDelay?.Cancel();
            watchDelay = null;
            manifestPath = null;
            if (rpc != null) { BuildCommands.Disconnect(rpc); rpc = null; SemanticNotifications.Reset(); }
            if (process == null) return;
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); process = null; }
        }

        public void Dispose()
        {
            lock (processLock) StopProcess();
        }
    }
}
