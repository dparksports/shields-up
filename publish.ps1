# ShieldsUp release build: self-contained win-x64 folder + zip + SHA256SUMS.
# Mirrors AutoCommand's distribution model (loose files, no installer).
#
# Usage:  .\publish.ps1 [-OutDir .\publish] [-Version 2026.10.12]
param(
    [string]$OutDir = ".\publish",
    [string]$Version
)

$ErrorActionPreference = "Stop"
Push-Location (Split-Path -Parent $PSCommandPath)

# Version = build date (yyyy.M.d), stamped into both csproj files so every
# release carries the day it was built, AutoCommand-style. -Version overrides
# for same-day re-releases (the date would collide with the earlier build).
$version = if ($Version) { $Version } else { Get-Date -Format "yyyy.M.d" }
foreach ($proj in @(".\src\ShieldsUp\ShieldsUp.csproj", ".\src\ShieldsUp.Core\ShieldsUp.Core.csproj")) {
    (Get-Content $proj -Raw) -replace "<Version>[^<]+</Version>", "<Version>$version</Version>" |
        Set-Content $proj -NoNewline
}
$publishDir = Join-Path $OutDir "v$version"

Write-Host "== ShieldsUp v$version - publishing self-contained win-x64 ==" -ForegroundColor Cyan

dotnet publish ".\src\ShieldsUp\ShieldsUp.csproj" -c Release -r win-x64 --self-contained true -p:WindowsAppSDKSelfContained=true -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "publish failed" }

# ── Prune: Windows AI / Semantic Search machinery the app never calls ──
# WinAppSDK 2.5's self-contained layout deploys its AI/Foundry feature set
# (~50 MB: onnxruntime, DirectML, the Microsoft.Windows.AI.* projections,
# Semantic Search) with every app whether or not the app calls those APIs.
# This app calls none of them.
#
# CAUTION (learned 2026-10-31 the hard way — v2026.10.30.3/.4 shipped broken
# for exactly this): Microsoft.InteractiveExperiences.Projection.dll is NOT
# prunable. It sits in no import table, so a text-mode scan sees nothing,
# but Microsoft.WinUI.dll Assembly.Load-probes it BY NAME (no .dll suffix —
# that is why the scan missed it) while initializing XAML. If it is missing
# the process fail-fasts inside Microsoft.UI.Xaml.dll (0xc000027b, inner
# 0x80070002) before the logger initializes: no window, no log line, just a
# WER APPCRASH. Bisection on the restored build confirmed launch succeeds
# iff this file is present; the rest of the AI/Search set IS inert at
# startup (the app never calls those APIs). If a future SDK bump stops
# shipping the file, remove the keep-note then.
#
# CAUTION (learned 2026-12-13 — v2026.10.30.3 through v2026.11.18 shipped
# with OS Hardening and DBX Safety broken for this): WinUIEdit.dll is NOT
# prunable either. It is WinUI 3's RichEdit/TextBox engine, loaded lazily by
# Microsoft.UI.Xaml.dll (UTF-16LE string reference — invisible to an ASCII
# scan) the first time any TextBox / RichEditBox / PasswordBox is created.
# Startup lands on QuickScanPage (no TextBox), so launch succeeds, but
# navigating to HardeningPage (HostsContentBox), DbxSafetyPage (LogOutput),
# BloatwareListDialog, or the Ctrl+K PageSwitcher throws XamlParseException
# ("Cannot create instance of type 'Microsoft.UI.Xaml.Controls.TextBox'"),
# which App.OnWinUIUnhandledException swallows — leaving those tabs dead.
#
# Deliberately NOT pruned as well (referenced as strings by core startup-path
# DLLs Microsoft.WinUI / Microsoft.Internal.FrameworkUdk — string != load, but
# the whole family is ~1.4 MB and not worth the bet): Microsoft.Windows
# .Workloads* + workloads*.json, Microsoft.Graphics.Imaging*.
# NOTE: the prune list is version-pinned to the WinAppSDK file layout —
# re-diff it on every SDK bump (the count warning below catches a shuffle).
$prunePatterns = @(
    'onnxruntime.dll', 'DirectML.dll', 'Microsoft.ML.OnnxRuntime.dll',
    'Microsoft.Asg.SemanticIndex.*',
    'Microsoft.Windows.AI.*', 'Microsoft.Windows.Internal.AI.*',
    'Microsoft.Windows.Internal.SemanticSearch.winmd',
    'Microsoft.Windows.Search.*', 'Microsoft.Windows.SemanticSearch*.winmd',
    'PerceptiveStreaming.dll'
)
$pruned = @()
foreach ($pat in $prunePatterns) {
    $pruned += @(Get-ChildItem $publishDir -File -Filter $pat -ErrorAction SilentlyContinue)
}
if ($pruned.Count -lt 33) {
    Write-Warning "prune matched only $($pruned.Count) files (expected ~36) - WinAppSDK layout may have changed; review the prune list"
}
$saved = ($pruned | Measure-Object -Property Length -Sum).Sum
foreach ($f in $pruned) { Remove-Item $f.FullName -Force }
foreach ($required in @('Microsoft.InteractiveExperiences.Projection.dll', 'WinUIEdit.dll')) {
    if (-not (Test-Path (Join-Path $publishDir $required))) {
        throw "Required WinUI runtime DLL missing after prune: $required"
    }
}
Write-Host ("pruned {0} unused AI/Search file(s), {1:N1} MB" -f $pruned.Count, ($saved / 1MB))

# Zip + checksum (System.IO.Compression — Compress-Archive is flaky on large trees)
$publishDirFull = (Resolve-Path $publishDir).Path
$zipFull = [System.IO.Path]::GetFullPath((Join-Path (Resolve-Path $OutDir).Path "ShieldsUp-v$version-win-x64.zip"))
if (Test-Path $zipFull) { Remove-Item $zipFull }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $publishDirFull, $zipFull, [System.IO.Compression.CompressionLevel]::Optimal, $false)

$hash = (Get-FileHash $zipFull -Algorithm SHA256).Hash
$zipName = Split-Path -Leaf $zipFull
"$hash  $zipName" | Out-File (Join-Path (Resolve-Path $OutDir).Path "SHA256SUMS.txt") -Encoding ascii

Write-Host ""
Write-Host "Done:" -ForegroundColor Green
Write-Host "  folder : $publishDirFull"
Write-Host "  zip    : $zipFull"
Write-Host "  sha256 : $hash"
Pop-Location
