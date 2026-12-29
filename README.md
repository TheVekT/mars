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

### 1. Recommended Method (Installers)
The easiest way to deploy MARS. The installers automatically register the background daemon as a system service, update system `PATH` variables, and bundle core dependencies like FFmpeg.

- **Windows (`.exe`):** Download `MARS_Setup_v1.0.0.exe` and run it. It will automatically bundle FFmpeg and register the `MarsDaemon` Windows Service.
- **Linux (`.deb`):** Download `mars-remote-system_1.0.0_amd64.deb` and run:
  ```bash
  sudo apt install ./mars-remote-system_1.0.0_amd64.deb
  ```
  This package will automatically resolve and install ffmpeg via apt, set executable permissions, and configure the systemd daemon.

### 2. Manual Setup (Raw Binaries)
For advanced users who prefer standalone binaries without automated installation. Download `MARS_v1.0.0_Windows_Binaries.zip` or `MARS_v1.0.0_Linux_Binaries.tar.gz`.

**Requirements for raw binaries:**
- You must manually execute the daemon executable with Administrator/Root privileges.
- On Linux, extract the `tar.gz` with a tool that preserves executable permissions.
- You must manually install ffmpeg and ensure it is available in your system's PATH for both the server machine and the client machine.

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

The installer input is `artifacts/publish/<rid>/`; the ZIP or tar.gz is written beside it. Move or remove the previous staging directory before republishing that RID. The package preserves the previous top-level executable names and `mars-server`/`python-runtime` paths. Point the Inno Setup draft at `artifacts/publish/win-x64/` and stage `artifacts/publish/linux-x64/` for the nFPM draft. The GitHub Actions workflow tests and uploads both native archives, but does not publish a GitHub release or build service installers.

### Updating later

The staging directory is the input for a future updater, not a place to run a persistent installation. Publish does not include local modules, config, logs, or cached Python bytecode from the working tree. Keep the application identity and version scheme stable before producing the first Velopack release. Installing updates will also need service stop/restart, migration of existing modules and logs out of the versioned application directory, and isolation of module dependencies from the bundled Python runtime. Velopack feeds, package signing, and delta packages are not implemented here.

## License
This project is licensed under the MIT License; see [LICENSE](LICENSE).
