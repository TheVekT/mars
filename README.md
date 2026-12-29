# MARS (Modular API Remote System)

MARS is a cross-platform, highly extensible remote administration and system monitoring framework. It features a self-contained core architecture powered by a Python backend and a dynamic C# Avalonia-based client interface.

Unlike traditional monolithic remote administration tools, MARS uses a "Convention over Configuration" modular approach. The server core acts as a routing and module-loading engine, allowing administrators to easily add or remove Python-based modules without recompiling the application. The C# client dynamically generates its UI based on the JSON schemas provided by the active modules on the server.

## Platform Compatibility

- **Windows:** Windows 10, Windows 11 (x64)
- **Linux:** Debian and Ubuntu-based distributions (amd64)

## Dependencies & Architecture

Native MARS packages include self-contained .NET applications and a portable Python environment. They do not require a system installation of .NET or Python.

### Modular Dependencies
While the core requires no external dependencies, specific hardware-interacting modules may rely on system-level tools:
- **FFmpeg:** Highly recommended. Required by the `remote_control` module for capturing and encoding h.264 video streams, and required by the Client to decode the incoming stream.
- **xclip / xsel / wl-clipboard:** Required on Linux for the `clipboard_sync` module.

*Note: The official installers automatically handle FFmpeg. Linux-specific clipboard tools (xclip/xsel/wl-clipboard) must be installed manually if the clipboard synchronization module is used.*

## Installation

You can download the latest release from the [Releases](../../releases) page.

- **Windows (`.msi`):** Install the x64 Velopack MSI as an administrator. It installs for all users in Program Files, registers the `MarsDaemon` service and adds a Start Menu shortcut and `mars` to the system `PATH`. FFmpeg and FFplay are bundled. Open a new terminal after install to pick up `PATH`.
- **Linux (`.deb`):** Install the amd64 package using `sudo apt install ./mars_<version>_amd64.deb` (replace `<version>` with the release version). It installs to `/opt/mars`, pulls in FFmpeg and registers `marsdaemon.service`.

Server state (configuration, logs, user modules and Python packages) lives in `%ProgramData%\MARS` on Windows and `/var/lib/mars` on Linux. Updates preserve that state. User modules and packages are loaded by the system service, so do not grant ordinary users write access to those directories. On Linux, read the protected server log with `sudo tail -f /var/lib/mars/logs/server.log`.

**Migrating from Inno Setup:** Before uninstalling the old Windows package, stop `MarsDaemon` and back up the old `mars-server\modules` folder, logs, and daemon `server.conf` (under the old service account's `LocalAppData\MarsApp`). The legacy uninstaller deletes its application directory. Install the MSI, then restore any missing data into the new system state directory as administrator, with the service stopped. Do not run the legacy uninstaller after installing the MSI: both manage the same service name.

**Migrating from the old `mars-remote-system` Debian package:** Back up the legacy configuration, modules, and logs before removing the old package; its removal script deletes `/opt/mars`. Remove it before installing `mars`, then stop `marsdaemon.service` while restoring missing data into `/var/lib/mars` as root. Do not install both packages together.

**Updating:** The desktop checks for updates at startup and every five minutes unless disabled in Settings. Select the version in the header to install it. Windows requests UAC and closes the desktop app before replacing files; reopen it from the Start Menu afterward. Linux requests administrator approval through `pkexec` when a desktop authentication agent is available. On either platform, the CLI can check and show status without elevation; apply from an elevated terminal or with `sudo`:

```text
mars --check-update
mars --apply-update 1.2.3
mars --update-status
```

Only installed MSI and Debian builds support automatic updates. For portable development builds, stage a fresh copy instead.

## MARS Hub (Module Marketplace)

MARS features an official [Module Marketplace (MARS Hub)](https://github.com/TheVekT/mars-hub) where you can discover and install additional modules to extend the system's capabilities.

- **Direct Installation:** Browse and install modules directly from the MARS UI. Module upgrades stage the new files before replacing the installed version.
- **Contribute:** Add your own Python-based modules to the marketplace to share with others. The server checks declared package versions and environment markers before invoking pip.

## Development

Use the .NET 8 SDK and Python 3.12. Building and testing does not require either portable runtime archive. .NET builds go to each project's `bin/` directory rather than one shared output folder.

```sh
dotnet build MARS.sln
dotnet test MARS.sln
cd mars-server
python -m pip install -r requirements.txt
python -m unittest discover -s tests -v
```

`Mars.UI` and `Mars.CLI` manage the local `Mars.Daemon` through shared IPC contracts in `Mars.Shared`. Status and stop requests remain available during module installation. If another command returns a busy response, retry it after the current operation finishes. The daemon marks the Python server as running only after it binds its listening socket. Run the daemon from a native package when developing UI/CLI features that require a live server.

The `[Server.Params]` section in `server.conf` stores a JSON array of Python arguments. Legacy command-line entries are still accepted and are converted on the next edit. Update server settings through the UI or CLI so that values such as passwords containing spaces remain single arguments.

## Native packages

Build on the x64 OS you are targeting. Each command publishes the UI, CLI, and daemon separately, combines them into one package, and runs CLI and Python schema smoke tests using the packaged binaries and runtime.

**Windows (PowerShell):**

```powershell
python .\scripts\publish.py win-x64 --version 1.0.0 --download-runtime
```

**Linux (Bash):**

```bash
python3.12 scripts/publish.py linux-x64 --version 1.0.0 --download-runtime
```

For an offline runtime input, put the matching asset from [v1.0.0](../../releases/tag/v1.0.0) at `python-runtime/win64.zip` or `python-runtime/linux.tar.gz` and omit `--download-runtime`. The script verifies the archive against its pinned SHA-256. Restoring .NET dependencies still requires a NuGet cache or feed.

The installer input is `artifacts/publish/<rid>/`; the ZIP or tar.gz is written beside it unless `--stage-only` is passed. Move or remove the previous staging directory before republishing that RID. Publishes never include local modules, configuration, logs, or Python bytecode caches.

GitHub Actions publishes the reusable Python 3.12 archives to the `runtime-py3.12` prerelease. Publish or refresh that prerelease before tagging an app release. Pushing a `vMAJOR.MINOR.PATCH` tag builds and smoke-tests both native installers before publishing them together with Velopack feeds and `SHA256SUMS.txt`. Windows deltas are produced when a prior Velopack release exists; the first release has only a full update package. Checksums verify downloaded bytes; they are not code signatures.

## License
This project is licensed under the MIT License; see [LICENSE](LICENSE).
