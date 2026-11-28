# Builds and starts Guitar Pro Linker, and puts a shortcut to it on your desktop.
#
# Run from this folder in PowerShell:
#   powershell -ExecutionPolicy Bypass -File .\run-guitar-pro-linker.ps1

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $here "GuitarProLinker\GuitarProLinker.csproj"
$app = Join-Path $here "GuitarProLinker\app"

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host "The .NET SDK (dotnet) wasn't found." -ForegroundColor Red
    exit 1
}

Write-Host "Building Guitar Pro Linker (the first build takes a minute)..." -ForegroundColor Cyan
dotnet publish $project -c Release -o $app --nologo -v quiet
if ($LASTEXITCODE -ne 0) {
    Write-Host "The build failed. Send a screenshot of the errors above." -ForegroundColor Red
    exit 1
}

$exe = Join-Path $app "GuitarProLinker.exe"
try {
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath("Desktop")) "Guitar Pro Linker.lnk"))
    $shortcut.TargetPath = $exe
    $shortcut.WorkingDirectory = $app
    $shortcut.Save()
    Write-Host "Added a 'Guitar Pro Linker' shortcut to your desktop." -ForegroundColor Green
} catch {
    Write-Host "Couldn't add a desktop shortcut; start it from $exe" -ForegroundColor Yellow
}

Start-Process $exe
