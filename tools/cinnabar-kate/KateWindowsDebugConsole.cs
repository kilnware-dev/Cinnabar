using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

// A private console host is independent of the inferior and the daemon lease.
// It starts only the exact LLDB terminal trampoline approved by HandleReverse;
// the adapter receives the real helper PID, not the retained host's PID.
internal static class KateWindowsDebugConsole
{
    private const string Prefix="Cinnabar.Kate.DebugConsole.";
    private const int TimeoutMilliseconds=10000;
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern uint GetConsoleProcessList([Out] uint[] processes,uint capacity);

    private static int ReadBounded(Stream stream)
    {
        var read=Task.Run(()=>new BinaryReader(stream).ReadInt32());
        if(!read.Wait(TimeoutMilliseconds))
            throw new IOException("Native debug console handshake timed out");
        return read.GetAwaiter().GetResult();
    }
    private static void Send(Stream stream,int value)
    {
        var bytes=BitConverter.GetBytes(value);
        stream.Write(bytes,0,bytes.Length);stream.Flush();
    }
    internal static NativeConsoleProcess Start(string adapter,IEnumerable<string> args,string directory,
        int adapterPid,Action<bool> authorized,out uint helper)
    {
        helper=0;
        var name=Prefix+Guid.NewGuid().ToString("N");
        using(var pipe=KateWindowsRunControl.CreateServer(name))
        {
            var argv=new[]{"--debug-console-host",name,Process.GetCurrentProcess().Id.ToString(CultureInfo.InvariantCulture),
                adapterPid.ToString(CultureInfo.InvariantCulture),adapter}.Concat(args);
            var host=NativeConsoleProcess.StartCommand(Assembly.GetExecutingAssembly().Location,argv,directory);
            try
            {
                var pending=pipe.BeginWaitForConnection(null,null);
                using(var completed=pending.AsyncWaitHandle)
                {
                    if(!completed.WaitOne(TimeoutMilliseconds))
                        throw new IOException("Native debug console did not connect");
                    pipe.EndWaitForConnection(pending);
                }
                uint peer;
                if(!KateWindowsRunControl.GetNamedPipeClientProcessId(pipe.SafePipeHandle,out peer) ||
                   peer!=host.Pid || !KateWindowsRunControl.SameExecutable(peer))
                    throw new IOException("Native debug console handshake peer mismatch");
                if(ReadBounded(pipe)!=1)throw new IOException("Native debug console was not ready");
                // Mark before sending authorization: loss of the acknowledgement
                // is not proof that the trampoline or inferior never started.
                authorized(true);
                Send(pipe,1);
                int started=ReadBounded(pipe);
                if(started==0)authorized(false); // authenticated proof CreateProcess failed
                if(started<=0)throw new IOException("Native debug console did not start its LLDB helper");
                helper=(uint)started;
                return host;
            }
            catch {host.Dispose();throw;}
        }
    }

    private static bool ExactAdapter(int pid,string path)
    {
        if(!CinnabarKateWindows.IsLocalAbsolute(path) ||
           !String.Equals(Path.GetFileName(path),"lldb-dap.exe",StringComparison.OrdinalIgnoreCase))return false;
        try
        {
            using(var peer=Process.GetProcessById(pid))
                return String.Equals(Path.GetFullPath(peer.MainModule.FileName),Path.GetFullPath(path),StringComparison.OrdinalIgnoreCase);
        }
        catch {return false;}
    }
    internal static int Host(string[] args)
    {
        Guid nonce;int parent,adapter;
        if(args.Length<9 || !args[1].StartsWith(Prefix,StringComparison.Ordinal) ||
           !Guid.TryParseExact(args[1].Substring(Prefix.Length),"N",out nonce) ||
           !int.TryParse(args[2],NumberStyles.None,CultureInfo.InvariantCulture,out parent) || parent<=0 ||
           !int.TryParse(args[3],NumberStyles.None,CultureInfo.InvariantCulture,out adapter) || adapter<=0 ||
           !ExactAdapter(adapter,args[4]) || args[5]!="--comm-file" ||
           args[6]!="\\\\.\\pipe\\lldb-dap-run-in-terminal-comm-"+adapter.ToString(CultureInfo.InvariantCulture) ||
           args[7]!="--launch-target" || !CinnabarKateWindows.IsLocalAbsolute(args[8]) ||
           !String.Equals(Path.GetExtension(args[8]),".exe",StringComparison.OrdinalIgnoreCase) || !File.Exists(args[8]))
            throw new IOException("Invalid native debug console invocation");

        NativeConsoleProcess child=null;
        using(var pipe=new NamedPipeClientStream(".",args[1],PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Identification))
        {
            pipe.Connect(TimeoutMilliseconds);
            uint peer;
            if(!CinnabarKateWindows.GetNamedPipeServerProcessId(pipe.SafePipeHandle,out peer) ||
               peer!=(uint)parent || !KateWindowsRunControl.SameExecutable(peer))
                throw new IOException("Native debug console parent mismatch");
            Send(pipe,1);
            if(ReadBounded(pipe)!=1)throw new IOException("Native debug console launch not authorized");
            try {child=NativeConsoleProcess.StartCommand(args[4],args.Skip(5),Environment.CurrentDirectory,false);}
            catch (System.ComponentModel.Win32Exception)
            {
                Send(pipe,0); // CreateProcessW failed; no helper exists.
                throw;
            }
            // Once launched, a failed acknowledgement must never close this
            // console or terminate a potentially live inferior.
            try {Send(pipe,checked((int)child.Pid));}
            catch(IOException) {}
        }
        using(child)child.Wait();
        // Windows LLDB may replace its helper or launch another console-attached
        // process. Never consume terminal input while any other client remains.
        var processes=new uint[64];uint count;
        while((count=GetConsoleProcessList(processes,(uint)processes.Length))>1)
            Thread.Sleep(100);
        if(count!=1 || processes[0]!=(uint)Process.GetCurrentProcess().Id)return 0;
        Console.WriteLine();
        Console.WriteLine("Debug console ended. Press any key to close this window.");
        Console.ReadKey(true);
        return 0;
    }
}
