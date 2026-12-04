param([string]$HooksDevPath = (Join-Path $env:APPDATA 'XIVLauncher/addon/Hooks/dev'))
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    dotnet build SirenAtlas.csproj -c Release "-p:HooksDevPath=$HooksDevPath" --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    dotnet run --project Tests/SirenAtlas.Tests.csproj -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
    New-Item -ItemType Directory -Path dist -Force | Out-Null
    $manifest = Get-Content SirenAtlas.json -Raw -Encoding UTF8 | ConvertFrom-Json
    $version = [System.Reflection.AssemblyName]::GetAssemblyName((Join-Path $PSScriptRoot 'bin/Release/SirenAtlas.dll')).Version.ToString()
    if ($version -ne $manifest.AssemblyVersion) { throw "DLL ($version) and manifest ($($manifest.AssemblyVersion)) versions differ" }
    $stage = Join-Path $PSScriptRoot 'dist/stage'
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    New-Item -ItemType Directory -Path (Join-Path $stage 'Data') -Force | Out-Null
    Copy-Item 'bin/Release/SirenAtlas.dll', 'bin/Release/SirenAtlas.json', 'README.md' -Destination $stage
    Copy-Item 'Data/*.json' -Destination (Join-Path $stage 'Data')
    $zipPath = Join-Path $PSScriptRoot "dist/SirenAtlas-$version.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath -Force
    Remove-Item $stage -Recurse -Force
    Get-FileHash $zipPath -Algorithm SHA256
}
finally { Pop-Location }
