import os
from pathlib import Path
import unittest
from unittest.mock import patch

from Tools.DeviceTools.Scripts.package import toolchain_bin


class ToolchainBinTests(unittest.TestCase):
    def test_uses_active_prefix_to_find_native_bin(self):
        with patch.dict(os.environ, {'MINGW_PREFIX': '/ucrt64'}, clear=True):
            with patch('Tools.DeviceTools.Scripts.package.subprocess.check_output', return_value='C:/msys64/ucrt64\n') as cygpath:
                self.assertEqual(toolchain_bin(), Path('C:/msys64/ucrt64/bin'))
        cygpath.assert_called_once_with(['cygpath', '-w', '/ucrt64'], text=True)

    def test_missing_prefix_fails_before_invoking_cygpath(self):
        with patch.dict(os.environ, {}, clear=True):
            with patch('Tools.DeviceTools.Scripts.package.subprocess.check_output') as cygpath:
                with self.assertRaisesRegex(RuntimeError, 'MINGW_PREFIX is unset'):
                    toolchain_bin()
        cygpath.assert_not_called()
