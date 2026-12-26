# Junctions keep edits live without admin rights or Developer Mode.
param(
    [string[]]$Target = @("$env:USERPROFILE\.agents\skills", "$env:USERPROFILE\.claude\skills"),
    [switch]$Force
)
$ErrorActionPreference = "Stop"
$source = Join-Path (Split-Path $PSScriptRoot) ".agents\skills"
$skills = @{}
foreach ($skill in Get-ChildItem -LiteralPath $source -Directory) {
    if (Test-Path -LiteralPath (Join-Path $skill.FullName "SKILL.md") -PathType Leaf) {
        $skills[$skill.Name] = $skill
    }
}
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"

foreach ($folder in $Target) {
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    $counts = @{ linked = 0; kept = 0; skipped = 0; removed = 0 }

    # Match the stored destination even when the junction is dangling.
    foreach ($item in Get-ChildItem -LiteralPath $folder -Force) {
        if ($skills.ContainsKey($item.Name) -or $item.LinkType -notin "Junction", "SymbolicLink") { continue }
        if (@($item.Target)[0] -ne (Join-Path $source $item.Name)) { continue }
        $item.Delete()
        Write-Host "removed $($item.Name)"
        $counts.removed++
    }

    foreach ($skill in $skills.Values) {
        $link = Join-Path $folder $skill.Name
        $item = Get-Item -Force -LiteralPath $link -ErrorAction SilentlyContinue
        if ($item) {
            $isLink = [bool]$item.LinkType
            if ($isLink -and (@($item.Target)[0] -eq $skill.FullName)) { $counts.kept++; continue }
            $what = if ($isLink) { "a link to $(@($item.Target)[0])" } else { "a folder" }
            if (-not $Force) {
                Write-Warning "$($skill.Name): $link is $what. Re-run with -Force to replace it."
                $counts.skipped++; continue
            }
            if ($isLink) {
                $item.Delete()  # removes the junction only, never what it points to
            } else {
                $trash = Join-Path $folder ".trash"
                New-Item -ItemType Directory -Force $trash | Out-Null
                Move-Item -LiteralPath $link -Destination (Join-Path $trash "$($skill.Name)-$stamp")
                Write-Host "$($skill.Name): old folder moved to $trash"
            }
        }
        New-Item -ItemType Junction -Path $link -Target $skill.FullName | Out-Null
        Write-Host "linked $($skill.Name)"
        $counts.linked++
    }
    Write-Host "`n$($counts.linked) linked, $($counts.kept) already linked, $($counts.skipped) skipped, $($counts.removed) removed. Target: $folder"
}
