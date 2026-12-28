using System;
using Cinnabar.Tools;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.OLE.Interop;

internal static class DebugStartRouteTests
{
    private static void Require(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }

    private static int Main()
    {
        bool workspace = true, design = true, ready = true;
        int launches = 0;
        var route = new DebugStartRoute(() => workspace, () => design, () => ready, () => ++launches);
        Guid group = VSConstants.GUID_VSStandardCommandSet97;
        uint start = (uint)VSConstants.VSStd97CmdID.Start;
        var commands = new[] { new OLECMD { cmdID = start } };

        Require(route.QueryStatus(ref group, 1, commands, IntPtr.Zero) == VSConstants.S_OK, "F5 status");
        Require((commands[0].cmdf & (uint)OLECMDF.OLECMDF_ENABLED) != 0, "F5 enabled");
        Require(route.Exec(ref group, start, 0, IntPtr.Zero, IntPtr.Zero) == VSConstants.S_OK, "F5 handled");
        Require(launches == 1, "One debug launch action");

        ready = false;
        Require(route.QueryStatus(ref group, 1, commands, IntPtr.Zero) == VSConstants.S_OK, "Busy status");
        Require((commands[0].cmdf & (uint)OLECMDF.OLECMDF_ENABLED) == 0, "Busy disabled");
        Require(route.Exec(ref group, start, 0, IntPtr.Zero, IntPtr.Zero) == DebugStartRoute.CommandDisabled,
            "Busy command blocked");
        Require(launches == 1, "No extra launch");

        ready = true;
        design = false;
        Require(route.Exec(ref group, start, 0, IntPtr.Zero, IntPtr.Zero) == DebugStartRoute.CommandNotSupported,
            "F5 continues existing debugger");
        design = true;
        workspace = false;
        Require(route.QueryStatus(ref group, 1, commands, IntPtr.Zero) == DebugStartRoute.CommandNotSupported,
            "Other workspace keeps native F5");
        Require(route.Exec(ref group, start, 0, IntPtr.Zero, IntPtr.Zero) == DebugStartRoute.CommandNotSupported,
            "Other workspace not launched");
        workspace = true;
        Require(route.Exec(ref group, 0, 0, IntPtr.Zero, IntPtr.Zero) == DebugStartRoute.CommandNotSupported,
            "Unrelated command not intercepted");
        Require(launches == 1, "Exactly one launch");
        Console.WriteLine("Cinnabar F5 priority routing passed.");
        return 0;
    }
}