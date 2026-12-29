[CmdletBinding()]
param([string]$PackageSource)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src\AiInput.Windows\AiInput.Windows.csproj'
$buildRoot = Join-Path $PSScriptRoot 'dist'
$publish = Join-Path $buildRoot 'build-win-x64'
$release = Join-Path $buildRoot 'release'
$target = Join-Path $release 'AIInput.exe'
foreach ($dir in $buildRoot, $publish, $release) {
    if (Test-Path -LiteralPath $dir) {
        $item = Get-Item -LiteralPath $dir -Force
        if ($item.LinkType -or !$item.PSIsContainer) { throw "Invalid build directory: $dir" }
    } else { [void][IO.Directory]::CreateDirectory($dir) }
}
$link = Get-ChildItem -LiteralPath $publish -Force | Where-Object { $_.LinkType }
if ($link) { throw 'Refusing to publish into a directory containing links.' }
$unexpected = Get-ChildItem -LiteralPath $release -Force |
    Where-Object { $_.Name -ne 'AIInput.exe' -or $_.LinkType -or $_.PSIsContainer }
if ($unexpected) { throw 'dist/release contains extra files. Choose a clean output directory before building.' }
$publishArgs = @(
    'publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true',
    '-p:EnableCompressionInSingleFile=true', '-p:DebugType=none', '-p:DebugSymbols=false',
    '-o', $publish
)
if ($PackageSource) { $publishArgs += @('--source', $PackageSource, '-p:NuGetAudit=false') }
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }
$exe = Join-Path $publish 'AiInput.Windows.exe'
if (!(Test-Path -LiteralPath $exe -PathType Leaf) -or (Get-Item -LiteralPath $exe).LinkType) {
    throw 'Publish did not produce the expected executable.'
}
Copy-Item -LiteralPath $exe -Destination $target -Force
Write-Output "Built $target"
