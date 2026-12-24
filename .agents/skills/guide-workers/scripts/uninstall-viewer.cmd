@echo off
rem Undoes setup-viewer.cmd: turns the workers viewer off, removes its links from Windows, and deletes the program it built.
rem The workers' records and the pin lists stay. To have the viewer again, run setup-viewer.cmd.
setlocal
set "output=%~dp0..\viewer\bin"
set "links=HKCU\Software\Classes\workers-viewer"
if exist "%output%\workers-viewer.exe" start "" /wait "%output%\workers-viewer.exe" --quit
reg query "%links%" >nul 2>&1 && reg delete "%links%" /f >nul
rem Windows can hold the file for a moment after the program has ended.
for /l %%i in (1,1,5) do if exist "%output%\workers-viewer*.exe" (
    del /q "%output%\workers-viewer*" >nul 2>&1
    if exist "%output%\workers-viewer*.exe" ping -n 2 127.0.0.1 >nul
)
if exist "%output%" rmdir "%output%" 2>nul
set "failed="
if exist "%output%\workers-viewer*.exe" (
    set "failed=1"
    echo Could not delete the program in "%output%". Turn the viewer off from its tray icon, then run this again.
)
reg query "%links%" >nul 2>&1 && (
    set "failed=1"
    echo Could not remove the links in "%links%".
)
if not defined failed echo The workers viewer is uninstalled. You can delete its bookmark.
pause
if defined failed exit /b 1
