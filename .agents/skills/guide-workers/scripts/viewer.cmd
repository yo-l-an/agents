@echo off
rem Double-click to watch the Gemini and Codex workers live. Close this window to stop the viewer.
title Workers viewer
py -3 "%~dp0viewer.py" %*
if errorlevel 1 pause
