# Cinnabar for Kate

Small integration for Kate on Linux (including CachyOS): `.cb` and `.cbi` syntax highlighting and standard LSP through the existing Crucible workspace daemon. No separate compiler, build button, or extra Python dependencies.

## Install

From this directory, with `kate`, `python3`, and `crucible` installed and on your PATH:

```sh
install -Dm644 cinnabar.xml "${XDG_DATA_HOME:-$HOME/.local/share}/org.kde.syntax-highlighting/syntax/cinnabar.xml"
install -Dm644 crucible_lsp.py "$HOME/.local/share/cinnabar-kate/crucible_lsp.py"
```

Restart Kate; enable **Settings → Configure Kate → Plugins → LSP Client**. In the LSP Client settings, open **User Server Settings** and merge the `cinnabar` entry from `lsp-config.json` into your `servers` object (keep other server entries). It uses the current Kate KDE Frameworks 6 configuration layout. Open a `.cb` file within a project with `cinnabar.yaml`; choose Cinnabar highlighting manually if Kate does not detect it.

The bridge starts the ordinary Crucible workspace process for the exact manifest found by Kate, leaving its automatic build behavior unchanged, and forwards standard LSP frames over the process's existing private Unix socket. It does not choose a different target or silently reuse another process. Crucible's default target/profile/platform apply. Diagnostics, hover, completion, definitions, rename and semantic tokens are provided by Crucible where supported by Kate; syntax highlighting is local. Compiler messages go to stderr, not the LSP channel. Restart the server from Kate's LSP Client menu to reconnect. No debugger integration in this initial version.

## Checks

```sh
python3 -B test_kate.py
```

The portable tests validate XML structure, configuration, initialization framing, exact workspace resolution and byte-for-byte two-way relay. Actual Linux Kate installation and live daemon interoperability still need verification on a Linux system.

KDE documentation: [syntax definitions](https://docs.kde.org/stable_kf6/en/kate/katepart/highlight.html), [LSP Client configuration](https://docs.kde.org/stable_kf6/en/kate/kate/kate-application-plugin-lspclient.html).