// Windows stdio LSP bridge for Kate. The private named-pipe transport is
// identical to the existing Cinnabar Visual Studio editor connection.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

internal static class CinnabarKateWindows
{
    // Kate's Windows QProcess provides redirected named-pipe handles opened
    // for overlapped I/O. Console.OpenStandardInput() can stall on this pipe
    // after the initial frame. Read the actual inherited handle through a
    // non-owning FileStream with its real synchronous/overlapped mode.
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int standardHandle);
    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr handle);
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { internal IntPtr Status; internal UIntPtr Information; }
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(IntPtr handle,out IoStatusBlock status,out uint information,
        uint length,int informationClass);

    internal static Stream OpenEditorInput()
    {
        const int standardInput=-10,fileModeInformation=16;
        const uint fileTypePipe=3, synchronousAlert=0x10, synchronousNonAlert=0x20;
        var handle=GetStdHandle(standardInput);
        if(handle==IntPtr.Zero || handle==new IntPtr(-1))
            throw new IOException("Missing redirected Kate standard input");
        if(GetFileType(handle)!=fileTypePipe)
            return Console.OpenStandardInput();
        IoStatusBlock status;uint mode;
        if(NtQueryInformationFile(handle,out status,out mode,sizeof(uint),fileModeInformation)!=0)
            throw new IOException("Cannot determine the inherited Kate input pipe mode");
        bool overlapped=(mode&(synchronousAlert|synchronousNonAlert))==0;
        return new FileStream(new SafeFileHandle(handle,false),FileAccess.Read,4096,overlapped);
    }

    private const int StartupMilliseconds = 30000;
    private const int MaxFrame = 64 * 1024 * 1024;

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    internal static void Log(string message)
    {
        try { Console.Error.WriteLine(message); } catch (IOException) { }
    }

    internal static byte[] ReadFrame(Stream input, out Dictionary<string, object> message)
    {
        var header = new List<byte>();
        while (header.Count < 8192)
        {
            int next = input.ReadByte();
            if (next < 0 && header.Count==0) { message=null; return null; }
            if (next < 0) throw new InvalidDataException("Truncated LSP headers");
            header.Add((byte)next);
            int n = header.Count;
            if ((n >= 2 && header[n-1] == 10 && header[n-2] == 10) ||
                (n >= 4 && header[n-4] == 13 && header[n-3] == 10 && header[n-2] == 13 && header[n-1] == 10)) break;
        }
        if (header.Count >= 8192) throw new InvalidDataException("LSP initialize header too large");
        int length = -1;
        foreach (var raw in Encoding.ASCII.GetString(header.ToArray()).Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            int colon = line.IndexOf(':');
            if (colon < 1) throw new InvalidDataException("Invalid LSP header");
            if (!line.Substring(0, colon).Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            if (length != -1 || !int.TryParse(line.Substring(colon+1).Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out length) || length <= 0 || length > MaxFrame)
                throw new InvalidDataException("Invalid LSP Content-Length");
        }
        if (length <= 0) throw new InvalidDataException("Missing LSP Content-Length");
        byte[] body = new byte[length];
        for (int offset=0; offset<length;)
        {
            int count=input.Read(body, offset, length-offset);
            if (count<=0) throw new InvalidDataException("Truncated LSP initialize");
            offset+=count;
        }
        var serializer=new JavaScriptSerializer { MaxJsonLength=MaxFrame, RecursionLimit=100 };
        message=serializer.DeserializeObject(new UTF8Encoding(false,true).GetString(body)) as Dictionary<string,object>;
        if (message==null) throw new InvalidDataException("Expected an LSP object");
        var original=header.ToArray();
        var frame=new byte[original.Length+body.Length];
        Buffer.BlockCopy(original,0,frame,0,original.Length);
        Buffer.BlockCopy(body,0,frame,original.Length,body.Length);
        return frame;
    }

    internal static string Text(Dictionary<string,object> map, string key)
    {
        object value;
        return map.TryGetValue(key,out value) ? value as string : null;
    }

    internal static string LocalUri(string value)
    {
        Uri uri;
        if (!Uri.TryCreate(value,UriKind.Absolute,out uri) || !uri.IsFile || uri.IsUnc ||
            (!String.IsNullOrEmpty(uri.Host) && !uri.Host.Equals("localhost",StringComparison.OrdinalIgnoreCase)) ||
            !String.IsNullOrEmpty(uri.Query) || !String.IsNullOrEmpty(uri.Fragment))
            throw new InvalidDataException("Kate must identify a local Cinnabar workspace");
        return uri.LocalPath;
    }

    internal static bool IsLocalAbsolute(string path)
    {
        return path!=null && path.Length>=3 && Char.IsLetter(path[0]) && path[1]==':' &&
            (path[2]=='\\' || path[2]=='/');
    }

    private static string ManifestPath(Dictionary<string, object> parameters)
    {
        object value;
        var folders=parameters.TryGetValue("workspaceFolders",out value) && value!=null ? value as object[] : null;
        if (value!=null && folders==null) throw new InvalidDataException("Invalid workspace folders");
        if (folders!=null && folders.Length>1) throw new InvalidDataException("Use one Crucible workspace per Kate language-server instance");
        var rootUri=Text(parameters,"rootUri");
        var rootPath=Text(parameters,"rootPath");
        string root=rootUri!=null ? LocalUri(rootUri) : rootPath;
        if (root==null && folders!=null && folders.Length==1)
        {
            var folder=folders[0] as Dictionary<string,object>;
            if(folder==null) throw new InvalidDataException("Invalid workspace folder");
            root=LocalUri(Text(folder,"uri"));
        }
        if (!IsLocalAbsolute(root)) throw new InvalidDataException("Expected a local absolute Cinnabar workspace root");
        var manifest=Path.Combine(Path.GetFullPath(root),"cinnabar.yaml");
        if (!File.Exists(manifest)) throw new FileNotFoundException("No cinnabar.yaml at Kate workspace root",manifest);
        return manifest;
    }

    private static NamedPipeClientStream Connect(Process child)
    {
        var timer=Stopwatch.StartNew();
        while(timer.ElapsedMilliseconds<StartupMilliseconds)
        {
            if(child.HasExited) throw new IOException("Crucible exited before exposing LSP (code "+child.ExitCode+")");
            var pipe=new NamedPipeClientStream(".","Crucible.Lsp."+child.Id,PipeDirection.InOut,
                PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
            try
            {
                pipe.Connect(250);
                uint pid;
                if(!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out pid) || pid!=(uint)child.Id || child.HasExited)
                    throw new InvalidDataException("The LSP pipe does not belong to the newly started Crucible process");
                return pipe;
            }
            catch(TimeoutException) { pipe.Dispose(); }
            catch(IOException ex)
            {
                pipe.Dispose(); int code=ex.HResult & 0xffff;
                if(code!=2 && code!=121 && code!=231 && code!=233) throw;
            }
            catch { pipe.Dispose(); throw; }
            Thread.Sleep(50);
        }
        throw new TimeoutException("Crucible workspace LSP pipe did not become ready");
    }

    private static void CloseChild(Process child)
    {
        if(child==null) return;
        try { child.StandardInput.Close(); } catch(IOException) { }
        if(!child.WaitForExit(5000)) { child.Kill(); child.WaitForExit(5000); }
        child.Dispose();
    }

    private static async Task<int> Run(string[] args)
    {
        if (args.Length != 2 || args[0] != "--compiler" || !IsLocalAbsolute(args[1]) || !File.Exists(args[1]))
            throw new ArgumentException("Supply --compiler with the absolute local Crucible executable path");
        var input=OpenEditorInput(); var output=Console.OpenStandardOutput();
        Dictionary<string,object> message,parameters;
        byte[] initialize=ReadFrame(input,out message);
        object value;
        if(initialize==null || message==null || Text(message,"method")!="initialize" ||
            !message.TryGetValue("params",out value) || (parameters=value as Dictionary<string,object>)==null)
            throw new InvalidDataException("Expected LSP initialize as first message");
        var manifest=ManifestPath(parameters);
        Process child=null;
        try
        {
            var start=new ProcessStartInfo(Path.GetFullPath(args[1]),"--editor \""+manifest+"\"") {
                WorkingDirectory=Path.GetDirectoryName(manifest), UseShellExecute=false, CreateNoWindow=true,
                RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true
            };
            child=new Process { StartInfo=start };
            child.OutputDataReceived += (sender,eventArgs) => { if(eventArgs.Data!=null) Log(eventArgs.Data); };
            child.ErrorDataReceived += (sender,eventArgs) => { if(eventArgs.Data!=null) Log(eventArgs.Data); };
            child.Start(); child.BeginOutputReadLine(); child.BeginErrorReadLine();
            using(var pipe=Connect(child))
            using(var mux=new WindowsLspMux(pipe))
            using(var control=new KateWindowsRunControl(manifest,Path.GetFullPath(args[1]),mux))
            {
                mux.Send(initialize);
                Task upload=Task.Run(()=>mux.ForwardEditor(input));
                Task download=Task.Run(()=>mux.ForwardServer(output));
                Task completed=await Task.WhenAny(upload,download);
                // Editor EOF or server disconnect closes only this exact
                // connection. An outstanding started Run retains its lease
                // if the editor is lost, never releases prematurely.
                mux.Dispose();
                control.Dispose();
                pipe.Dispose();
                await completed;
                await output.FlushAsync();
            }
            return 0;
        }
        finally { CloseChild(child); }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        try {
            if(args.Length==2 && args[0]=="--run") return KateWindowsRunControl.RunTool(args[1]);
            if(args.Length>=9 && args[0]=="--debug-console-host") return KateWindowsDebugConsole.Host(args);
            if(args.Length==3 && args[0]=="--dap") return KateWindowsDap.Run(args[1],args[2]);
            if(args.Length==2 && args[0]=="--workspace") return KateWindowsWorkspace.Show(args[1]);
            if(args.Length==2 && args[0]=="--workspace-status")
            {
                Console.WriteLine(WindowsLspMux.Json().Serialize(KateWindowsRunControl.WorkspaceConfiguration(args[1])));return 0;
            }
            if(args.Length==5 && args[0]=="--workspace-select")
            {
                Console.WriteLine(WindowsLspMux.Json().Serialize(KateWindowsRunControl.WorkspaceConfiguration(args[1],
                    WindowsLspMux.Object("target",args[2],"profile",args[3],"platform",args[4]))));return 0;
            }
            return Run(args).GetAwaiter().GetResult();
        }
        catch(Exception ex) { Log("Cinnabar Kate LSP: "+ex.Message); return 1; }
    }
}
