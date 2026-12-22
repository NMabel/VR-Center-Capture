"""Package the Release build and the game apps with explicit file allowlists."""
import argparse
from pathlib import Path
from zipfile import ZipFile, ZIP_DEFLATED

root = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--build-dir', type=Path, default=Path('bin/Release/net8.0-windows10.0.19041.0'))
release = root / parser.parse_args().build_dir
out = root / 'dist'
out.mkdir(exist_ok=True)
lua = root / 'csp/VRMirrorCenterShot'
apps = {'apps/lua/VRMirrorCenterShot/'+n: lua/n for n in
        ('manifest.ini','VRMirrorCenterShot.lua','VmtCamera.lua')}
apps['apps/python/VMT_Camera/VMT_Camera.py'] = root/'csp/python/VMT_Camera/VMT_Camera.py'
desktop = {n: release/n for n in (
    'VRMirrorTools.dll','VRMirrorTools.deps.json','VRMirrorTools.runtimeconfig.json',
    'VMTOpenXRLayer.dll','LICENSE-OpenXR.txt','Start OpenXR.bat','OpenXR/VMT.json',
    'GameCaptureHook.dll','VMTHook.dll','openvr_api.dll','LICENSE-openvr.txt',
    'Microsoft.Windows.SDK.NET.dll','WinRT.Runtime.dll','SharpDX.dll',
    'SharpDX.Direct3D11.dll','SharpDX.D3DCompiler.dll','SharpDX.DXGI.dll',
    'SharpDX.Mathematics.dll')}
desktop.update({'AC-Setup.md':lua/'README.md','README.md':root/'README.md','CHANGELOG.md':root/'CHANGELOG.md',
                'Set-CspCenterShotEnabled.ps1':root/'tools/Set-CspCenterShotEnabled.ps1',
                'Start VMT.bat':b'@echo off\r\ncd /d "%~dp0"\r\ndotnet VRMirrorTools.dll %*\r\nif errorlevel 1 pause\r\n'})
for name, files in [('VMT-AC-ContentManager',apps),('VMT-Windows',desktop)]:
    target=out/(name+'.zip')
    with ZipFile(target,'w',ZIP_DEFLATED) as z:
        for n,f in files.items():
            z.writestr(n,f if isinstance(f,bytes) else f.read_bytes())
    with ZipFile(target) as z:
        assert z.testzip() is None and set(z.namelist())==set(files)
        for n,f in files.items():
            assert z.read(n)==(f if isinstance(f,bytes) else f.read_bytes())
    print(target,len(files),target.stat().st_size)
