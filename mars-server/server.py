import argparse
import ast
import codecs
import ctypes
import importlib
import importlib.metadata
import json
import logging
import shutil
import os
import platform
import subprocess
import sys
import tempfile
import threading
from contextlib import asynccontextmanager, contextmanager, redirect_stderr, redirect_stdout
from pathlib import Path
from types import ModuleType

sys.dont_write_bytecode = True
CURRENT_DIR = os.path.dirname(os.path.abspath(__file__))
if CURRENT_DIR not in sys.path:
    sys.path.insert(0, CURRENT_DIR)

import uvicorn
from fastapi import BackgroundTasks, Depends, FastAPI, HTTPException, Request
from fastapi.middleware.cors import CORSMiddleware

try:
    from packaging.requirements import InvalidRequirement, Requirement
    from packaging.utils import canonicalize_name
    from packaging.version import InvalidVersion
except ModuleNotFoundError as exc:
    if exc.name != "packaging":
        raise
    # The pinned Linux runtime only ships pip's vendored copy.
    from pip._vendor.packaging.requirements import InvalidRequirement, Requirement
    from pip._vendor.packaging.utils import canonicalize_name
    from pip._vendor.packaging.version import InvalidVersion

from mars.core.http.security import verify_auth_token
from mars.core.http.registry import registry
from mars.core.websocket.registry import ws_registry

logger = logging.getLogger("MARS")


class StreamToLogger:
    def __init__(self, name, level, fallback_stream):
        self.logger = logging.getLogger(name)
        self.level = level
        self.fallback_stream = fallback_stream
        self._state = threading.local()

    def write(self, text):
        if getattr(self._state, "logging", False):
            self.fallback_stream.write(text)
            self.fallback_stream.flush()
            return len(text)

        self._state.logging = True
        try:
            for line in text.splitlines():
                if line.strip():
                    self.logger.log(self.level, line.rstrip())
        finally:
            self._state.logging = False
        return len(text)

    def flush(self):
        self.fallback_stream.flush()


def _console_stream(stream):
    if sys.platform == "win32" and hasattr(stream, "buffer"):
        # Keep UTF-8 output without taking ownership of the original stream's buffer.
        return codecs.getwriter("utf-8")(stream.buffer, errors="replace")
    return stream


@contextmanager
def setup_logging(*, schema_only=False, log_file=None):
    """Scope the server's logging and reserve stdout for JSON in schema mode."""
    stdout = _console_stream(sys.stdout)
    stderr = _console_stream(sys.stderr)
    formatter = logging.Formatter("%(asctime)s [%(levelname)s] %(message)s", datefmt="%Y-%m-%d %H:%M:%S")
    handlers = [logging.StreamHandler(stderr if schema_only else stdout)]
    if not schema_only:
        handlers.append(logging.FileHandler(log_file, encoding="utf-8"))

    root = logging.getLogger()
    previous_level = root.level
    try:
        root.setLevel(logging.INFO)
        for handler in handlers:
            handler.setFormatter(formatter)
            root.addHandler(handler)
        with redirect_stdout(StreamToLogger("STDOUT", logging.INFO, stderr if schema_only else stdout)):
            with redirect_stderr(StreamToLogger("STDERR", logging.ERROR, stderr)):
                yield
    finally:
        for handler in handlers:
            root.removeHandler(handler)
            handler.close()
        root.setLevel(previous_level)


@asynccontextmanager
async def lifespan(app):
    logger.info("MARS application startup complete.")
    try:
        yield
    finally:
        logger.info("MARS server is shutting down.")

def is_admin() -> bool:
    """Return True when the current process has administrator privileges."""
    try:
        if platform.system() == "Windows":
            return ctypes.windll.shell32.IsUserAnAdmin() != 0
        else:
            return os.geteuid() == 0
    except Exception:
        return False

def _requirement_is_installed(requirement: Requirement, checked: set) -> bool:
    if requirement.url is not None:
        # A matching name and version do not establish the requested source.
        return False
    try:
        dist = importlib.metadata.distribution(requirement.name)
        if requirement.specifier and not requirement.specifier.contains(dist.version, prereleases=True):
            return False
    except (importlib.metadata.PackageNotFoundError, InvalidVersion, TypeError):
        return False

    if not requirement.extras:
        return True
    extras = frozenset(map(canonicalize_name, requirement.extras))
    key = (canonicalize_name(requirement.name), extras)
    if key in checked:
        return True
    checked.add(key)
    if not extras.issubset(map(canonicalize_name, dist.metadata.get_all("Provides-Extra") or ())):
        return False

    for raw in dist.requires or ():
        try:
            dependency = Requirement(raw)
        except InvalidRequirement:
            return False
        if dependency.marker is None or any(
            dependency.marker.evaluate({"extra": extra}) for extra in extras | {""}
        ):
            if not _requirement_is_installed(dependency, checked):
                return False
    return True


def install_module_dependencies(module_dir: Path, site_packages: Path, runtime_dir: Path):
    """Install dependencies declared anywhere inside a module package."""
    requirements = set()
    for root, _, files in os.walk(module_dir):
        for fn in files:
            if not fn.endswith(".py"):
                continue
            fp = os.path.join(root, fn)
            try:
                with open(fp, "r", encoding="utf-8") as f:
                    tree = ast.parse(f.read(), filename=fp)
            except Exception as e:
                logger.debug(f"Failed to parse {fp}: {e}")
                continue
            for node in ast.walk(tree):
                if isinstance(node, ast.Assign):
                    for target in node.targets:
                        if isinstance(target, ast.Name) and target.id == "__requirements__":
                            if isinstance(node.value, ast.List):
                                for elt in node.value.elts:
                                    if isinstance(elt, ast.Constant) and isinstance(elt.value, str):
                                        requirements.add(elt.value)
    for req in sorted(requirements):
        try:
            requirement = Requirement(req)
        except InvalidRequirement as exc:
            logger.error("Invalid module requirement %r: %s", req, exc)
            continue
        if requirement.marker is not None and not requirement.marker.evaluate({"extra": ""}):
            continue
        if _requirement_is_installed(requirement, set()):
            continue
        logger.info(f"Installing unsatisfied requirement '{req}'...")
        try:
            with tempfile.TemporaryDirectory(dir=runtime_dir) as scratch:
                report = Path(scratch) / "pip-report.json"
                env = {**os.environ, "PIP_CONFIG_FILE": os.devnull, "TMPDIR": scratch, "TEMP": scratch, "TMP": scratch}
                subprocess.check_call(
                    [sys.executable, "-I", "-B", "-m", "pip", "--isolated", "install", "--target", str(site_packages),
                     "--upgrade", "--no-cache-dir", "--disable-pip-version-check", "--no-input", "--quiet",
                     "--report", str(report), "--", req],
                    cwd=scratch, env=env, stdout=subprocess.DEVNULL,
                )
                installed = {canonicalize_name(item["metadata"]["name"]): item["metadata"]["version"]
                             for item in json.loads(report.read_text(encoding="utf-8"))["install"]}
                # pip replaces import directories by name, but leaves differently named older metadata.
                for entry in site_packages.glob("*.dist-info"):
                    name, separator, version = entry.stem.rpartition("-")
                    name = canonicalize_name(name)
                    if separator and name in installed and version != installed[name]:
                        shutil.rmtree(entry)
                importlib.invalidate_caches()
            logger.info(f"Library '{req}' installed successfully.")
        except Exception as e:
            logger.error(f"Failed to install '{req}': {e}")

def load_modules(disabled_modules: list, *, data_dir=None, managed=False, install_dependencies=False):
    """Load built-ins first, then installed modules without shadowing built-ins."""
    app_dir = Path(CURRENT_DIR)
    roots = [app_dir / "builtin-modules"]
    if data_dir is not None:
        roots.append(data_dir / "modules")
        packages = str(data_dir / "site-packages")
        # Never let module dependencies override the app's bundled runtime packages.
        if packages not in sys.path:
            sys.path.append(packages)
    if not managed:
        roots.append(app_dir / "modules")
    roots = [root for root in roots if root.is_dir()]
    if not roots:
        return

    namespace = ModuleType("modules")
    namespace.__path__ = list(map(str, roots))
    sys.modules["modules"] = namespace
    disabled = {name.casefold() for name in disabled_modules}
    seen = set()
    enabled = []
    for root in roots:
        for module_path in sorted(root.iterdir(), key=lambda path: (path.name.casefold(), path.name)):
            item = module_path.name
            key = item.casefold()
            if not module_path.is_dir() or item.startswith("__") or not (module_path / "__init__.py").is_file():
                continue
            if key in seen:
                continue
            seen.add(key)
            if key in disabled:
                logger.info("Skipping disabled module: %s", item)
                continue
            enabled.append(module_path)

    if install_dependencies:
        for module_path in enabled:
            install_module_dependencies(module_path, data_dir / "site-packages", data_dir / "runtime")

    for module_path in enabled:
        item = module_path.name
        try:
            manifest = json.loads((module_path / "manifest.json").read_text(encoding="utf-8"))
            if not isinstance(manifest, dict):
                raise ValueError("expected a JSON object")
            logger.info("Found module: %s v%s", manifest.get("name", item), manifest.get("version", "1.0"))
        except FileNotFoundError:
            pass
        except (OSError, ValueError) as error:
            logger.warning("Unable to read manifest for %s: %s", item, error)

        module_name = f"modules.{item}"
        try:
            importlib.import_module(module_name)
            logger.info("Module loaded successfully: %s", module_name)
        except Exception:
            logger.exception("Failed to load module %s", module_name)

def create_app(auth_token: str = "") -> FastAPI:
    app = FastAPI(title="MARS Server API", version="1.0.0", lifespan=lifespan)
    app.state.auth_token = auth_token
    app.state.uvicorn_server = None
    app.add_middleware(
        CORSMiddleware,
        allow_origins=["*"],
        allow_credentials=True,
        allow_methods=["*"],
        allow_headers=["*"],
    )
    app.include_router(registry.router, prefix="/api/v1")
    app.include_router(ws_registry.router, prefix="/ws/v1")

    @app.get("/api/v1/auth", tags=["Core System"], dependencies=[Depends(verify_auth_token)])
    async def authenticate():
        """Validate the X-MARS-Auth header."""
        return {"status": "success", "message": "Authenticated"}

    @app.get("/api/v1/schema", tags=["Core System"])
    async def get_ui_schema():
        """Return the generated UI schema."""
        return {"status": "success", "schema": registry.generate_schema()}

    @app.get("/api/v1/ws_schema", tags=["Core System"])
    async def get_ws_schema():
        """Return the websocket capabilities schema."""
        return {"status": "success", "schema": ws_registry.generate_schema()}

    @app.post("/admin/shutdown", include_in_schema=False)
    async def admin_shutdown(request: Request, background_tasks: BackgroundTasks):
        """Gracefully stop the server. Accepts requests from localhost only."""
        client_host = request.client.host if request.client else ""
        if client_host not in ("127.0.0.1", "::1", "localhost"):
            raise HTTPException(status_code=403, detail="Forbidden")

        logger.info("[Admin] Shutdown request received from localhost.")
        running_server = request.app.state.uvicorn_server
        if running_server is not None:
            async def stop_server():
                running_server.should_exit = True

            background_tasks.add_task(stop_server)
        return {"status": "shutting_down"}

    return app


app = create_app()


class _PidFileServer(uvicorn.Server):
    def __init__(self, config: uvicorn.Config, pid_path: Path):
        super().__init__(config)
        self.pid_path = pid_path

    async def startup(self, sockets=None):
        await super().startup(sockets=sockets)
        if self.started and not self.should_exit:
            try:
                # Write in place to retain the ACL on the Windows launcher's file.
                self.pid_path.write_text(f"{os.getpid()}\n", encoding="ascii", newline="\n")
            except OSError:
                await self.shutdown(sockets=sockets)
                raise


def main():
    """Run the server CLI entry point."""
    parser = argparse.ArgumentParser(description="MARS Server Daemon")
    parser.add_argument("--host", type=str, default="0.0.0.0", help="IP address to bind the server")
    parser.add_argument("--port", type=int, default=8000, help="Port to bind the server")
    parser.add_argument("--dump-schema", action="store_true", help="Print JSON schema of all modules to stdout and exit")
    parser.add_argument("--disabled-modules", nargs="*", default=[], help="List of modules to disable")
    parser.add_argument("--password", type=str, default="", help="Password (API Key) for client connection")
    parser.add_argument("--data-dir", type=Path, default=Path.cwd() / ".mars-data", help="Persistent data directory")
    parser.add_argument("--pid-file", type=Path, help="Path to save the PID file")
    parser.add_argument("--managed", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args()

    if args.managed and not is_admin():
        parser.error("The daemon's managed Python runtime requires elevated privileges.")
    data_dir = args.data_dir.resolve()
    log_file = data_dir / "logs" / "server.log"
    if not args.managed and not args.dump_schema:
        for name in ("modules", "site-packages", "logs", "runtime"):
            (data_dir / name).mkdir(parents=True, exist_ok=True)

    stdout = sys.stdout
    with setup_logging(schema_only=args.dump_schema, log_file=log_file):
        load_modules(args.disabled_modules, data_dir=data_dir, managed=args.managed, install_dependencies=not args.dump_schema)

        if args.dump_schema:
            print(json.dumps(registry.generate_schema()), file=stdout, flush=True)
            return

        global app
        app = create_app(auth_token=args.password)
        config = uvicorn.Config(app, host=args.host, port=args.port, log_config=None, ws_ping_interval=None, ws_ping_timeout=None)
        pid_path = args.pid_file or data_dir / "runtime" / "server.pid"
        running_server = _PidFileServer(config, pid_path)
        logger.info("Starting MARS server on %s:%s", args.host, args.port)
        if args.disabled_modules:
            logger.info("Disabled modules: %s", ", ".join(args.disabled_modules))

        app.state.uvicorn_server = running_server
        try:
            running_server.run()
        finally:
            app.state.uvicorn_server = None
            try:
                pid_path.unlink(missing_ok=True)
            except OSError:
                logger.exception("Unable to remove PID file %s", pid_path)


if __name__ == "__main__":
    main()