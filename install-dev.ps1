# Builds Airloop as a signed MSIX with a local test certificate, installs it and starts it.
# The work is done by the G2806.Common package's Install-Dev.ps1 (options: -NoLaunch, -Platform, ...).
$project = Join-Path $PSScriptRoot 'DysonControl.Windows\DysonControl.Windows.csproj'
dotnet restore $project -v q; if ($LASTEXITCODE) { exit $LASTEXITCODE }
$tools = (dotnet msbuild $project -getProperty:G2806ToolsDir).Trim()
& (Join-Path $tools 'Install-Dev.ps1') -Project $project @args
exit $LASTEXITCODE
