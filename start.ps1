[CmdletBinding()]
param([switch]$Minimized)
$ErrorActionPreference = 'Stop'
$previousRoot = $env:AI_INPUT_HOME
try {
    $env:AI_INPUT_HOME = $PSScriptRoot
    $project = Join-Path $PSScriptRoot 'src\AiInput.Windows\AiInput.Windows.csproj'
    $runArgs = @('run', '--project', $project, '-c', 'Release')
    if ($Minimized) { $runArgs += @('--', '--minimized') }
    & dotnet @runArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet run failed ($LASTEXITCODE)." }
} finally {
    $env:AI_INPUT_HOME = $previousRoot
}
