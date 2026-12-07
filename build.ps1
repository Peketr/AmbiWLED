$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$tizenSdk = if ($env:TIZEN_SDK) { $env:TIZEN_SDK } else { 'C:\tizen-studio' }
$env:TIZEN_SDK = $tizenSdk

$tz = Join-Path $tizenSdk 'tools\tizen-core\tz.exe'
if (-not (Test-Path -LiteralPath $tz)) {
    throw "Tizen-Core CLI not found: $tz. Set TIZEN_SDK to your Tizen Studio directory."
}

$appDir = Join-Path $root 'tv\app'
$serviceProject = Join-Path $root 'tv\service\Service.csproj'
$serviceOutput = Join-Path $root 'tv\service\bin\Release'
$uiDir = Join-Path $root 'tv\ui'
$outputDir = Join-Path $root 'tv\release'
$outputPath = Join-Path $outputDir 'AmbiWLED-tv-v1.4.0.wgt'

Push-Location $appDir
try {
    npm ci
    if ($LASTEXITCODE -ne 0) { throw 'npm ci failed' }

    npm run build
    if ($LASTEXITCODE -ne 0) { throw 'Launcher build failed' }
}
finally {
    Pop-Location
}

dotnet build $serviceProject -c Release
if ($LASTEXITCODE -ne 0) { throw 'Service build failed' }

$tpk = Get-ChildItem $serviceOutput -Recurse -Filter *.tpk |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1
if (-not $tpk) { throw 'Service build did not produce a .tpk' }

$workDir = Join-Path ([System.IO.Path]::GetTempPath()) "AmbiWLED-wgt-build-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $workDir | Out-Null

try {
    $webZip = Join-Path $workDir 'web.zip'
    $basePackage = Join-Path $workDir 'web.wgt'
    Compress-Archive -Path (Join-Path $uiDir '*') -DestinationPath $webZip -Force
    Copy-Item -LiteralPath $webZip -Destination $basePackage -Force

    New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
    & $tz pack -t wgt -k $tpk.FullName -b $basePackage -o $outputPath
    if ($LASTEXITCODE -ne 0) { throw 'Hybrid WGT packaging failed' }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [System.IO.Compression.ZipFile]::OpenRead($outputPath)
    try {
        $entries = $archive.Entries | ForEach-Object { $_.FullName }
        foreach ($expected in @('Service.dll', 'ambilight.json', 'index.html', 'assets/app.js', 'config.xml')) {
            if (-not ($entries | Where-Object { $_ -eq $expected -or $_.EndsWith("/$expected") })) {
                throw "WGT is missing expected content: $expected"
            }
        }
    }
    finally {
        $archive.Dispose()
    }
}
finally {
    Remove-Item -LiteralPath $workDir -Recurse -Force
}

Get-Item $outputPath | Select-Object FullName, Length, LastWriteTime
