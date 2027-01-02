// Windows Kate Run: one existing editor LSP, a local owner-only control pipe,
// and an exact current-source daemon lease. No independent build or path launcher.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

internal sealed class WindowsLspMux : IDisposable
{
    private readonly Stream pipe;
    private readonly KateWindowsDocuments documents=new KateWindowsDocuments();
    private readonly object sender=new object(), gate=new object();
    private readonly Dictionary<string,TaskCompletionSource<Dictionary<string,object>>> pending=
        new Dictionary<string,TaskCompletionSource<Dictionary<string,object>>>();
    private readonly string prefix="cinnabar-kate-win:"+Guid.NewGuid().ToString("N")+":";
    private long counter;
    private bool ready,closed;

    internal WindowsLspMux(Stream pipe) { this.pipe=pipe; }
    internal static JavaScriptSerializer Json() { return new JavaScriptSerializer { MaxJsonLength=64*1024*1024, RecursionLimit=100 }; }
    internal static Dictionary<string,object> Object(params object[] entries)
    {
        var result=new Dictionary<string,object>();
        for(int i=0;i<entries.Length;i+=2) result.Add((string)entries[i],entries[i+1]);
        return result;
    }
    internal static byte[] Frame(Dictionary<string,object> value)
    {
        var body=Encoding.UTF8.GetBytes(Json().Serialize(value));
        var header=Encoding.ASCII.GetBytes("Content-Length: "+body.Length.ToString(CultureInfo.InvariantCulture)+"\r\n\r\n");
        var bytes=new byte[header.Length+body.Length];
        Buffer.BlockCopy(header,0,bytes,0,header.Length);Buffer.BlockCopy(body,0,bytes,header.Length,body.Length);
        return bytes;
    }
    internal void Send(byte[] frame)
    {
        lock(sender) { pipe.Write(frame,0,frame.Length);pipe.Flush(); }
    }
    internal void ForwardEditor(Stream input)
    {
        Dictionary<string,object> message;
        byte[] frame;
        while((frame=CinnabarKateWindows.ReadFrame(input,out message))!=null)
        {
            var method=CinnabarKateWindows.Text(message,"method");
            if(method=="shutdown" || method=="exit") lock(gate) ready=false;
            lock(sender)
            {
                var prepared=documents.Prepare(frame,message);
                foreach(var item in prepared)pipe.Write(item,0,item.Length);
                pipe.Flush();
            }
            if(method=="initialized") lock(gate) { if(!closed) ready=true; }
        }
    }
    internal void ForwardServer(Stream output)
    {
        Dictionary<string,object> message;
        byte[] frame;
        while((frame=CinnabarKateWindows.ReadFrame(pipe,out message))!=null)
        {
            TaskCompletionSource<Dictionary<string,object>> reply=null;
            var id=CinnabarKateWindows.Text(message,"id");
            if(id!=null && !message.ContainsKey("method"))
                lock(gate) { if(pending.TryGetValue(id,out reply)) pending.Remove(id); }
            if(reply!=null) reply.TrySetResult(message);
            else { output.Write(frame,0,frame.Length);output.Flush(); }
        }
    }
    internal Dictionary<string,object> Request(string method,Dictionary<string,object> parameters=null)
    {
        string id;var completion=new TaskCompletionSource<Dictionary<string,object>>();
        lock(gate)
        {
            if(closed || !ready) throw new IOException("Open the Cinnabar workspace in Kate and wait for LSP initialization.");
            id=prefix+(++counter).ToString(CultureInfo.InvariantCulture);
            pending.Add(id,completion);
        }
        try
        {
            var bytes=Frame(Object("jsonrpc","2.0","id",id,"method",method,"params",parameters??Object()));
            lock(sender)
            {
                if(method=="cinnabar/launchArtifact")documents.RequireSaved();
                pipe.Write(bytes,0,bytes.Length);pipe.Flush();
            }
        }
        catch { lock(gate) pending.Remove(id);throw; }
        var answer=completion.Task.GetAwaiter().GetResult();
        object error,result;
        if(answer.TryGetValue("error",out error))
        {
            var info=error as Dictionary<string,object>;
            throw new IOException(info==null?"Crucible request failed":CinnabarKateWindows.Text(info,"message")??"Crucible request failed");
        }
        if(!answer.TryGetValue("result",out result) || !(result is Dictionary<string,object>))
            throw new InvalidDataException("Crucible did not return launch information");
        return (Dictionary<string,object>)result;
    }
    public void Dispose()
    {
        TaskCompletionSource<Dictionary<string,object>>[] waiting;
        lock(gate)
        {
            if(closed)return;closed=true;ready=false;
            waiting=new TaskCompletionSource<Dictionary<string,object>>[pending.Count];pending.Values.CopyTo(waiting,0);pending.Clear();
        }
        foreach(var item in waiting) item.TrySetException(new IOException("Crucible editor connection closed"));
    }
}

internal sealed class KateWindowsRunControl : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] public bool Inherit; }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafePipeHandle CreateNamedPipeW(string name,uint openMode,uint pipeMode,uint maxInstances,
        uint outBuffer,uint inBuffer,uint timeout,ref SecurityAttributes attributes);
    [DllImport("kernel32.dll",SetLastError=true)]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);

    private readonly NamedPipeServerStream server;
    private readonly WindowsLspMux mux;
    private readonly string compiler;
    private volatile bool disposed;
    private static string PipeName(string manifest)
    {
        var sid=WindowsIdentity.GetCurrent().User;
        if(sid==null) throw new IOException("Cannot establish current Windows account identity");
        var key=Path.GetFullPath(manifest).ToUpperInvariant();
        using(var sha=SHA256.Create())
            return "Cinnabar.Kate.Run."+sid.Value+"."+BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-","");
    }
    internal static NamedPipeServerStream CreateServer(string name)
    {
        var sid=WindowsIdentity.GetCurrent().User;
        var acl=new PipeSecurity();acl.SetAccessRuleProtection(true,false);acl.SetOwner(sid);
        acl.AddAccessRule(new PipeAccessRule(sid,PipeAccessRights.FullControl,AccessControlType.Allow));
        byte[] descriptor=acl.GetSecurityDescriptorBinaryForm();
        var pin=GCHandle.Alloc(descriptor,GCHandleType.Pinned);
        try
        {
            var attributes=new SecurityAttributes {Length=Marshal.SizeOf(typeof(SecurityAttributes)),Descriptor=pin.AddrOfPinnedObject()};
            const uint duplex=0x3, overlapped=0x40000000, firstInstance=0x00080000, rejectRemote=0x8;
            var handle=CreateNamedPipeW("\\\\.\\pipe\\"+name,duplex|overlapped|firstInstance,rejectRemote,1,65536,65536,0,ref attributes);
            if(handle.IsInvalid) {int error=Marshal.GetLastWin32Error();handle.Dispose();throw new Win32Exception(error,"Could not reserve the exact Kate workspace Run pipe (another bridge may be active)");}
            try { return new NamedPipeServerStream(PipeDirection.InOut,true,false,handle); }
            catch {handle.Dispose();throw;}
        }
        finally {pin.Free();}
    }
    internal static bool SameExecutable(uint pid)
    {
        try
        {
            if(pid==0 || pid>int.MaxValue) return false;
            using(var peer=Process.GetProcessById((int)pid))
                return SamePath(peer.MainModule.FileName,Assembly.GetExecutingAssembly().Location);
        }
        catch {return false;}
    }
    private static string LocalPath(string path)
    {
        if(!CinnabarKateWindows.IsLocalAbsolute(path))throw new InvalidDataException("Crucible did not acknowledge an absolute local path");
        return Path.GetFullPath(path).TrimEndManyDirectorySeparators();
    }
    private static bool SamePath(string a,string b)
    {
        return a!=null && b!=null && String.Equals(LocalPath(a),LocalPath(b),StringComparison.OrdinalIgnoreCase);
    }
    private static bool True(Dictionary<string,object> value,string key)
    {
        object item;return value.TryGetValue(key,out item) && item is bool && (bool)item;
    }
    private static string Text(Dictionary<string,object> value,string key) {return CinnabarKateWindows.Text(value,key);}
    private static string Lease(Dictionary<string,object> result)
    {
        var token=Text(result,"launchLease");ulong number;
        return !String.IsNullOrEmpty(token) && token.Length<=20 && ulong.TryParse(token,NumberStyles.None,CultureInfo.InvariantCulture,out number)?token:null;
    }
    private static string Failure(Dictionary<string,object> result)
    {
        var message=Text(result,"message")??"Current-source launch failed";
        try
        {
            var report=WindowsLspMux.Json().DeserializeObject(Text(result,"diagnostics")??"{}") as Dictionary<string,object>;
            object items;
            if(report!=null && report.TryGetValue("diagnostics",out items) && items is object[])
                foreach(var raw in (object[])items)
                {
                    var d=raw as Dictionary<string,object>; object location,line;
                    if(d==null || Text(d,"severity")=="warning" || !d.TryGetValue("location",out location))continue;
                    var loc=location as Dictionary<string,object>;var code=Text(d,"code");
                    if(loc==null || code==null || !code.StartsWith("CAT",StringComparison.Ordinal) || !loc.TryGetValue("line",out line))continue;
                    return message+": "+Text(loc,"path")+":"+(Convert.ToInt32(line)+1)+": "+code+" "+Text(d,"message");
                }
        }
        catch { }
        return message;
    }
    private sealed class Launch
    {
        internal string Executable,Directory,Lease,Target;
    }
    private Dictionary<string,object> Selection()
    {
        var configuration=mux.Request("cinnabar/configurations");
        if(!String.IsNullOrEmpty(Text(configuration,"error")))throw new IOException(Text(configuration,"error"));
        foreach(var field in new[]{"target","profile","platform"})
            if(String.IsNullOrWhiteSpace(Text(configuration,field)))throw new IOException("Crucible did not identify the selected configuration");
        if(!True(configuration,"launchRequiresLease") || !True(configuration,"launchCurrentSource") || !True(configuration,"launchRunnable"))
            throw new IOException("Select a runnable target with a current-source Crucible launch connection");
        var exe=LocalPath(Text(configuration,"launchArtifact"));
        var output=LocalPath(Text(configuration,"launchOutputDirectory"));
        var work=LocalPath(Text(configuration,"launchWorkingDirectory"));
        if(!SamePath(Path.GetDirectoryName(exe),output) || !Directory.Exists(work) || !String.Equals(Path.GetExtension(exe),".exe",StringComparison.OrdinalIgnoreCase))
            throw new IOException("Invalid acknowledged launch paths");
        return configuration;
    }
    private Launch Validate(Dictionary<string,object> config,Dictionary<string,object> result,string lease)
    {
        foreach(var field in new[]{"target","profile","platform"})
            if(Text(result,field)!=Text(config,field))throw new IOException("Selected configuration changed before launch");
        if(!True(result,"success") || !True(result,"runnable"))throw new IOException(Failure(result));
        object awaited;
        if(!True(result,"currentSource") || !result.TryGetValue("awaitedBuild",out awaited) || !(awaited is bool) ||
            String.IsNullOrWhiteSpace(Text(result,"buildRevision")) || lease==null)
            throw new IOException("Crucible did not authorize a current-source build revision");
        var exe=LocalPath(Text(result,"executable"));var work=LocalPath(Text(result,"workingDirectory"));
        if(!SamePath(exe,Text(config,"launchArtifact")) || !SamePath(Path.GetDirectoryName(exe),Text(config,"launchOutputDirectory")) ||
            !SamePath(work,Text(config,"launchWorkingDirectory")) || !File.Exists(exe) || !Directory.Exists(work) ||
            (File.GetAttributes(exe)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Crucible returned an image outside the acknowledged selected configuration");
        return new Launch{Executable=exe,Directory=work,Lease=lease,Target=Text(config,"target")+" / "+Text(config,"profile")+" / "+Text(config,"platform")};
    }
    private void Release(string lease)
    {
        if(!True(mux.Request("cinnabar/releaseLaunch",WindowsLspMux.Object("lease",lease)),"released"))
            throw new IOException("Crucible did not release the launch lease");
    }
    private static string ReadLine(Stream stream,int max)
    {
        var bytes=new List<byte>();
        while(bytes.Count<max)
        {
            int c=stream.ReadByte();if(c<0)throw new IOException("Kate Run control disconnected");
            if(c==10)return new UTF8Encoding(false,true).GetString(bytes.ToArray()).TrimEnd('\r');
            bytes.Add((byte)c);
        }
        throw new InvalidDataException("Oversized Kate Run control message");
    }
    private static void SendLine(Stream stream,Dictionary<string,object> value)
    {
        var bytes=Encoding.UTF8.GetBytes(WindowsLspMux.Json().Serialize(value)+"\n");
        stream.Write(bytes,0,bytes.Length);stream.Flush();
    }
    private static void TrySend(Stream stream,Dictionary<string,object> value)
    {
        // The local tool may vanish at any time. A status write must never
        // skip the actual running console's exit monitor or release it early.
        try {SendLine(stream,value);} catch(Exception){}
    }
    internal KateWindowsRunControl(string manifest,string compiler,WindowsLspMux mux)
    {
        this.compiler=compiler;this.mux=mux;server=CreateServer(PipeName(manifest));
        Task.Run((Action)Listen);
    }
    private void Listen()
    {
        while(!disposed)
        {
            try
            {
                server.WaitForConnection();
                uint pid;
                if(!GetNamedPipeClientProcessId(server.SafePipeHandle,out pid) || !SameExecutable(pid))
                    throw new IOException("Kate Run control client is not the installed bridge");
                Service();
            }
            catch(Exception e) {if(!disposed) CinnabarKateWindows.Log("Cinnabar Kate Run: "+e.Message);}
            finally
            {
                // DisconnectNamedPipe discards unread bytes. Let the exact
                // local tool consume its terminal result before disconnecting.
                try {if(server.IsConnected){server.WaitForPipeDrain();server.Disconnect();}}catch{}
            }
        }
    }
    private void Service()
    {
        string lease=null;NativeConsoleProcess process=null;bool exited=false,releaseAttempted=false,debugStarted=false;
        try
        {
            var action=ReadLine(server,128);
            if(action=="status" || action=="configure")
            {
                var current=mux.Request("cinnabar/configurations");
                if(action=="configure")
                {
                    var requested=WindowsLspMux.Json().DeserializeObject(ReadLine(server,65536)) as Dictionary<string,object>;
                    if(requested==null || requested.Count!=3)throw new IOException("Expected target, profile and platform selection");
                    foreach(var field in new[]{"target","profile","platform"})
                    {
                        object choices;var selected=Text(requested,field);
                        if(selected==null || !current.TryGetValue(field+"s",out choices) || !(choices is object[]) ||
                            Array.IndexOf((object[])choices,selected)<0)
                            throw new IOException("The selected "+field+" is no longer available; refresh the workspace configuration.");
                    }
                    current=mux.Request("cinnabar/configure",requested);
                    if(!String.IsNullOrEmpty(Text(current,"error")))throw new IOException(Text(current,"error"));
                    foreach(var field in new[]{"target","profile","platform"})
                        if(Text(current,field)!=Text(requested,field))throw new IOException("Crucible did not acknowledge the selected "+field);
                }
                SendLine(server,WindowsLspMux.Object("phase","configuration","configuration",current));
                return;
            }
            if(action!="run" && action!="debug")throw new InvalidDataException("Unknown Kate launch control action");
            var config=Selection();
            var result=mux.Request("cinnabar/launchArtifact",WindowsLspMux.Object("target",Text(config,"target"),"profile",Text(config,"profile"),"platform",Text(config,"platform"),"currentSource",true));
            lease=Lease(result);
            var launch=Validate(config,result,lease);
            if(action=="debug")
            {
                string pdb=Path.ChangeExtension(launch.Executable,".pdb");
                if(!File.Exists(pdb) || (File.GetAttributes(pdb)&FileAttributes.ReparsePoint)!=0)
                    throw new IOException("The selected build did not produce native PDB debug information; select a debug profile.");
                SendLine(server,WindowsLspMux.Object("phase","ready","target",launch.Target,"executable",launch.Executable,"directory",launch.Directory));
                if(ReadLine(server,128)!="start")throw new IOException("Debug canceled before launch");
                // After acknowledgment the exact peer may have started a native
                // inferior; an adapter/pipe failure is never proof of its exit.
                debugStarted=true;
                SendLine(server,WindowsLspMux.Object("phase","started"));
                var completed=ReadLine(server,128); if(completed!="exited" && completed!="not-started")throw new IOException("Debug disconnected before confirmed inferior exit; lease retained");
                releaseAttempted=true;Release(lease);lease=null;
                SendLine(server,WindowsLspMux.Object("phase","completed"));
                return;
            }
            SendLine(server,WindowsLspMux.Object("phase","ready","target",launch.Target));
            if(ReadLine(server,128)!="start")throw new IOException("Run canceled before launch");
            process=NativeConsoleProcess.Start(compiler,launch.Executable,launch.Directory);
            // No client cancellation can release a successfully started
            // wrapper's lease. Wait for its actual exit, as the VSIX does.
            TrySend(server,WindowsLspMux.Object("phase","started","target",launch.Target,"pid",process.Pid));
            int code=process.Wait();exited=true;
            releaseAttempted=true;Release(lease);lease=null;
            TrySend(server,WindowsLspMux.Object("phase","completed","exitCode",code));
        }
        catch(Exception e)
        {
            TrySend(server,WindowsLspMux.Object("phase","error","message",e.Message));
        }
        finally
        {
            if(lease!=null && !releaseAttempted && !debugStarted && (process==null || exited))
                try {Release(lease);} catch(Exception e){CinnabarKateWindows.Log("Crucible launch lease release failed: "+e.Message);}
            if(process!=null)process.Dispose();
        }
    }
    private static string FindManifest(string document)
    {
        if(!CinnabarKateWindows.IsLocalAbsolute(document))throw new IOException("Open a local Cinnabar document in Kate first");
        var directory=Directory.Exists(document)?Path.GetFullPath(document):Path.GetDirectoryName(Path.GetFullPath(document));
        while(!String.IsNullOrEmpty(directory))
        {
            var manifest=Path.Combine(directory,"cinnabar.yaml");if(File.Exists(manifest))return manifest;
            var parent=Directory.GetParent(directory);directory=parent==null?null:parent.FullName;
        }
        throw new FileNotFoundException("No cinnabar.yaml above the selected document");
    }
    internal static Dictionary<string,object> Reply(Stream stream)
    {
        var response=WindowsLspMux.Json().DeserializeObject(ReadLine(stream,65536)) as Dictionary<string,object>;
        if(response==null)throw new InvalidDataException("Invalid Kate Run response");
        if(Text(response,"phase")=="error")throw new IOException(Text(response,"message")??"Run failed");
        return response;
    }
    internal static NamedPipeClientStream ConnectTool(string document)
    {
        var client=new NamedPipeClientStream(".",PipeName(FindManifest(document)),PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
        try
        {
            try {client.Connect(3000);}catch(TimeoutException){throw new IOException("Open the workspace in Kate and wait for LSP; close a previous running console/debug session if necessary");}
            uint pid;
            if(!CinnabarKateWindows.GetNamedPipeServerProcessId(client.SafePipeHandle,out pid) || !SameExecutable(pid))
                throw new IOException("Launch pipe does not belong to the installed Kate bridge");
            return client;
        }
        catch {client.Dispose();throw;}
    }
    internal static void ToolCommand(Stream client,string action)
    {
        var bytes=Encoding.ASCII.GetBytes(action+"\n");client.Write(bytes,0,bytes.Length);client.Flush();
    }
    internal static Dictionary<string,object> WorkspaceConfiguration(string document,Dictionary<string,object> requested=null)
    {
        using(var client=ConnectTool(document))
        {
            ToolCommand(client,requested==null?"status":"configure");
            if(requested!=null)SendLine(client,requested);
            var reply=Reply(client);object value;
            if(Text(reply,"phase")!="configuration" || !reply.TryGetValue("configuration",out value) ||
                !(value is Dictionary<string,object>))throw new IOException("Crucible did not return workspace configuration");
            return (Dictionary<string,object>)value;
        }
    }
    internal static int RunTool(string document)
    {
        using(var client=ConnectTool(document))
        {
            var run=Encoding.ASCII.GetBytes("run\n");client.Write(run,0,run.Length);client.Flush();
            var ready=Reply(client);if(Text(ready,"phase")!="ready")throw new IOException("Crucible did not prepare a launch");
            var start=Encoding.ASCII.GetBytes("start\n");client.Write(start,0,start.Length);client.Flush();
            var begun=Reply(client);if(Text(begun,"phase")!="started")throw new IOException("Crucible did not start the console");
            Console.WriteLine("Running "+Text(begun,"target")+" (console PID "+begun["pid"]+")");Console.Out.Flush();
            var ended=Reply(client);if(Text(ended,"phase")!="completed")throw new IOException("Console completion was not confirmed");
            int code=Convert.ToInt32(ended["exitCode"]);Console.WriteLine("Console exited with code "+code);return code;
        }
    }
    public void Dispose()
    {
        if(disposed)return;disposed=true;server.Dispose();
    }
}

internal static class WindowsPathExtensions
{
    internal static string TrimEndManyDirectorySeparators(this string full)
    {
        var root=Path.GetPathRoot(full);
        return full.Length>root.Length?full.TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar):full;
    }
}

internal sealed class NativeConsoleProcess : IDisposable
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct StartupInfo
    {
        public uint Size;public string Reserved,Desktop,Title;public uint X,Y,XSize,YSize,XChars,YChars,Fill,Flags;
        public ushort ShowWindow,ReservedSize;public IntPtr Reserved2,StdInput,StdOutput,StdError;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo {public IntPtr Process,Thread;public uint Pid,Tid;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern bool CreateProcessW(string application,StringBuilder command,IntPtr processAttributes,IntPtr threadAttributes,
        bool inherit,uint flags,IntPtr environment,string directory,ref StartupInfo startup,out ProcessInfo process);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern uint WaitForSingleObject(IntPtr handle,uint milliseconds);
    [DllImport("kernel32.dll",SetLastError=true)] private static extern bool GetExitCodeProcess(IntPtr handle,out uint code);
    private IntPtr handle;
    internal readonly uint Pid;
    private NativeConsoleProcess(IntPtr handle,uint pid){this.handle=handle;Pid=pid;}
    internal static NativeConsoleProcess Start(string compiler,string image,string directory)
    {
        return StartCommand(compiler,new[]{"--console-child",image},directory);
    }
    internal static NativeConsoleProcess StartCommand(string application,IEnumerable<string> args,string directory,bool newConsole=true)
    {
        var startup=new StartupInfo{Size=(uint)Marshal.SizeOf(typeof(StartupInfo))};ProcessInfo process;
        var command=new StringBuilder(QuoteArgument(application));
        foreach(string arg in args)command.Append(" ").Append(QuoteArgument(arg));
        const uint createNewConsole=0x10;
        if(!CreateProcessW(application,command,IntPtr.Zero,IntPtr.Zero,false,newConsole?createNewConsole:0,IntPtr.Zero,directory,ref startup,out process))
            throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not start the native console process");
        CloseHandle(process.Thread);
        return new NativeConsoleProcess(process.Process,process.Pid);
    }
    // Windows CRT command-line quoting, including trailing backslashes.
    internal static string QuoteArgument(string value)
    {
        var result=new StringBuilder("\"");int slashes=0;
        foreach(char ch in value)
        {
            if(ch=='\\'){slashes++;continue;}
            if(ch=='"'){result.Append('\\',slashes*2+1).Append(ch);slashes=0;continue;}
            result.Append('\\',slashes).Append(ch);slashes=0;
        }
        return result.Append('\\',slashes*2).Append('"').ToString();
    }
    internal int Wait()
    {
        uint code;
        if(WaitForSingleObject(handle,0xffffffff)!=0 || !GetExitCodeProcess(handle,out code))
            throw new Win32Exception(Marshal.GetLastWin32Error(),"Could not confirm console wrapper exit; lease retained");
        return unchecked((int)code);
    }
    public void Dispose(){if(handle!=IntPtr.Zero){CloseHandle(handle);handle=IntPtr.Zero;}}
}
