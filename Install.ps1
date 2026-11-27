param([string]$SptRoot = '')
$ErrorActionPreference = 'Stop'
try {
    if (-not $SptRoot) { $SptRoot = Read-Host 'Enter your SPT game folder (or SPT_Runtime folder)' }
    $SptRoot = (Resolve-Path $SptRoot.Trim().Trim('"')).Path
    $runtime = Join-Path $SptRoot 'SPT_Runtime'
    if (Test-Path (Join-Path $SptRoot 'SPTarkov.Server.Core.dll')) { $runtime = $SptRoot; $SptRoot = Split-Path $runtime -Parent }
    if (-not (Test-Path (Join-Path $runtime 'SPTarkov.Server.Core.dll'))) { throw 'Cannot find SPTarkov.Server.Core.dll. Select the SPT 4.1.6 game folder.' }
    foreach ($f in @('BepInEx\core\BepInEx.dll','BepInEx\core\0Harmony.dll','EscapeFromTarkov_Data\Managed\Assembly-CSharp.dll','EscapeFromTarkov_Data\Managed\UnityEngine.CoreModule.dll')) {
        if (-not (Test-Path (Join-Path $SptRoot $f))) { throw "Missing game file: $f" }
    }
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Install the .NET 10 SDK: https://dotnet.microsoft.com/download/dotnet/10.0' }
    if (-not ((& dotnet --list-sdks) -match '^10\.')) { throw 'The .NET 10 SDK is missing.' }
    $serverOut = Join-Path $PSScriptRoot 'build\server'
    $clientOut = Join-Path $PSScriptRoot 'build\client'
    & dotnet build (Join-Path $PSScriptRoot 'source\LegacyArmor.csproj') -c Release -o $serverOut "-p:SptServerDir=$runtime" --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Server compilation failed; no files installed.' }
    & dotnet build (Join-Path $PSScriptRoot 'client\LegacyArmor.Client.csproj') -c Release -o $clientOut "-p:SptRoot=$SptRoot" --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Client compilation failed; no files installed.' }
    $serverDll = Join-Path $serverOut 'LegacyArmor.Server.dll'
    $clientDll = Join-Path $clientOut 'LegacyArmor.Client.dll'
    if (-not (Test-Path $serverDll) -or -not (Test-Path $clientDll)) { throw 'Expected DLLs missing; no files installed.' }
    $serverDest = Join-Path $runtime 'user\mods\LegacyArmor'
    $clientDest = Join-Path $SptRoot 'BepInEx\plugins\LegacyArmor'
    New-Item -ItemType Directory -Force -Path $serverDest,$clientDest | Out-Null
    Copy-Item $serverDll $serverDest -Force
    Copy-Item $clientDll $clientDest -Force
    $configPath = Join-Path $serverDest 'config.json'
    if (Test-Path $configPath) {
        $previous = Get-Content -Raw $configPath | ConvertFrom-Json
        Copy-Item $configPath ($configPath + '.before-1.4.0-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.bak')
        $previous | Add-Member -NotePropertyName 'protectStomach' -NotePropertyValue $true -Force
        $previous | Add-Member -NotePropertyName 'fullHeavyArmCoverage' -NotePropertyValue $true -Force
        # Old ID-based classification is no longer used.
        $previous.PSObject.Properties.Remove('heavyArmorTemplateIds')
        # Write UTF-8 without BOM; keep the other previous settings.
        [System.IO.File]::WriteAllText($configPath, ($previous | ConvertTo-Json -Depth 20), (New-Object System.Text.UTF8Encoding($false)))
    } else { Copy-Item (Join-Path $PSScriptRoot 'config.json') $serverDest }
    $stage = Join-Path $PSScriptRoot 'release-stage'
    $s = Join-Path $stage 'SPT_Runtime\user\mods\LegacyArmor'
    $c = Join-Path $stage 'BepInEx\plugins\LegacyArmor'
    New-Item -ItemType Directory -Force -Path $s,$c | Out-Null
    Copy-Item $serverDll $s -Force; Copy-Item $clientDll $c -Force
    Copy-Item (Join-Path $PSScriptRoot 'config.json') $s -Force
    $release = Join-Path $PSScriptRoot 'LegacyArmor-1.4.0-install.zip'
    Compress-Archive -Path (Join-Path $stage 'SPT_Runtime'),(Join-Path $stage 'BepInEx') -DestinationPath $release -Force
    Write-Host "Installed both DLLs. Distributable ZIP: $release" -ForegroundColor Green
    Write-Host 'Check server console and BepInEx\LogOutput.log for Highest-class hooks installed; verify in a test raid.'
    exit 0
} catch { Write-Host $_ -ForegroundColor Red; exit 1 }
