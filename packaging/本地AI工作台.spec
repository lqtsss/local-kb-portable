# -*- mode: python ; coding: utf-8 -*-
# 本地 AI 工作台（知识库 × 待办 · 日程）合并版打包脚本
# 用法：pyinstaller "D:\workbench\packaging\本地AI工作台.spec" --distpath "D:\workbench\dist" --workpath "D:\workbench\build"

from PyInstaller.utils.hooks import collect_all, collect_submodules

ROOT = r'D:\workbench'

datas = [(ROOT + r'\web', 'web'), (ROOT + r'\lib', 'lib'), (ROOT + r'\assets', 'assets')]
binaries = []
hiddenimports = [
    'aiosqlite', 'greenlet', 'sqlalchemy.ext.asyncio', 'aiofiles', 'aiohttp',
    'jieba', 'pypdf', 'rank_bm25', 'bs4', 'docx', 'openpyxl', 'PIL', 'yaml',
    'win32com', 'markitdown_no_magika',
]
hiddenimports += collect_submodules('sqlalchemy')
hiddenimports += collect_submodules('kbmod')
hiddenimports += collect_submodules('local_adapters')
_tmp = collect_all('webview')
datas += _tmp[0]; binaries += _tmp[1]; hiddenimports += _tmp[2]

a = Analysis(
    [ROOT + r'\app.py'],
    pathex=[ROOT, ROOT + r'\lib'],
    binaries=binaries,
    datas=datas,
    hiddenimports=hiddenimports,
    hookspath=[],
    hooksconfig={},
    runtime_hooks=[],
    excludes=[],
    noarchive=False,
    optimize=0,
)
pyz = PYZ(a.pure)

exe = EXE(
    pyz,
    a.scripts,
    [],
    exclude_binaries=True,
    name='本地AI工作台',
    debug=False,
    bootloader_ignore_signals=False,
    strip=False,
    upx=True,
    console=False,
    disable_windowed_traceback=False,
    argv_emulation=False,
    target_arch=None,
    codesign_identity=None,
    entitlements_file=None,
    icon=[ROOT + r'\assets\kb.ico'],
)
coll = COLLECT(
    exe,
    a.binaries,
    a.datas,
    strip=False,
    upx=True,
    upx_exclude=[],
    name='本地AI工作台',
)
