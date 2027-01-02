# Cinnabar for Kate on Windows

The Windows bridge provides local syntax highlighting and the real native Crucible LSP: diagnostics, hover, completion and semantic highlighting. It is an independent Windows layer, not a Linux socket emulator. It uses the same private per-child named pipe and exact server-process identity check as the Visual Studio extension, and forwards editor LSP bytes without mixing compiler logs into stdout. The installed bridge needs the existing .NET Framework runtime; it does not depend on Python.

## Build and install

From `tools/cinnabar-kate`, run `build-windows.cmd`. This produces `.build/cinnabar-kate-windows/CinnabarKateLsp.exe` at repository root.

With Kate closed, install these two files under your user profile:

- `cinnabar.xml` → `%LOCALAPPDATA%\org.kde.syntax-highlighting\syntax\cinnabar.xml`
- `CinnabarKateLsp.exe` → `%LOCALAPPDATA%\cinnabar-kate\CinnabarKateLsp.exe`

Enable Kate's built-in **LSP Client** plugin if it is not already enabled. Under its **User Server Settings**, merge the following `cinnabar` entry into the existing `servers` object, leaving other language settings untouched. Replace the two paths with your actual absolute bridge and installed Crucible paths. For default user server settings on Windows, the file is `%LOCALAPPDATA%\kate\lspclient\settings.json`.

```json
{
  "servers": {
    "cinnabar": {
      "highlightingModeRegex": "^Cinnabar$",
      "servers": {
        "crucible": {
          "command": [
            "C:/Users/YOUR_USER/AppData/Local/cinnabar-kate/CinnabarKateLsp.exe",
            "--compiler",
            "C:/kilnware/bin/crucible.exe"
          ],
          "rootIndicationFileNames": ["cinnabar.yaml"]
        }
      }
    }
  }
}
```

When Kate first starts the newly configured language server, allow the exact local Cinnabar bridge command if the editor asks. The bridge requires a local workspace whose root contains `cinnabar.yaml`, and starts only its own compiler in editor mode. Close the workspace to disconnect and end that owned process. Do not edit the server settings while Kate may be writing them.

## Run Selected Target

Enable Kate's built-in **External Tools** plugin and add a tool with the following fields (use the actual installed absolute bridge path):

| Setting | Value |
|---|---|
| Name | Run Selected Target |
| Executable | `C:/Users/YOUR_USER/AppData/Local/cinnabar-kate/CinnabarKateLsp.exe` |
| Arguments | `--run "%{Document:FilePath}"` |
| Working directory | `%{Document:Path}` |
| Save | All Documents |
| Trigger | None |
| Output | Display In Pane |
| Editor command | `cinnabar-run` |

This invokes the already-running Kate workspace's local owner-only Run control. The editor connection queries the actual selected target/profile/platform, asks Crucible for `cinnabar/launchArtifact` with `currentSource:true`, validates the exact ordinary canonical executable and directory/revision/lease, and starts the native Crucible console wrapper in a new visible console. The external tool does not build independently, accept an arbitrary executable path, or run a previous successful image after a failed or dirty build.

Kate may represent CRLF buffers with LF. The bridge tracks actual document versions and UTF-16 changes and substitutes saved disk bytes only after strict line-ending equivalence with the current editor contents. A changed or uncertain document blocks Run; no non-newline edit is treated as saved. The daemon still makes its own exact current-source check.

The console stays open after the application exits. Close it or press its requested key to release the lease. Stop the console before restarting Kate's LSP or closing the workspace. Losing the editor connection during a live console deliberately retains the lease instead of releasing an image that may still be running.

## Workspace configuration

Add another External Tool named **Workspace Configuration** in the Cinnabar category. Use the same installed executable, arguments `--workspace "%{Document:FilePath}"`, Save **None**, Trigger **None**, and Output **Ignore**. This opens a small native Windows configuration dialog showing the real connected daemon's target, profile and platform lists, and whether the selected target is runnable. Apply changes the existing workspace through `cinnabar/configure`; Refresh checks the current connection. It neither parses the manifest independently nor builds another executable. If disconnected, use Kate's built-in **LSP Client > Restart all LSP Servers**, then Refresh. Close any running debug/run session before restarting the daemon.

## Debug Selected Target

Enable Kate's built-in **Debugger** plugin. It uses DAP and has native Breakpoints, Stack, Locals and step controls. Provide a locally installed, compatible 64-bit LLVM `lldb-dap.exe` and CPython runtime (LLVM 23.1.6 with official CPython 3.13.15 x64 embeddable has been verified). For a private LLVM installation, retain `liblldb.dll`, `lldb-server.exe`, `lldb.exe`, `lldb-argdumper.exe`, its LLDB Python package and original notices; keep the Python runtime alongside, not globally in PATH. The adapter runs with process-local Python configuration only.

In Kate's debugger user configuration file (%LOCALAPPDATA%/kate/debugger/dap.json), merge the `cinnabar-lldb` entry from [dap-config-windows.json](dap-config-windows.json), replacing the three @...@ placeholders with absolute local paths. Preserve existing profiles. In the debugger's Settings tab, select **Debug Selected Target**, and put `%{Document:FilePath}` into its Executable field (Kate expands this to the current local source file), or select the project's cinnabar.yaml explicitly. The bridge locates that workspace from the document, not a previous build directory.

Save all documents, select a runnable debug profile through **Workspace Configuration**, set a source breakpoint and invoke Kate's native **Debug > Start Debugging**. Kate's upstream default is Ctrl+Shift+F7; assign F5 to Start Debugging in **Settings > Configure Keyboard Shortcuts** if that is your preference (this does not silently overwrite an existing shortcut). Any unsaved or uncertain editor buffer rejects launch instead of debugging an old binary. The bridge obtains a fresh exact daemon launch lease and matching canonical PDB; it does not build independently. It prevents attach/restart using a stale path and launches the exact LLDB external-console trampoline in a visible Windows console.

The debugger console stays visible after the app exits, retaining native stdout/stderr. Press any key at the end prompt or close that window. The independent console host waits for the real LLDB trampoline and any remaining console clients before reading input; it never pauses or modifies the debuggee. The daemon lease belongs to the actual debug session, not the retained console: after the confirmed inferior exit, another current-source build or Debug can run while the old console remains open. If the debug connection fails after the helper may have started, the lease is retained rather than incorrectly assuming exit. The host's private local owner-only handshake authenticates the exact parent and host PIDs and returns the actual LLDB helper PID; an unconnected host cannot launch an image. Native Kate Locals/Stack and output panes remain available. No synthetic class or array views are added; LLDB reads actual PDB type/member/reference locations. A profile without usable native debug information is not equivalent to a debug build.

The separate Linux workflow remains in [README.md](README.md).

## Direct local verification

Run `python smoke_windows.py <absolute-bridge.exe> <absolute-crucible.exe>` from a terminal. The test opens a temporary interface-only project through the installed compiler's real named pipe, checks hover and a real unsaved CAT1001 diagnostic, and verifies clean shutdown without emitting or executing a test program. This verifies the actual bridge/LSP path; it does not manipulate a live Kate GUI.

`python smoke_windows_run.py <absolute-bridge.exe> <absolute-crucible.exe>` tests the fixed Run control with a non-runnable interface. Add `--visible-run` **only when intentionally running the isolated test consoles**: this uses a temporary constant-return app, verifies actual console exit codes, LF/CRLF current-source launches, dirty/invalid/uncertain refusal and the unchanged last good image. It never uses a user source project.

Kate's documented Windows syntax path is in [the KDE handbook](https://docs.kde.org/stable_kf6/en/kate/katepart/highlight.html). The default user LSP settings path and merge behavior follow [the Kate LSP client implementation](https://invent.kde.org/utilities/kate/-/blob/master/addons/lspclient/lspclientplugin.cpp).

`python smoke_windows_dap.py <bridge.exe> <crucible.exe> <lldb-dap.exe> <python-runtime-dir>` intentionally opens isolated benign debugger consoles. It exercises the real workspace status/selection control, native PDB breakpoint and step, scalar and class member/reference inspection, a fresh lease after exit, dirty and invalid source refusal with unchanged old artifact, and CRLF saved recovery. It also checks that non-runnable selections never start a debug console, an unauthenticated console host fails within its bounded handshake, and the previous retained console survives a new lease and debugger session. Both actual console buffers must contain their end prompts and close on targeted acknowledgement. Add `--provider <matching-clib-provider-directory>` to verify that the debuggee's real native stdout also remains visible alongside the end prompt. It does not open a user project or alter the Kate GUI.
`python smoke_windows_qt_pipe.py <bridge.exe> <crucible.exe>` tests the actual compiler through the same overlapped redirected input pipe mode and fragmented frame writes used by Qt QProcess on Windows. The old bridge stalled after initialize on that transport; the fixed bridge must return resolved class/method/function tokens, hover, workspace status, unsaved diagnostics and recovery. No program is emitted or run. The native Kate GUI was also checked for real type/function colors and Symbol Info.
