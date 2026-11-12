$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '.dotnet'
$env:NUGET_PACKAGES = Join-Path $PSScriptRoot '.nuget-packages'
Push-Location -LiteralPath frontend
try {
    npm run build
    if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed' }
    npm run test:pwa
    if ($LASTEXITCODE -ne 0) { throw 'PWA checks failed' }
} finally { Pop-Location }
dotnet run --project tests/Workflow.Checks.csproj
if ($LASTEXITCODE -ne 0) { throw 'Workflow checks failed' }
