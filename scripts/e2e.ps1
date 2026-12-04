# Play casual, ranked, and friend matches against the compose stack.
# Requires Docker Desktop. From E:\Godwoven - Server:
#   .\scripts\e2e.ps1
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
Set-Location $Root
$code = 0
try {
    docker compose -f docker-compose.test.yml up --build --abort-on-container-exit --exit-code-from runner
    if ($LASTEXITCODE -ne 0) { $code = $LASTEXITCODE }
}
catch {
    if ($code -eq 0) { $code = 1 }
    Write-Host $_
}
finally {
    docker compose -f docker-compose.test.yml down -v
    if ($LASTEXITCODE -ne 0 -and $code -eq 0) { $code = $LASTEXITCODE }
}
exit $code
