import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
import warnings
import zipfile

spec = importlib.util.spec_from_file_location('verify_package', Path(__file__).resolve().parents[1] / 'verify-package.py')
v = importlib.util.module_from_spec(spec)
spec.loader.exec_module(v)


class PackageVerifierTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)
        root = Path(self.tmp.name)
        self.stage = root / 'publish'
        self.stage.mkdir()
        self.archive = root / 'plugin.btcpay'
        self.manifest = root / 'plugin.btcpay.json'
        self.meta = {'Identifier': v.PLUGIN, 'Version': v.VERSION, 'Dependencies': [{'Identifier': 'BTCPayServer', 'Condition': '>=2.5.1'}]}
        self.manifest.write_text(json.dumps(self.meta))
        for n in v.FILES:
            (self.stage / n).write_bytes(('synthetic content: ' + n).encode())
        self.pack()

    def pack(self):
        with zipfile.ZipFile(self.archive, 'w') as z:
            for p in self.stage.iterdir():
                z.write(p, p.name)

    def verify(self):
        return v.verify(self.stage, self.archive, self.manifest)

    def test_fixture_passes(self):
        self.assertEqual(len(self.verify()), 2)

    def test_host_assembly_rejected(self):
        (self.stage / 'BTCPayServer.dll').write_bytes(b'host')
        self.pack()
        with self.assertRaises(ValueError): self.verify()

    def test_duplicate_rejected(self):
        with warnings.catch_warnings(), zipfile.ZipFile(self.archive, 'a') as z:
            warnings.simplefilter('ignore', UserWarning)
            name = next(iter(v.FILES))
            z.write(self.stage / name, name)
        with self.assertRaises(ValueError): self.verify()

    def test_traversal_rejected(self):
        with zipfile.ZipFile(self.archive, 'a') as z: z.writestr('../secret', b'bad')
        with self.assertRaises(ValueError): self.verify()

    def test_mismatched_bytes_rejected(self):
        p = self.stage / next(iter(v.FILES))
        p.write_bytes(b'x' * p.stat().st_size)
        with self.assertRaises(ValueError): self.verify()

    def test_wrong_plugin_rejected(self):
        self.meta['Identifier'] = 'BTCPayServer.Plugins.Triangles'
        self.manifest.write_text(json.dumps(self.meta))
        with self.assertRaises(ValueError): self.verify()

    def test_wrong_version_rejected(self):
        self.meta['Version'] = '9.0.0'
        self.manifest.write_text(json.dumps(self.meta))
        with self.assertRaises(ValueError): self.verify()

    def test_missing_dependency_rejected(self):
        self.meta['Dependencies'] = []
        self.manifest.write_text(json.dumps(self.meta))
        with self.assertRaises(ValueError): self.verify()

    def test_symlink_rejected(self):
        p = self.stage / next(iter(v.FILES))
        q = p.parent.parent / 'target'
        p.rename(q)
        p.symlink_to(q)
        with self.assertRaises(ValueError): self.verify()

    def test_empty_artifact_rejected(self):
        self.archive.write_bytes(b'')
        with self.assertRaises(ValueError): self.verify()


if __name__ == '__main__': unittest.main()
