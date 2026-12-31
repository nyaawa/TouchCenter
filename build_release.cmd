@echo off
rem Double-click wrapper for build_release.ps1 (uses Bypass so no system policy change is needed).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build_release.ps1" %*
if errorlevel 1 (
  echo.
  echo Build failed.
) else (
  echo.
  echo Build finished.
)
pause
