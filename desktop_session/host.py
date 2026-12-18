import hashlib
import os
import subprocess
import tempfile
from pathlib import Path


def build_host(data: Path) -> Path:
    """只编译随插件提供的源文件。版本变化时使用新文件名。"""
    native = Path(__file__).parent / 'native'
    sources = [native / 'Session.cs', native / 'Dashboard.cs', native / 'Audio.cs', native / 'Workspace.cs', native / 'GameRelay.cs']
    compiler = Path(os.environ['SystemRoot']) / 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
    if not compiler.is_file():
        raise RuntimeError('需要 64 位 Windows 的 .NET Framework 4.x 编译器。')
    digest = hashlib.sha256()
    for src in sources:
        digest.update(src.read_bytes())
    target = data / f'DesktopSession-{digest.hexdigest()[:16]}.exe'
    if target.is_file():
        return target
    data.mkdir(exist_ok=True, parents=True)
    with tempfile.TemporaryDirectory(dir=data) as temp:
        output = Path(temp) / 'DesktopSession.exe'
        result = subprocess.run(
            [str(compiler), '/nologo', '/codepage:65001', '/target:winexe', '/platform:x64',
             '/optimize+', '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll',
             '/r:Microsoft.CSharp.dll', f'/out:{output}', *map(str, sources)],
            cwd=temp, capture_output=True, timeout=30, creationflags=subprocess.CREATE_NO_WINDOW,
        )
        if result.returncode:
            detail = (result.stdout + result.stderr).decode('mbcs', errors='replace')
            raise RuntimeError('编译桌面分身失败\n' + detail[:500])
        try:
            output.rename(target)
        except FileExistsError:
            pass
    return target
