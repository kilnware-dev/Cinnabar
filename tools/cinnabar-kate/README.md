# Cinnabar for Kate

Cinnabar editing, Run and Debug integration for Kate on Linux (including CachyOS). `.cb` and `.cbi` syntax highlighting is local; diagnostics, hover, completion, definitions, rename and semantic tokens come from Crucible. The ordinary workspace daemon remains responsible for target selection and builds. There is no separate build action, compiler or second workspace daemon.

## Install on Linux

With current Kate (KDE Frameworks 6), Konsole, Python 3, GDB with DAP support, and the current Crucible installed:

```sh
install -Dm644 cinnabar.xml "${XDG_DATA_HOME:-$HOME/.local/share}/org.kde.syntax-highlighting/syntax/cinnabar.xml"
install -Dm644 crucible_lsp.py "$HOME/.local/share/cinnabar-kate/crucible_lsp.py"
install -Dm644 kate_launch.py "$HOME/.local/share/cinnabar-kate/kate_launch.py"
install -Dm755 cinnabar_kate_dap.py "$HOME/.local/share/cinnabar-kate/cinnabar_kate_dap.py"
mkdir -p "$HOME/.local/bin"
ln -s "$HOME/.local/share/cinnabar-kate/cinnabar_kate_dap.py" "$HOME/.local/bin/cinnabar-kate-dap"
```

Ensure `crucible`, `python3`, `gdb` and `cinnabar-kate-dap` are on Kate's PATH. The symlink command deliberately does not overwrite an existing file; the installed script can be updated in place. Restart Kate and enable **Settings > Configure Kate > Plugins > LSP Client**. In the LSP Client settings, open **User Server Settings** and merge the `cinnabar` entry from `lsp-config.json` into your `servers` object (keep other entries). Open a `.cb` file within a project with `cinnabar.yaml`; choose Cinnabar highlighting manually if Kate does not detect it.

### Run Selected Target

Enable the built-in **External Tools** plugin and add one tool with these values:

| Setting | Value |
|---|---|
| Name | Run Selected Target |
| Executable | `konsole` |
| Arguments | `--hold -e python3 "%{ENV:HOME}/.local/share/cinnabar-kate/kate_launch.py" run` |
| Working directory | `%{Document:Path}` |
| Save | All Documents |
| Trigger | None |
| Output | Ignored |
| Editor command | `cinnabar-run` |

Kate saves before invoking the tool. The native Konsole window stays open after the program exits, but the launch lease is released as soon as the program exits. No shell is used to execute the selected program. If preferred, use Kate's existing Terminal panel from the workspace directory instead (save all documents first):

```sh
python3 "$HOME/.local/share/cinnabar-kate/kate_launch.py" status
python3 "$HOME/.local/share/cinnabar-kate/kate_launch.py" select --target app --profile debug
python3 "$HOME/.local/share/cinnabar-kate/kate_launch.py" run -- argument1 argument2
```

The `select` action changes the daemon's existing target/profile/platform rather than starting a new process. `status` reports the current selection and choices. Both Run and Debug use the same selected target. A failed or unsaved build never falls back to a previously built executable. For a failed saved-source build, Run and Debug show the compiler diagnostic code, source file, and line when the daemon supplies them.

### Debug Selected Target (native Kate GDB plugin)

Enable Kate's **GDB** plugin. In its debugger profile configuration, merge the `cinnabar-gdb` entry from `dap-config.json` into your existing `dap` object. Select **Debug Selected Target** under that profile. In the debugger's Executable field, select your project's `cinnabar.yaml` (or any actual source file in that workspace), not `.build/debug/app`. Save all documents, set a source breakpoint, then use Kate's **Debug > Start Debugging**. The guarded DAP adapter obtains a current-source lease via the running editor connection, replaces the launch's program and working directory with the acknowledged exact native artifact, and forwards to GDB's documented `-i dap` interface. Step/Locals/Watch remain native Kate debugger features. No attach or stale in-adapter restart; stop and start a fresh session to debug a changed build.

### Lifecycle

The adapter opens one private control socket per exact workspace in the *existing* Kate LSP bridge. Standard LSP frames are forwarded unchanged; only responses to the bridge's own private request IDs are consumed. It uses `cinnabar/launchArtifact` with `currentSource:true`, checks target/profile/platform, build revision, canonical path and exact numeric lease, and calls `cinnabar/releaseLaunch` only after a normal program exit (or GDB's DAP `exited` event). A canceled tool before launch releases its unused lease; a lost controller after launch is conservatively retained, not silently released. Stop any running program/debugger before restarting Kate's LSP server or closing the workspace. Do not restart the daemon while a program could still be running; a forcible editor/adapter crash or debugger disconnect without an `exited` event may require an explicit restart after confirming the inferior is gone. Kate's native **LSP Client > Restart all LSP Servers** reconnects the editor; no separate reconnect tool.

## Checks

Portable checks (XML/configuration, exact framing, failure/dirty receipt rejection, launch lease lifecycle, native DAP guard):

```sh
python3 -B -m unittest -v test_kate test_launch test_dap
```

Real Linux compiler smoke (does not require Kate GUI):

```sh
python3 -B smoke_linux.py /absolute/path/to/crucible
```

The smoke uses a temporary proof-enabled executable and verifies exact return codes for original and changed source. It rejects unsaved editor text, requires a real CAT1001 saved-source diagnostic from the daemon with no executable or lease, verifies that the last good image is unchanged, and checks that a corrected build runs. A disconnected daemon or unrelated failure cannot satisfy the invalid-source case. For the live KDE test, open a project, verify syntax/hover/completion, invoke Run, edit and save a return value, invoke Run again, then create an invalid edit and confirm no old program launches. Restore valid code, set a breakpoint, use the debugger profile, inspect a local, step, and stop. Confirm the console remains after Run and a second Run succeeds after release. **The portable tests pass on Windows; the real Linux smoke and actual Kate/GDB GUI still require a Linux validation run.**

Primary references: [Kate syntax definitions](https://docs.kde.org/stable_kf6/en/kate/katepart/highlight.html), [LSP Client](https://docs.kde.org/stable_kf6/en/kate/kate/kate-application-plugin-lspclient.html), [External Tools](https://docs.kde.org/stable_kf6/en/kate/kate/kate-application-plugin-external-tools.html), [GDB/DAP plugin](https://docs.kde.org/trunk_kf6/en/kate/kate/kate-application-plugin-gdb.html), and [Konsole options](https://docs.kde.org/stable_kf6/en/konsole/konsole/command-line-options.html).