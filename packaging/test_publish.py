import hashlib
from pathlib import Path
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest

from scripts.publish import ROOT, runtime_archive


class RuntimeArchiveTests(unittest.TestCase):
    def test_ci_manifest_selects_linux_asset_and_rejects_tampering(self):
        work = ROOT / 'artifacts'
        work.mkdir(exist_ok=True)
        with TemporaryDirectory(dir=work) as directory:
            work = Path(directory)
            asset = work / 'python-runtime-linux-x64.tar.gz'
            asset.write_bytes(b'verified runtime')
            digest = hashlib.sha256(asset.read_bytes()).hexdigest()
            (work / 'SHA256SUMS.txt').write_text(f'{digest}  {asset.name}\n', encoding='ascii')
            args = SimpleNamespace(rid='linux-x64', runtime_dir=work)
            self.assertEqual(runtime_archive(args, work), asset)
            asset.write_bytes(b'corrupt runtime')
            with self.assertRaisesRegex(ValueError, 'Unexpected SHA-256'):
                runtime_archive(args, work)
