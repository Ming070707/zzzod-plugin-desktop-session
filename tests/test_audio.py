import os
import subprocess
import tempfile
import unittest
from pathlib import Path


class AudioTests(unittest.TestCase):
    def test_mute_policy(self) -> None:
        root = Path(__file__).resolve().parent.parent
        csc = Path(os.environ['SystemRoot']) / 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
        with tempfile.TemporaryDirectory() as temp:
            test = Path(temp) / 'AudioTests.exe'
            subprocess.run([
                str(csc), '/nologo', '/codepage:65001', '/platform:x64', f'/out:{test}',
                str(root / 'desktop_session/native/Audio.cs'), str(root / 'tests/AudioTests.cs'),
            ], check=True, timeout=30)
            subprocess.run([str(test)], check=True, timeout=15)
