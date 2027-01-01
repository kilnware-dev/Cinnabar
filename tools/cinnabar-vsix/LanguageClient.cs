using System;
using System.ComponentModel.Composition;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using StreamJsonRpc;
using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Workspace.VSIntegration.Contracts;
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

    // The workspace package registers exactly one client with the supported
    // VS broker. Do not also export an automatic MEF client: the command-only
    // RPC must yield to the broker-owned document connection, never a duplicate.
    public sealed class LanguageClient : ILanguageClient, ILanguageClientCustomMessage2, IDisposable
    {
        private static LanguageClient loadedClient;
        private static readonly SemaphoreSlim BrokerGate = new SemaphoreSlim(1, 1);
        private static Task registration;
        private sealed class ClientMetadata : ILanguageClientMetadata
        {
            public System.Collections.Generic.IEnumerable<string> ContentTypes => new[] { "Cinnabar" };
            public string ClientName => null;
        }
        private string activeManifest;
        private readonly object activationLock = new object();
        private CancellationTokenSource activation;
        private NamedPipeClientStream pipe;
        private JsonRpc rpc;
        private static JsonRpc editorRpc;
        internal static JsonRpc EditorRpc => Volatile.Read(ref editorRpc);
        // Use the same executable as the user's PATH, never a project-supplied path.
        internal static string TrustedExecutable
        {
            get
            {
                foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                {
                    var path = directory.Trim().Trim('"');
                    if (!Path.IsPathRooted(path)) continue;
                    var candidate = Path.Combine(path, "crucible.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                throw new FileNotFoundException("crucible.exe was not found on PATH. Restart Visual Studio after updating PATH.");
            }
        }
        // VS registers this object before starting its JsonRpc reader. Each
        // activation gets a distinct target; callbacks from a retired session
        // cannot adopt the next connection or overwrite its launch selection.
        private SemanticNotifications notifications = new SemanticNotifications();
        public object CustomMessageTarget => Volatile.Read(ref notifications);
        public object MiddleLayer => null;
        public Task AttachForCustomMessageAsync(JsonRpc connection)
        {
            var target = Volatile.Read(ref notifications);
            var stream = Volatile.Read(ref pipe);
            // VS has already called StartListening when it hands us its RPC.
            // Adding a target now throws by default and aborts initialization.
            target.Bind(connection);
            rpc = connection;
            connection.Disconnected += (_, args) =>
            {
                target.Retire();
                BuildCommands.Disconnect(connection);
                Log("Crucible editor transport disconnected: " + args.Reason + ": " + args.Description);
                if (Interlocked.CompareExchange(ref rpc, null, connection) != connection) return;
                Interlocked.CompareExchange(ref editorRpc, null, connection);
                if (ReferenceEquals(Volatile.Read(ref notifications), target)) SemanticNotifications.Reset();
                if (Interlocked.CompareExchange(ref pipe, null, stream) == stream && stream != null)
                    _ = WorkspaceSession.ReleaseEditorAsync(stream);
            };
            return Task.CompletedTask;
        }
        private static readonly object logLock = new object();

        // Optional diagnostic file; never write protocol or source text to stdout.
        internal static void Log(string message)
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
            Volatile.Write(ref loadedClient, this);
            Log("Cinnabar language client loaded.");
            if (StartAsync != null) await StartAsync.InvokeAsync(this, EventArgs.Empty);
        }

        public Task OnServerInitializedAsync()
        {
            Volatile.Write(ref editorRpc, rpc);
            BuildCommands.Connect(rpc);
            Log("Crucible editor connection initialized.");
            _ = BuildCommands.RefreshSafelyAsync();
            return Task.CompletedTask;
        }

        public Task OnServerInitializeFailedAsync(Exception exception)
        {
            Log("LSP initialization failed: " + exception?.Message + ". Use Console to reconnect.");
            Dispose();
            return Task.CompletedTask;
        }

        public Task<InitializationFailureContext> OnServerInitializeFailedAsync(
            ILanguageClientInitializationInfo initializationState)
        {
            var exception = initializationState?.InitializationException;
            Log("LSP initialization failed: " + exception?.Message + ". Use Console to reconnect.");
            Dispose();
            return Task.FromResult(new InitializationFailureContext
            {
                FailureMessage = "Could not connect to the Crucible workspace. Check the Crucible console and output pane. " +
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

        internal static async Task<string> WorkspaceManifestAsync(CancellationToken cancellationToken,
            string folder = null, bool includeActiveDocument = false)
        {
            var configured = Environment.GetEnvironmentVariable("CINNABAR_WORKSPACE");
            if (!string.IsNullOrWhiteSpace(configured))
                return File.Exists(configured) ? Path.GetFullPath(configured) : FindManifest(configured);
            if (!string.IsNullOrWhiteSpace(folder)) return FindManifest(folder);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            // Open Folder has an active workspace even without a loaded solution
            // or any open editor documents.
            try
            {
                var components = ServiceProvider.GlobalProvider.GetService(typeof(SComponentModel)) as IComponentModel;
                var folderWorkspace = components?.GetService<IVsFolderWorkspaceService>()?.CurrentWorkspace;
                var fromFolder = FindManifest(folderWorkspace?.Location);
                if (fromFolder != null) return fromFolder;
            }
            catch (Exception ex) { Log("Open Folder workspace lookup: " + ex.Message); }
            var solutionService = ServiceProvider.GlobalProvider.GetService(typeof(SVsSolution)) as IVsSolution;
            if (solutionService != null && solutionService.GetSolutionInfo(out var directory, out _, out _) >= 0)
            {
                var manifest = FindManifest(directory);
                if (manifest != null) return manifest;
            }
            var dte = ServiceProvider.GlobalProvider.GetService(typeof(DTE)) as DTE;
            var solution = dte?.Solution?.FullName;
            var fromSolution = FindManifest(string.IsNullOrEmpty(solution) ? null :
                Directory.Exists(solution) ? solution : Path.GetDirectoryName(solution));
            if (fromSolution != null || !includeActiveDocument) return fromSolution;
            var active = dte?.ActiveDocument?.FullName;
            return FindManifest(string.IsNullOrEmpty(active) ? null : Path.GetDirectoryName(active));
        }

        public async Task<Connection> ActivateAsync(CancellationToken cancellationToken)
        {
            CancellationTokenSource startup;
            lock (activationLock)
            {
                activation?.Cancel();
                startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                activation = startup;
            }
            try { return await ActivateCoreAsync(startup.Token); }
            finally
            {
                lock (activationLock)
                {
                    if (ReferenceEquals(activation, startup)) activation = null;
                    startup.Dispose();
                }
            }
        }

        private async Task<Connection> ActivateCoreAsync(CancellationToken cancellationToken)
        {
            await CrucibleOutput.InitializeAsync();
            cancellationToken.ThrowIfCancellationRequested();
            var manifest = await WorkspaceManifestAsync(cancellationToken) ?? WorkspaceSession.CurrentManifest ??
                await WorkspaceManifestAsync(cancellationToken, includeActiveDocument: true);
            if (manifest == null) return null;
            activeManifest = manifest;
            Log("Workspace manifest: " + manifest);
            Log("Connecting Visual Studio editor to Crucible.");
            NamedPipeClientStream connection;
            try { connection = await WorkspaceSession.ConnectEditorAsync(manifest, cancellationToken); }
            catch (Exception ex) { Log("Crucible editor connection failed: " + ex.Message); throw; }
            Log("Crucible editor transport connected; waiting for LSP initialization.");
            if (cancellationToken.IsCancellationRequested)
            {
                await WorkspaceSession.ReleaseEditorAsync(connection);
                cancellationToken.ThrowIfCancellationRequested();
            }
            var previous = Interlocked.Exchange(ref notifications, new SemanticNotifications());
            previous.Retire();
            activeManifest = manifest;
            pipe = connection;
            return new Connection(connection, connection);
        }

        // A single, awaited broker registration makes document LSP startup
        // deterministic in folder/solution workspaces, including a document
        // already open when the package was activated. The broker owns all
        // document synchronization and calls OnLoadedAsync/ActivateAsync.
        internal static async Task<bool> EnsureRegisteredAsync(CancellationToken token)
        {
            await BrokerGate.WaitAsync(token);
            try
            {
                if (registration != null)
                {
                    try { await registration; }
                    catch (Exception ex) when (Volatile.Read(ref loadedClient) != null)
                    { Log("Recovering the registered Cinnabar language client: " + ex.Message); }
                    return false;
                }
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
                var components = ServiceProvider.GlobalProvider.GetService(typeof(SComponentModel)) as IComponentModel;
                var broker = components?.GetService<ILanguageClientBroker>();
                if (broker == null) throw new InvalidOperationException("Visual Studio's language client broker is unavailable.");
                registration = broker.LoadAsync(new ClientMetadata(), new LanguageClient());
                await registration;
                return true;
            }
            finally { BrokerGate.Release(); }
        }

        private static async Task StopEditorAsync(LanguageClient client)
        {
            if (client == null) return;
            lock (client.activationLock) client.activation?.Cancel();
            var oldRpc = client.rpc;
            var oldPipe = client.pipe;
            client.Dispose();
            oldRpc?.Dispose();
            oldPipe?.Dispose();
            if (oldPipe != null) await WorkspaceSession.ReleaseEditorAsync(oldPipe);
            try
            {
                if (client.StopAsync != null) await client.StopAsync.InvokeAsync(client, EventArgs.Empty);
            }
            catch (Exception ex) { Log("Stopping the previous LSP connection: " + ex.Message); }
        }

        private static bool EditorMatches(LanguageClient client, string manifest) =>
            client != null && EditorRpc != null && string.Equals(client.activeManifest, manifest, StringComparison.OrdinalIgnoreCase);

        private static async Task<bool> RefreshEditorAsync(CancellationToken token)
        {
            var connection = EditorRpc;
            if (connection == null) return false;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    var configuration = await connection.InvokeWithParameterObjectAsync<Newtonsoft.Json.Linq.JObject>(
                        "cinnabar/configurations", new { }, timeout.Token);
                    if (!ReferenceEquals(EditorRpc, connection)) return false;
                    BuildCommands.SetConfigurations(connection, configuration);
                    return true;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                { Log("Crucible editor connection needs recovery: " + ex.Message); return false; }
            }
        }

        internal static async Task EnsureWorkspaceEditorAsync(string manifest, CancellationToken token, bool focusConsole)
        {
            if (manifest == null) return;
            var client = Volatile.Read(ref loadedClient);
            var healthy = WorkspaceSession.IsHealthy(manifest);
            if (focusConsole && !healthy)
            {
                await StopEditorAsync(client);
                token.ThrowIfCancellationRequested();
                await WorkspaceSession.RestartAsync(manifest, token);
            }
            else await WorkspaceSession.SelectAsync(manifest, token);

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            CinnabarEditorActivation.EnsureActiveDocumentType();
            if (focusConsole) WorkspaceSession.FocusConsole();
            if (await EnsureRegisteredAsync(token)) return; // broker starts its one client

            client = Volatile.Read(ref loadedClient);
            if (EditorMatches(client, manifest) && (!focusConsole || await RefreshEditorAsync(token)))
            {
                if (focusConsole) Log("Crucible console and editor connection are ready.");
                return;
            }
            if (client == null || client.StartAsync == null)
                throw new InvalidOperationException("Visual Studio has not established the Cinnabar editor lifecycle.");
            // An automatic duplicate workspace-open event must not cancel the
            // already-starting broker connection for this same workspace.
            if (!focusConsole && string.Equals(client.activeManifest, manifest, StringComparison.OrdinalIgnoreCase))
            {
                lock (client.activationLock)
                    if (client.activation != null || client.pipe != null || client.rpc != null) return;
            }
            // A healthy daemon already has its workspace and builds. Recover
            // only the editor transport through the VS-owned lifecycle, so
            // open buffers are synchronized again without restarting Crucible.
            await StopEditorAsync(client);
            token.ThrowIfCancellationRequested();
            await client.StartAsync.InvokeAsync(client, EventArgs.Empty);
            Log("Reconnecting Cinnabar editor to the selected Crucible console.");
        }

        public void Dispose()
        {
            Volatile.Read(ref notifications).Retire();
            var connection = Interlocked.Exchange(ref rpc, null);
            if (connection != null)
            {
                Interlocked.CompareExchange(ref editorRpc, null, connection);
                BuildCommands.Disconnect(connection);
            }
            SemanticNotifications.Reset();
            var stream = Interlocked.Exchange(ref pipe, null);
            if (stream != null) _ = WorkspaceSession.ReleaseEditorAsync(stream);
        }
    }
}
