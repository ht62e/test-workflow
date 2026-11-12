param([switch]$Build)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '.dotnet'
$env:NUGET_PACKAGES = Join-Path $PSScriptRoot '.nuget-packages'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
if ($Build -or -not (Test-Path -LiteralPath 'backend/wwwroot/index.html')) {
    Push-Location -LiteralPath 'frontend'
    try {
        npm ci --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'npm ci failed' }
        npm run build
        if ($LASTEXITCODE -ne 0) { throw 'Frontend build failed' }
    } finally { Pop-Location }
}
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet run --project backend/Workflow.Api.csproj --no-launch-profile --urls http://localhost:5080
