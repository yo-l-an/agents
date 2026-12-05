# Rebuilds the gemini-workers setup on Windows. Safe to re-run: each step skips what is
# already in place, and every settings file it changes is backed up first.
#   powershell -ExecutionPolicy Bypass -File "<this skill>\setup\setup.ps1" [-Version v0.1.1] [-InstallDir <folder>]
# The install folder defaults to the one Claude Code already runs, else ~\tools\antigravity-mcp.
# With the Claude desktop app, run it from Claude Code inside the app (SETUP.md, "Packaged Claude app").
param(
    [string]$Version = "v0.1.1",
    [string]$InstallDir = ""
)
$ErrorActionPreference = "Stop"
$here = $PSScriptRoot
# agy's background update check flashes a console window when a windowless process starts agy (the broker
# does). The agy the broker starts skips it, through the MCP registration below; agy run by hand still updates.
$noUpdate = "AGY_CLI_DISABLE_AUTO_UPDATE=true"
$env:AGY_CLI_DISABLE_AUTO_UPDATE = "true"  # for a broker this script starts

function Write-Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }

Write-Step "Prerequisites"
if (-not (Get-Command agy -ErrorAction SilentlyContinue)) { throw "agy not found. Install it: irm https://antigravity.google/cli/install.ps1 | iex, then run agy once to sign in." }
if (-not (Get-Command git -ErrorAction SilentlyContinue)) { throw "git not found." }
if (-not (Get-Command claude -ErrorAction SilentlyContinue)) { throw "claude CLI not found." }
$python = (py -0p) | ForEach-Object {
    if ($_ -match '-V:(\d+)\.(\d+)\S*\s+\*?\s*(\S.+)$' -and ([int]$Matches[1] -gt 3 -or [int]$Matches[2] -ge 11)) {
        [pscustomobject]@{ Minor = [int]$Matches[2]; Path = $Matches[3].Trim() }
    }
} | Sort-Object Minor -Descending | Select-Object -First 1 -ExpandProperty Path
if (-not $python) { throw "Python 3.11+ not found (py -0p). Install it from python.org." }
Write-Host "agy $(agy --version), python $python"
if (-not $InstallDir) { $InstallDir = Split-Path (& $python (Join-Path (Split-Path $here) "scripts\broker.py") server) }
$InstallDir = [IO.Path]::GetFullPath($InstallDir)

Write-Step "antigravity-mcp $Version in $InstallDir"
if (Test-Path "$InstallDir\server.py") {
    Write-Host "already installed: $(& $python "$InstallDir\server.py" --version)"
} else {
    New-Item -ItemType Directory -Force (Split-Path $InstallDir) | Out-Null
    git -c advice.detachedHead=false clone --depth 1 --branch $Version https://github.com/houyhlouis/antigravity-mcp.git $InstallDir
}

Write-Step "agy permission rules (all commands allowed, dangerous ones hard-denied)"
# agy on Windows writes the home folder as /Users/<name> in its path rules.
$homeRule = "/Users/$env:USERNAME"
& $python "$here\merge.py" agy (Join-Path $HOME ".gemini\antigravity-cli\settings.json") "$here\agy-permissions.json" $homeRule

Write-Step "Server config (approval_relay) with owner-only permissions"
$cfgDir = "$env:APPDATA\AntigravityMCP"
$cfg = "$cfgDir\config.toml"
New-Item -ItemType Directory -Force $cfgDir | Out-Null
$wanted = [IO.File]::ReadAllText("$here\antigravity-mcp.config.toml")
$changed = -not (Test-Path $cfg) -or ([IO.File]::ReadAllText($cfg) -ne $wanted)
if ($changed) { [IO.File]::WriteAllText($cfg, $wanted, (New-Object Text.UTF8Encoding $false)) }
$me = [Security.Principal.WindowsIdentity]::GetCurrent().Name
foreach ($p in @($cfgDir, $cfg)) {
    $inherit = if ($p -eq $cfgDir) { "(OI)(CI)" } else { "" }
    icacls $p /inheritance:r /grant:r "${me}:$inherit(F)" "*S-1-5-18:$inherit(F)" "*S-1-5-32-544:$inherit(F)" | Out-Null
}
# Restarting the broker closes live worker sessions, so only do it when the config changed.
if ($changed) { Write-Host "config changed: restarting broker"; & $python "$InstallDir\server.py" stop | Out-Null }
$doctor = & $python "$InstallDir\server.py" doctor
$doctor | Select-String 'signed_in|acp_available|findings|^ok ='
# doctor does not show it: read it from the broker Claude Code uses here.
Write-Host "approval_relay = $((& $python "$InstallDir\server.py" call agy_status | ConvertFrom-Json).approval_relay)"

Write-Step "Register MCP server in Claude Code (user scope)"
$current = & { $ErrorActionPreference = "Continue"; claude mcp get antigravity 2>&1 | Out-String }
$registered = $LASTEXITCODE -eq 0
if ($registered -and $current.Contains($noUpdate)) {
    Write-Host "already registered"
} else {
    if ($registered) { Write-Host "registering again with $noUpdate"; claude mcp remove antigravity -s user | Out-Null }
    # -e takes every argument up to --, so it goes after the name.
    claude mcp add --transport stdio --scope user antigravity -e $noUpdate -- $python "$InstallDir\server.py" serve
}

Write-Step "Claude Code allow rule"
& $python "$here\merge.py" allow (Join-Path $HOME ".claude\settings.json") "mcp__antigravity"

Write-Host "`nDone. Open a new Claude Code session to load the antigravity tools." -ForegroundColor Green
