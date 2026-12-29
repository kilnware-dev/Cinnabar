using System.IO.Pipes;
using Newtonsoft.Json.Linq;
using StreamJsonRpc;
using Cinnabar.Tools;
using System.Threading;

// Model the SDK's real order: register CustomMessageTarget, StartListening,
// then AttachForCustomMessageAsync. The target uses the same immutable binding
// and production ConfigurationState as the extension, but no VS UI services.
sealed class Receiver
{
    readonly ConfigurationState<JsonRpc> state;
    JsonRpc connection;
    int retired;
    internal Receiver(ConfigurationState<JsonRpc> state) => this.state = state;
    internal void Bind(JsonRpc source)
    {
        var previous = Interlocked.CompareExchange(ref connection, source, null);
        if (previous != null && !ReferenceEquals(previous, source)) throw new InvalidOperationException();
    }
    internal void Retire() => Interlocked.Exchange(ref retired, 1);
    [JsonRpcMethod("cinnabar/configurationsChanged", UseSingleObjectParameterDeserialization = true)]
    public bool ReceiveConfigurations(JObject values) => Volatile.Read(ref retired) == 0 && state.Update(Volatile.Read(ref connection), values);
}

static class Program
{
    static async Task Main()
    {
        var state = new ConfigurationState<JsonRpc>();
        var first = new Receiver(state);
        var name = "Cinnabar.RpcProof." + Guid.NewGuid().ToString("N");
        using var serverPipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var clientPipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var connect = serverPipe.WaitForConnectionAsync(); await clientPipe.ConnectAsync(3000); await connect;
        using var server = new JsonRpc(serverPipe, serverPipe, first);
        using var client = new JsonRpc(clientPipe);
        server.StartListening(); client.StartListening();
        bool lateRejected = false;
        try { server.AddLocalRpcTarget(new Receiver(state)); }
        catch (InvalidOperationException) { lateRejected = true; }
        if (!lateRejected) throw new Exception("Late VS-owned RPC mutation was unexpectedly accepted");
        Console.WriteLine("PASS real StreamJsonRpc rejects adding an RPC target after StartListening (old B2 failure)");
        first.Bind(server); state.Connect(server);
        var snapshot = new JObject { ["target"]="triangle", ["profile"]="debug", ["platform"]="host", ["configurationRevision"]=2 };
        if (!await client.InvokeWithParameterObjectAsync<bool>("cinnabar/configurationsChanged", snapshot)) throw new Exception("No notification handler");
        if (state.Current.Revision != 2) throw new Exception("Missing config metadata");
        snapshot["configurationRevision"] = 1;
        if (await client.InvokeWithParameterObjectAsync<bool>("cinnabar/configurationsChanged", snapshot)) throw new Exception("Stale revision accepted");
        snapshot["configurationRevision"] = 3;
        first.Retire();
        if (await client.InvokeWithParameterObjectAsync<bool>("cinnabar/configurationsChanged", snapshot)) throw new Exception("Retired target accepted");
        Console.WriteLine("PASS pre-registered target bound after StartListening handles exact configuration notifications, rejects stale revision and retired target");
        CheckLaunchResponses();
    }

    static void CheckLaunchResponses()
    {
        var root = Path.Combine(Path.GetTempPath(), "CinnabarLaunchProof-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var executable = Path.Combine(root, "triangle.exe");
        var state = new ConfigurationState<object>();
        var connection = new object();
        state.Connect(connection);
        var config = new JObject { ["target"]="triangle", ["profile"]="debug", ["platform"]="host", ["configurationRevision"]=1,
            ["launchRunnable"]=true, ["launchArtifact"]=executable, ["launchWorkingDirectory"]=root };
        if (!state.Update(connection, config)) throw new Exception("configuration rejected");
        var selection = state.Current;
        try
        {
            var result = new JObject { ["target"]="triangle", ["profile"]="debug", ["platform"]="host",
                ["success"]=true, ["runnable"]=true, ["awaitedBuild"]=true, ["buildRevision"]="77",
                ["executable"]=executable, ["workingDirectory"]=root };
            // No artifact before the active build publishes; selecting it must
            // not fail early just because the cached destination does not exist.
            if (LaunchResponse.TryResolve(selection, result, out _, out _, out _)) throw new Exception("missing artifact accepted");
            File.WriteAllBytes(executable, new byte[] { 1 });
            if (!LaunchResponse.TryResolve(selection, result, out var path, out var cwd, out _) || path != executable || cwd != root)
                throw new Exception("newly published artifact rejected");
            result["success"] = false;
            if (LaunchResponse.TryResolve(selection, result, out _, out _, out _)) throw new Exception("failed active build launched old artifact");
            result["success"] = true; result["target"] = "voxel";
            if (LaunchResponse.TryResolve(selection, result, out _, out _, out _)) throw new Exception("wrong target accepted");
            result["target"] = "triangle"; result["awaitedBuild"] = false; result.Remove("buildRevision");
            if (!LaunchResponse.TryResolve(selection, result, out _, out _, out _)) throw new Exception("idle authoritative artifact rejected");
            result.Remove("awaitedBuild");
            if (LaunchResponse.TryResolve(selection, result, out _, out _, out _)) throw new Exception("unverified legacy wait accepted");
            Console.WriteLine("PASS missing startup artifact waits for authoritative publication; failed build cannot launch old file; wrong config and legacy response rejected; idle artifact accepted");
        }
        finally { File.Delete(executable); Directory.Delete(root); }
    }
}
