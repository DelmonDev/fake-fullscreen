@echo off
REM ══════════════════════════════════════════════════════
REM  Borderless Forcer — PyInstaller build script
REM  Run once from the repo root folder.
REM ══════════════════════════════════════════════════════

echo Installing dependencies...
pip install -r requirements.txt --quiet

echo Building executable...
pyinstaller ^
  --onefile ^
  --windowed ^
  --name "BorderlessForcer" ^
  --icon "icon.ico" ^
  --add-data "icon.ico;." ^
  --hidden-import "win32gui" ^
  --hidden-import "win32con" ^
  --hidden-import "win32api" ^
  --hidden-import "win32process" ^
  --hidden-import "pystray._win32" ^
  borderless_forcer.pyw

echo.
echo Done! Executable at dist\BorderlessForcer.exe
pause
