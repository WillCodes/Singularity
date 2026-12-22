# Builds both downloads into dist\:
#   Singularity-full.zip   runs on its own
#   Singularity-lite.zip   needs the .NET 10 Desktop Runtime (x64)
$ErrorActionPreference = 'Stop'
$dist = Join-Path $PSScriptRoot 'dist'

foreach ($edition in 'full', 'lite') {
    $folder = Join-Path $dist $edition
    $selfContained = if ($edition -eq 'full') { 'true' } else { 'false' }
    dotnet publish (Join-Path $PSScriptRoot 'src\Singularity') -c Release -r win-x64 --self-contained $selfContained `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o $folder -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw "Building the $edition version failed." }

    $zip = Join-Path $dist "Singularity-$edition.zip"
    Compress-Archive -Path (Join-Path $folder 'Singularity.exe') -DestinationPath $zip -Force
    '{0}: {1:N1} MB, unpacked {2:N1} MB' -f (Split-Path $zip -Leaf), ((Get-Item $zip).Length / 1MB), ((Get-Item (Join-Path $folder 'Singularity.exe')).Length / 1MB)
}
