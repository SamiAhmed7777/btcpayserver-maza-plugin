"""Pure offline assertions for the fail-closed netlink policy."""
import importlib.util
from pathlib import Path
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location('verify_isolation', Path(__file__).resolve().parents[1] / 'verify-isolation.py')
module = importlib.util.module_from_spec(spec)
spec.loader.exec_module(module)

LO = {'ifname': 'lo', 'flags': ['LOOPBACK', 'UP', 'LOWER_UP']}


class IsolationTests(unittest.TestCase):
    def test_only_up_loopback(self):
        self.assertTrue(module.isolated([LO], '', '\n'))

    def test_extra_interface_rejected(self):
        self.assertFalse(module.isolated([LO, {'ifname': 'eth0', 'flags': ['UP']}], '', ''))

    def test_down_loopback_rejected(self):
        self.assertFalse(module.isolated([{'ifname': 'lo', 'flags': ['LOOPBACK']}], '', ''))

    def test_ipv4_default_rejected(self):
        self.assertFalse(module.isolated([LO], 'default dev lo', ''))

    def test_ipv6_default_rejected(self):
        self.assertFalse(module.isolated([LO], '', 'default dev lo'))

    def test_unavailable_netlink_rejected(self):
        with patch.object(module.subprocess, 'check_output', side_effect=OSError):
            self.assertEqual(module.main(), 2)
