import importlib.util
from pathlib import Path
import unittest
spec = importlib.util.spec_from_file_location("verify_audit", Path(__file__).resolve().parents[1] / "verify-audit.py")
v = importlib.util.module_from_spec(spec)
spec.loader.exec_module(v)

class AuditTests(unittest.TestCase):
    def test_empty_projects_fail(self):
        with self.assertRaises(ValueError): v.verify({"projects": []})
    def test_missing_path_fail(self):
        with self.assertRaises(ValueError): v.verify({"projects": [{}]})
    def test_clean(self):
        self.assertEqual(v.verify({"projects":[{"path":"plugin.csproj"}]}), [])
    def test_clean_explicit_framework(self):
        self.assertEqual(v.verify({"projects":[{"path":"plugin.csproj","frameworks":[{"framework":"net10.0"}]}]}), [])
    def test_transitive_advisory(self):
        p = {"id":"package","resolvedVersion":"1.0","vulnerabilities":[{"severity":"High","advisoryurl":"https://github.com/advisories/test"}]}
        self.assertEqual(v.verify({"projects":[{"path":"plugin.csproj","frameworks":[{"transitivePackages":[p]}]}]})[0][:3], ("package","1.0","High"))
