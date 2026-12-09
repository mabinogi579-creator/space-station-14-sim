@echo off
cd /d "%~dp0"
echo Getting the latest saved work from GitHub...
echo.
git status --short > "%TEMP%\ss14status.txt"
for %%A in ("%TEMP%\ss14status.txt") do if %%~zA gtr 0 (
  echo You have unsaved changes on this computer:
  type "%TEMP%\ss14status.txt"
  echo.
  echo Run save.bat first, then run this again.
  pause
  exit /b 1
)
git pull
git submodule update --init --recursive
echo.
echo Done. If you see an error above, send it to me.
pause
