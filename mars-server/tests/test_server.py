import io
import json
import logging
import os
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import call, patch

import server


class ServerCommandTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory(dir=Path(__file__).resolve().parent)
        self.addCleanup(directory.cleanup)
        self.workdir = Path(directory.name)

    def test_schema_dump_preserves_server_log_and_keeps_stdout_as_json(self):
        logfile = self.workdir / "server.log"
        logfile.write_text("live server log", encoding="utf-8")
        stdout, stderr = io.StringIO(), io.StringIO()
        schema = [{"module_name": "M\u00e1rs"}]

        def load_modules(_):
            print("module import output")

        with (
            redirect_stdout(stdout),
            redirect_stderr(stderr),
            patch.object(sys, "argv", ["server.py", "--dump-schema"]),
            patch.object(server, "LOG_FILE", logfile),
            patch.object(server, "load_modules", side_effect=load_modules),
            patch.object(server.registry, "generate_schema", return_value=schema),
            patch.object(server, "elevate_privileges") as elevate,
        ):
            server.main()

        elevate.assert_not_called()
        self.assertEqual(json.loads(stdout.getvalue()), schema)
        self.assertIn("module import output", stderr.getvalue())
        self.assertEqual(logfile.read_text(encoding="utf-8"), "live server log")

    def test_run_failure_removes_pid_and_restores_logging(self):
        logfile = self.workdir / "server.log"
        pidfile = self.workdir / "server.pid"
        original_handlers = logging.getLogger().handlers.copy()
        original_level = logging.getLogger().level
        stdout, stderr = io.StringIO(), io.StringIO()
        state = None

        def fail_during_run():
            nonlocal state
            self.assertEqual(pidfile.read_text(encoding="ascii"), str(os.getpid()))
            state = server.app.state
            self.assertIs(state.uvicorn_server, process)
            raise RuntimeError("server stopped unexpectedly")

        with (
            redirect_stdout(stdout),
            redirect_stderr(stderr),
            patch.object(sys, "argv", ["server.py", "--pid-file", str(pidfile)]),
            patch.object(server, "LOG_FILE", logfile),
            patch.object(server, "elevate_privileges"),
            patch.object(server, "load_modules"),
            patch.object(server, "app"),
            patch.object(server.uvicorn, "Server") as server_type,
        ):
            process = server_type.return_value
            process.run.side_effect = fail_during_run
            with self.assertRaisesRegex(RuntimeError, "stopped unexpectedly"):
                server.main()
            self.assertIs(sys.stdout, stdout)
            self.assertIs(sys.stderr, stderr)

        self.assertFalse(pidfile.exists())
        self.assertIsNone(state.uvicorn_server)
        self.assertEqual(logging.getLogger().handlers, original_handlers)
        self.assertEqual(logging.getLogger().level, original_level)
        self.assertIn("Starting MARS server", logfile.read_text(encoding="utf-8"))
        logfile.unlink()

    def test_missing_modules_directory_is_not_created_during_discovery(self):
        with patch.object(server, "CURRENT_DIR", self.workdir):
            server.load_modules([])

        self.assertFalse((self.workdir / "modules").exists())

    def test_invalid_manifest_and_failed_import_do_not_stop_discovery(self):
        modules_dir = self.workdir / "modules"
        for name in ("bad_import", "bad_manifest", "disabled", "good"):
            package = modules_dir / name
            package.mkdir(parents=True)
            (package / "__init__.py").touch()
        (modules_dir / "bad_manifest" / "manifest.json").write_text("[]", encoding="utf-8")

        def import_module(name):
            if name == "modules.bad_import":
                raise ImportError("missing optional module")

        with (
            patch.object(server, "CURRENT_DIR", self.workdir),
            patch.object(server.importlib, "import_module", side_effect=import_module) as importer,
            self.assertLogs("MARS", level="WARNING") as logs,
        ):
            server.load_modules(["disabled"])

        self.assertEqual(importer.call_args_list, [call("modules.bad_import"), call("modules.bad_manifest"), call("modules.good")])
        self.assertIn("Unable to read manifest for bad_manifest", "\n".join(logs.output))
        self.assertIn("Failed to load module modules.bad_import", "\n".join(logs.output))

    def test_failed_windows_elevation_is_not_reported_as_success(self):
        shell = SimpleNamespace(shell32=SimpleNamespace(ShellExecuteW=lambda *args: 5))
        with (
            patch.object(server, "is_admin", return_value=False),
            patch.object(server.platform, "system", return_value="Windows"),
            patch.object(server.ctypes, "windll", shell, create=True),
            self.assertLogs("MARS", level="WARNING"),
        ):
            with self.assertRaisesRegex(OSError, "ShellExecuteW error 5"):
                server.elevate_privileges()


class ShutdownTests(unittest.IsolatedAsyncioTestCase):
    async def test_shutdown_sends_response_before_stopping_the_request_app(self):
        app = server.create_app()
        running = SimpleNamespace(should_exit=False)
        app.state.uvicorn_server = running
        messages = []

        async def receive():
            return {"type": "http.request", "body": b""}

        async def send(message):
            self.assertFalse(running.should_exit)
            messages.append(message)

        await app({
            "type": "http", "method": "POST", "path": "/admin/shutdown",
            "query_string": b"", "headers": [], "client": ("127.0.0.1", 20000),
        }, receive, send)

        self.assertTrue(running.should_exit)
        self.assertEqual(messages[0]["status"], 200)
        self.assertEqual(json.loads(messages[1]["body"]), {"status": "shutting_down"})
