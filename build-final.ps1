param(
    [switch]$SkipObfuscation
)

$ErrorActionPreference = "Stop"
$RepoRoot = "C:\mynotch"
$PublishDir = Join-Path $RepoRoot "bin\Release\net10.0-windows10.0.19041.0\win-x64\publish"
$StageDir = Join-Path $RepoRoot "obj\stage_pub"
$DistDir = Join-Path $RepoRoot "dist"
$ObfTool = Join-Path $env:TEMP "mynotch_tools\obfuscar.console.exe"

Set-Location $RepoRoot

Write-Host "[1/5] Stopping any running MyNotch process..." -ForegroundColor Cyan
Stop-Process -Name MyNotch -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 400

Write-Host "[2/5] Cleaning previous publish output..." -ForegroundColor Cyan
Remove-Item $PublishDir -Recurse -Force -ErrorAction SilentlyContinue

$useObfuscation = (-not $SkipObfuscation) -and (Test-Path $ObfTool)
if ($useObfuscation) {
    Write-Host "[3/5] Obfuscar found -> staging references in obj\stage_pub..." -ForegroundColor Cyan
    if (-not (Test-Path $StageDir)) {
        New-Item -ItemType Directory -Path $StageDir -Force | Out-Null
    }
    dotnet publish -c Release -r win-x64 --self-contained true -o $StageDir -p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) { throw "Reference staging failed with exit code $LASTEXITCODE" }
} elseif (-not $SkipObfuscation) {
    Write-Warning "Obfuscar not found at $ObfTool - building ReadyToRun symbol-stripped Release without obfuscation."
}

Write-Host "[4/5] Publishing final hardened single-file ReadyToRun MyNotch.exe..." -ForegroundColor Cyan
$publishArgs = @(
    "publish", "-c", "Release", "-r", "win-x64",
    "--self-contained", "true",
    "-p:PublishSingleFile=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:PublishReadyToRun=true",
    "-p:EnableCompressionInSingleFile=true",
    "-p:DebugType=none",
    "-p:DebugSymbols=false"
)
if ($useObfuscation) {
    $publishArgs += "-p:EnableObfuscation=true"
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "Final publish failed with exit code $LASTEXITCODE" }

Write-Host "[5/5] Updating dist\MyNotch.exe and SHA-256 checksum..." -ForegroundColor Cyan
New-Item -ItemType Directory -Path $DistDir -Force | Out-Null
$SourceExe = Join-Path $PublishDir "MyNotch.exe"
$DistExe = Join-Path $DistDir "MyNotch.exe"
Copy-Item $SourceExe $DistExe -Force

$hash = (Get-FileHash $DistExe -Algorithm SHA256).Hash
Set-Content (Join-Path $DistDir "MyNotch.exe.sha256") "$hash  MyNotch.exe" -Encoding ASCII

$sizeMb = [Math]::Round((Get-Item $DistExe).Length / 1MB, 2)
$sig = (Get-AuthenticodeSignature $DistExe).Status

Write-Host ""
Write-Host "FINAL BUILD COMPLETE" -ForegroundColor Green
Write-Host "  File:        $DistExe ($sizeMb MB)"
Write-Host "  Obfuscated:  $useObfuscation"
Write-Host "  ReadyToRun:  True"
Write-Host "  Signature:   $sig"
Write-Host "  SHA-256:     $hash"

