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

**Windows native Debug is not installed yet.** No Linux Konsole/GDB adapter is exposed on Windows. The separate Linux workflow remains in [README.md](README.md).

## Direct local verification

Run `python smoke_windows.py <absolute-bridge.exe> <absolute-crucible.exe>` from a terminal. The test opens a temporary interface-only project through the installed compiler's real named pipe, checks hover and a real unsaved CAT1001 diagnostic, and verifies clean shutdown without emitting or executing a test program. This verifies the actual bridge/LSP path; it does not manipulate a live Kate GUI.

`python smoke_windows_run.py <absolute-bridge.exe> <absolute-crucible.exe>` tests the fixed Run control with a non-runnable interface. Add `--visible-run` **only when intentionally running the isolated test consoles**: this uses a temporary constant-return app, verifies actual console exit codes, LF/CRLF current-source launches, dirty/invalid/uncertain refusal and the unchanged last good image. It never uses a user source project.

Kate's documented Windows syntax path is in [the KDE handbook](https://docs.kde.org/stable_kf6/en/kate/katepart/highlight.html). The default user LSP settings path and merge behavior follow [the Kate LSP client implementation](https://invent.kde.org/utilities/kate/-/blob/master/addons/lspclient/lspclientplugin.cpp).
