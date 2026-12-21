@echo off
setlocal
cd /d "%~dp0"

echo ============================================
echo   Moodle AI Studio - Starting Server...
echo   URL: http://localhost:5080
echo   Press Ctrl+C in this window to stop.
echo ============================================
echo.

start "" /b cmd /c "timeout /t 3 /nobreak >nul && start http://localhost:5080"
dotnet run

echo.
echo Server stopped.
pause
