// Native Kate Debug Adapter Protocol bridge for Windows.
// The frontend chooses a workspace, never an arbitrary executable. The
// already-running editor daemon supplies the exact current-source lease.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Threading.Tasks;

internal sealed class KateWindowsDebugLease : IDisposable
{
    private readonly NamedPipeClientStream connection;
    internal readonly string Executable,Directory;
    internal KateWindowsDebugLease(string source)
    {
        connection=KateWindowsRunControl.ConnectTool(source);
        try
        {
            KateWindowsRunControl.ToolCommand(connection,"debug");
            var ready=KateWindowsRunControl.Reply(connection);
            if(CinnabarKateWindows.Text(ready,"phase")!="ready")
                throw new IOException("Crucible did not prepare a native debug launch");
            Executable=CinnabarKateWindows.Text(ready,"executable");
            Directory=CinnabarKateWindows.Text(ready,"directory");
            if(!CinnabarKateWindows.IsLocalAbsolute(Executable) ||
               !CinnabarKateWindows.IsLocalAbsolute(Directory) ||
               !File.Exists(Executable) || !System.IO.Directory.Exists(Directory) ||
               !String.Equals(Path.GetExtension(Executable),".exe",StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Invalid leased debug artifact");
        }
        catch {connection.Dispose();throw;}
    }
    internal void Start()
    {
        KateWindowsRunControl.ToolCommand(connection,"start");
        if(CinnabarKateWindows.Text(KateWindowsRunControl.Reply(connection),"phase")!="started")
            throw new IOException("Crucible did not acknowledge the debug lease");
    }
    internal void Exited(bool neverStarted=false)
    {
        KateWindowsRunControl.ToolCommand(connection,neverStarted?"not-started":"exited");
        if(CinnabarKateWindows.Text(KateWindowsRunControl.Reply(connection),"phase")!="completed")
            throw new IOException("Crucible did not acknowledge debug lease release");
    }
    public void Dispose() {connection.Dispose();}
}

internal sealed class KateWindowsDap
{
    private readonly Process adapter;
    private readonly string adapterPath;
    private readonly Stream input=CinnabarKateWindows.OpenEditorInput(),output=Console.OpenStandardOutput(),toAdapter;
    private readonly object gate=new object(),adapterWriter=new object(),clientWriter=new object();
    private readonly Dictionary<int,int> requests=new Dictionary<int,int>();
    private int adapterSeq,clientSeq;
    private bool launched,closed,terminalStarted,unusedShutdown;
    private KateWindowsDebugLease lease;
    private NativeConsoleProcess terminal;
    private string[] arguments=new string[0];

    private KateWindowsDap(Process adapter,string path)
    {
        this.adapter=adapter;adapterPath=path;toAdapter=adapter.StandardInput.BaseStream;
    }
    private static Dictionary<string,object> Object(params object[] entries)
    {
        return WindowsLspMux.Object(entries);
    }
    private static string Text(Dictionary<string,object> map,string key)
    {return CinnabarKateWindows.Text(map,key);}
    private static Dictionary<string,object> Map(Dictionary<string,object> map,string key)
    {
        object item;return map.TryGetValue(key,out item)?item as Dictionary<string,object>:null;
    }
    private static int Number(Dictionary<string,object> map,string key)
    {
        object item;if(!map.TryGetValue(key,out item) || !(item is int))
            throw new InvalidDataException("Invalid DAP sequence");
        return (int)item;
    }
    private static string[] Strings(Dictionary<string,object> map,string key)
    {
        object item;if(!map.TryGetValue(key,out item) || item==null)return new string[0];
        var array=item as object[];
        if(array==null || array.Any(x=>!(x is string)))throw new InvalidDataException("Debug arguments must be a string array");
        return array.Cast<string>().ToArray();
    }
    private static bool SamePath(string a,string b)
    {
        return CinnabarKateWindows.IsLocalAbsolute(a) && CinnabarKateWindows.IsLocalAbsolute(b) &&
            String.Equals(Path.GetFullPath(a).TrimEndManyDirectorySeparators(),Path.GetFullPath(b).TrimEndManyDirectorySeparators(),StringComparison.OrdinalIgnoreCase);
    }
    private static void Frame(Stream stream,Dictionary<string,object> message)
    {
        var bytes=WindowsLspMux.Frame(message);stream.Write(bytes,0,bytes.Length);stream.Flush();
    }
    private void ToClient(Dictionary<string,object> message)
    {
        lock(clientWriter){message["seq"]=++clientSeq;Frame(output,message);}
    }
    private void ToAdapter(Dictionary<string,object> message,bool request)
    {
        lock(adapterWriter)
        {
            int seq=++adapterSeq;
            if(request)lock(gate)requests.Add(seq,Number(message,"seq"));
            message["seq"]=seq;Frame(toAdapter,message);
        }
    }
    private void Reject(Dictionary<string,object> message,string reason)
    {
        ToClient(Object("type","response","command",Text(message,"command"),"request_seq",Number(message,"seq"),"success",false,"message",reason));
    }
    private void HandleClient(Dictionary<string,object> message)
    {
        if(Text(message,"type")!="request")
            throw new InvalidDataException("Unexpected Kate DAP message");
        string command=Text(message,"command");
        if(command=="attach" || command=="restart")
        {Reject(message,"Stop debugging and start Debug Selected Target for a fresh lease.");return;}
        if(command=="initialize")
        {
            var args=Map(message,"arguments")??Object();
            args["supportsRunInTerminalRequest"]=true; // handled here, not by Kate
            message["arguments"]=args;
        }
        if(command=="launch")
        {
            lock(gate)
            {
                if(launched || closed){Reject(message,"Start a new debugger session for another current-source lease.");return;}
            }
            KateWindowsDebugLease prepared=null;
            try
            {
                var args=Map(message,"arguments")??Object();
                string workspace=Text(args,"program")??Text(args,"cwd");
                if(!CinnabarKateWindows.IsLocalAbsolute(workspace))
                    throw new IOException("Select the workspace cinnabar.yaml in Kate's debugger settings.");
                var actualArgs=Strings(args,"args");
                object noDebug;if(args.TryGetValue("noDebug",out noDebug) && System.Object.Equals(noDebug,true))
                    throw new IOException("Use Run Selected Target rather than a no-debug launch.");
                // Deliberately do not forward launch/attach commands, custom
                // executables, environment overrides, shells or stale paths.
                prepared=new KateWindowsDebugLease(workspace);
                var actual=Object("program",prepared.Executable,"cwd",prepared.Directory,"args",actualArgs,
                    "console","externalTerminal","stopOnEntry",args.ContainsKey("stopOnEntry") && System.Object.Equals(args["stopOnEntry"],true));
                lock(gate)
                {
                    if(closed){prepared.Dispose();return;}
                    prepared.Start();lease=prepared;prepared=null;launched=true;arguments=actualArgs;
                }
                message["arguments"]=actual;
            }
            catch(Exception e)
            {
                if(prepared!=null)prepared.Dispose();
                Reject(message,e.Message);return;
            }
        }
        if(command=="disconnect")
        {
            lock(gate)
            {
                if(!launched)
                {
                    // There is no inferior or lease. This LLVM Windows
                    // version crashes on disconnect/EOF without a target.
                    // Explicitly stop only the unused adapter child we own;
                    // a real launched debug session never takes this path.
                    ToClient(Object("type","response","command","disconnect","request_seq",Number(message,"seq"),"success",true));
                    unusedShutdown=true;
                    if(!adapter.HasExited)adapter.Kill();
                    return;
                }
            }
            // Stop the launched inferior; never silently detach it.
            message["arguments"]=Object("terminateDebuggee",true);
        }
        ToAdapter(message,true);
    }
    private void HandleReverse(Dictionary<string,object> message)
    {
        var reply=Object("type","response","request_seq",Number(message,"seq"),"command",Text(message,"command"),"success",false);
        try
        {
            lock(gate)
            {
                if(closed || lease==null || terminalStarted || Text(message,"command")!="runInTerminal")
                    throw new IOException("Unexpected native debugger reverse request");
                var args=Map(message,"arguments")??Object();
                var argv=Strings(args,"args");
                var comm="\\\\.\\pipe\\lldb-dap-run-in-terminal-comm-"+adapter.Id.ToString(CultureInfo.InvariantCulture);
                // Only the exact known LLDB terminal trampoline for this
                // adapter PID and exact leased image is executable. No shell.
                object shell;
                if(Text(args,"kind")!="external" || !SamePath(Text(args,"cwd"),lease.Directory) ||
                    args.ContainsKey("env") || (args.TryGetValue("argsCanBeInterpretedByShell",out shell) && !System.Object.Equals(shell,false)) ||
                    argv.Length!=5+arguments.Length || !SamePath(argv[0],adapterPath) ||
                    argv[1]!="--comm-file" || argv[2]!=comm || argv[3]!="--launch-target" ||
                    !SamePath(argv[4],lease.Executable) || !argv.Skip(5).SequenceEqual(arguments))
                    throw new IOException("Unexpected native debugger terminal launch arguments");
                uint helper;
                terminal=KateWindowsDebugConsole.Start(adapterPath,argv.Skip(1),lease.Directory,adapter.Id,
                    started=>terminalStarted=started,out helper);
                reply["success"]=true;reply["body"]=Object("processId",helper);
                CinnabarKateWindows.Log("Cinnabar native debugger console PID "+terminal.Pid.ToString(CultureInfo.InvariantCulture));
            }
        }
        catch(Exception e){reply["message"]=e.Message;CinnabarKateWindows.Log("Cinnabar debugger terminal refused: "+e.Message);}
        ToAdapter(reply,false);
    }
    private void HandleAdapter(Dictionary<string,object> message)
    {
        var kind=Text(message,"type");
        if(kind=="request"){HandleReverse(message);return;}
        if(kind=="response")
        {
            int original;
            lock(gate)
            {
                int id=Number(message,"request_seq");
                if(!requests.TryGetValue(id,out original))throw new InvalidDataException("Unmatched native DAP response");
                requests.Remove(id);
            }
            message["request_seq"]=original;
            if(Text(message,"command")=="launch")
            {
                object success;
                if(message.TryGetValue("success",out success) && System.Object.Equals(success,false))
                {
                    lock(gate)
                    {
                        // This launch was forced to externalTerminal. The only
                        // permitted trampoline is created in HandleReverse.
                        // A failed launch before that creation is unused.
                        if(lease!=null && !terminalStarted)
                        {
                            try{lease.Exited(true);}
                            catch(Exception e){CinnabarKateWindows.Log("Unused debug lease release failed: "+e.Message);}
                            finally{lease.Dispose();lease=null;}
                        }
                    }
                }
            }
            if(Text(message,"command")=="initialize")
            {
                var body=Map(message,"body");
                if(body!=null)body["supportsRestartRequest"]=false;
            }
        }
        if(kind=="event" && Text(message,"event")=="exited")
        {
            var body=Map(message,"body");object code;
            if(body!=null && body.TryGetValue("exitCode",out code) && code is int)
            {
                lock(gate)
                {
                    if(lease!=null)
                    {
                        try{lease.Exited();}
                        catch(Exception e){CinnabarKateWindows.Log("Cinnabar debug lease release failed: "+e.Message);}
                        finally{lease.Dispose();lease=null;}
                    }
                }
            }
        }
        ToClient(message);
    }
    private int Pump()
    {
        var upload=Task.Run(()=>
        {
            try
            {
                Dictionary<string,object> message;
                while(CinnabarKateWindows.ReadFrame(input,out message)!=null)HandleClient(message);
            }
            catch(Exception e){CinnabarKateWindows.Log("Cinnabar Kate debug client: "+e.Message);}
            finally{try{toAdapter.Dispose();}catch{} try{if(!adapter.WaitForExit(5000) && !adapter.HasExited)adapter.Kill();}catch{}}
        });
        try
        {
            Dictionary<string,object> message;
            while(CinnabarKateWindows.ReadFrame(adapter.StandardOutput.BaseStream,out message)!=null)HandleAdapter(message);
            if(!adapter.WaitForExit(5000))throw new IOException("Native debugger did not exit after its DAP stream closed.");
            lock(gate){return unusedShutdown?0:adapter.ExitCode;}
        }
        finally
        {
            lock(gate)
            {
                closed=true;
                if(lease!=null){lease.Dispose();lease=null;} // no exit proof => retain lease
                if(terminal!=null){terminal.Dispose();terminal=null;} // handle only, not process termination
            }
            try{toAdapter.Dispose();}catch{}
            // Operate on our own adapter child only.
            if(!adapter.WaitForExit(5000)){adapter.Kill();adapter.WaitForExit(5000);}
        }
    }
    internal static int Run(string executable,string pythonRuntime)
    {
        if(!CinnabarKateWindows.IsLocalAbsolute(executable) || !File.Exists(executable) ||
            !String.Equals(Path.GetFileName(executable),"lldb-dap.exe",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Supply the installed absolute LLVM lldb-dap.exe path.");
        if(!CinnabarKateWindows.IsLocalAbsolute(pythonRuntime) || !System.IO.Directory.Exists(pythonRuntime) ||
            !File.Exists(Path.Combine(pythonRuntime,"python3.dll")))
            throw new IOException("Supply the private compatible CPython runtime directory.");
        var versioned=System.IO.Directory.GetFiles(pythonRuntime,"python3*.dll")
            .Where(p=>!String.Equals(Path.GetFileName(p),"python3.dll",StringComparison.OrdinalIgnoreCase)).ToArray();
        if(versioned.Length!=1)throw new IOException("The CPython runtime must have exactly one versioned Python DLL.");
        // This is a separate short-lived DAP bridge process. The adapter and
        // exact console trampoline both inherit these process-only variables.
        Environment.SetEnvironmentVariable("PATH",pythonRuntime+";"+Environment.GetEnvironmentVariable("PATH"));
        Environment.SetEnvironmentVariable("LLDB_PYTHON_LIBRARY",versioned[0]);
        Environment.SetEnvironmentVariable("PYTHONHOME",pythonRuntime);
        var start=new ProcessStartInfo(Path.GetFullPath(executable),"--no-lldbinit"){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
            RedirectStandardOutput=true,RedirectStandardError=true};
        using(var adapter=new Process{StartInfo=start})
        {
            adapter.ErrorDataReceived+=(sender,eventArgs)=>{if(eventArgs.Data!=null)CinnabarKateWindows.Log(eventArgs.Data);};
            adapter.Start();adapter.BeginErrorReadLine();
            return new KateWindowsDap(adapter,Path.GetFullPath(executable)).Pump();
        }
    }
}
