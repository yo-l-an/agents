@echo off
rem Run once on a computer, and again after a change to a .cs file or after moving the repo: builds the workers viewer with
rem the compiler Windows ships, registers its links, and opens the start page, the file to bookmark: start.html
rem Options: --port N, --gemini-db PATH, --usage (shows the usage bar). See the README.
setlocal
set "root=%~dp0."
set "source=%root%\src"
set "output=%root%\bin"
set "compiler=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%output%" mkdir "%output%"
if exist "%output%\workers-viewer.exe" start "" /wait "%output%\workers-viewer.exe" %* --quit
"%compiler%" /nologo /target:winexe /platform:x86 /optimize+ /win32icon:"%source%\tray\icon-dark.ico" /out:"%output%\workers-viewer.exe" /recurse:"%source%\*.cs"
if errorlevel 1 (
    pause
    exit /b 1
)
copy /y "%source%\app.config" "%output%\workers-viewer.exe.config" >nul
start "" /wait "%output%\workers-viewer.exe" %* --install
start "" "%root%\start.html"
