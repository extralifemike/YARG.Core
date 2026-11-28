# Removes Rocksmith CDLC support from the Real Guitar mod.
# Everything is moved (not deleted) into C:\Games\YARG\Source\_removed-cdlc, so it can be put back.
# Run from this folder in PowerShell:
#   powershell -ExecutionPolicy Bypass -File .\remove-cdlc.ps1

$core = Split-Path -Parent $MyInvocation.MyCommand.Path          # ...\Source\YARG.Core
$source = Split-Path -Parent $core                                 # ...\Source
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$dest = Join-Path $source "_removed-cdlc\$stamp"

$items = @(
    "YARG.Core\Chart\RealGuitar\Rocksmith",
    "YARG.Core\Chart\RealGuitar\Rocksmith.meta",
    "YARG.Core\Chart\RealGuitar\RealGuitarSync.cs",
    "YARG.Core\Chart\RealGuitar\RealGuitarSync.cs.meta",
    "YARG.Core\Chart\RealGuitar\RealGuitarMatcher.cs",
    "YARG.Core\Chart\RealGuitar\RealGuitarMatcher.cs.meta",
    "RealGuitarHub",
    "RealGuitarLinkTool",
    "RealGuitarShared\RealGuitarWorkflow.cs",
    "run-real-guitar-hub.ps1",
    "link-rocksmith-cdlc.ps1",
    "realguitar-link-report.txt"
)

$moved = 0
foreach ($item in $items) {
    $path = Join-Path $core $item
    if (Test-Path -LiteralPath $path) {
        $target = Join-Path $dest $item
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Move-Item -LiteralPath $path -Destination $target -Force
        Write-Host "Moved  $item"
        $moved++
    }
}

$shortcut = Join-Path ([Environment]::GetFolderPath("Desktop")) "Real Guitar Hub.lnk"
if (Test-Path -LiteralPath $shortcut) {
    Remove-Item -LiteralPath $shortcut
    Write-Host "Removed the Real Guitar Hub desktop shortcut"
}

if ($moved -gt 0) {
    Write-Host ""
    Write-Host "Done: $moved items moved to $dest" -ForegroundColor Green
    Write-Host "Delete that folder whenever you're sure you don't want them back."
} else {
    Write-Host "Nothing to remove (already done?)." -ForegroundColor Yellow
}
