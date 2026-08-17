<#
.SYNOPSIS
    Builds the image in Azure Container Registry and deploys both container apps.

.EXAMPLE
    ./infra/deploy.ps1
    ./infra/deploy.ps1 -ResourceGroup rg-realtime-patterns -Location westeurope
    ./infra/deploy.ps1 -AcrName rtpatterns29063   # reuse an existing registry
#>

[CmdletBinding()]
param(
    [string]$ResourceGroup = "rg-realtime-patterns",
    [string]$Location      = "westeurope",
    [string]$AcrName       = "rtpatterns$(Get-Random -Maximum 99999)",
    # A unique tag per build. Using a fixed tag such as :latest means an app
    # whose template did not otherwise change keeps its current revision and
    # silently runs the previous image.
    [string]$ImageTag      = "realtime-patterns:$(Get-Date -Format 'yyyyMMddHHmmss')"
)

# Do not use "Stop" here. The az CLI writes progress and warnings to stderr,
# and PowerShell turns native stderr output into terminating errors. Check
# $LASTEXITCODE instead, which is what actually reports failure.
$ErrorActionPreference = "Continue"

# PowerShell 7.3 and later can also apply ErrorActionPreference to native
# commands. Switch that off for the same reason.
if (Get-Variable -Name PSNativeCommandUseErrorActionPreference -ErrorAction SilentlyContinue) {
    $PSNativeCommandUseErrorActionPreference = $false
}

function Invoke-Az {
    param(
        [Parameter(Mandatory)][string[]]$Arguments,
        [switch]$Capture
    )

    if ($Capture) {
        # Trim is required. On Windows, az returns tsv values with a trailing
        # carriage return, which corrupts any string you build from them.
        $output = (& az @Arguments 2>&1 | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) -join "`n"
        if ($LASTEXITCODE -ne 0) {
            throw "az $($Arguments -join ' ') failed with exit code $LASTEXITCODE"
        }
        return $output.Trim()
    }

    & az @Arguments 2>&1 | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE -ne 0) {
        throw "az $($Arguments -join ' ') failed with exit code $LASTEXITCODE"
    }
}

Write-Host "Resource group: $ResourceGroup" -ForegroundColor Cyan
Invoke-Az @("group", "create", "--name", $ResourceGroup, "--location", $Location, "--output", "none")

Write-Host "Container registry: $AcrName" -ForegroundColor Cyan
Invoke-Az @("acr", "create", "--resource-group", $ResourceGroup, "--name", $AcrName,
            "--sku", "Basic", "--admin-enabled", "true", "--output", "none")

Write-Host "Building image in ACR. This runs in Azure, so Docker is not needed locally." -ForegroundColor Cyan
Invoke-Az @("acr", "build", "--registry", $AcrName, "--image", $ImageTag, "./src/RealtimePatterns")

$loginServer = Invoke-Az -Capture -Arguments @("acr", "show", "--name", $AcrName,
                                               "--query", "loginServer", "--output", "tsv")

# Read the registry credentials before deploying. The container apps need them
# on the very first revision, so they go into the template as parameters rather
# than being granted afterwards.
$acrUser = Invoke-Az -Capture -Arguments @("acr", "credential", "show", "--name", $AcrName,
                                           "--query", "username", "--output", "tsv")
$acrPass = Invoke-Az -Capture -Arguments @("acr", "credential", "show", "--name", $AcrName,
                                           "--query", "passwords[0].value", "--output", "tsv")

Write-Host "Deploying container apps" -ForegroundColor Cyan
Invoke-Az @("deployment", "group", "create",
            "--resource-group", $ResourceGroup,
            "--template-file", "./infra/main.bicep",
            "--parameters", "containerImage=$loginServer/$ImageTag",
            "--parameters", "registryServer=$loginServer",
            "--parameters", "registryUsername=$acrUser",
            "--parameters", "registryPassword=$acrPass",
            "--output", "none")

$httpEndpoint = Invoke-Az -Capture -Arguments @("deployment", "group", "show",
    "--resource-group", $ResourceGroup, "--name", "main",
    "--query", "properties.outputs.httpEndpoint.value", "--output", "tsv")
$grpcEndpoint = Invoke-Az -Capture -Arguments @("deployment", "group", "show",
    "--resource-group", $ResourceGroup, "--name", "main",
    "--query", "properties.outputs.grpcEndpoint.value", "--output", "tsv")

Write-Host ""
Write-Host "HTTP, SSE and WebSocket app: $httpEndpoint" -ForegroundColor Green
Write-Host "gRPC app:                    $grpcEndpoint" -ForegroundColor Green
Write-Host ""
Write-Host "Open the first URL for the six-pane test page."
Write-Host "Both apps run minReplicas 1, so remove the group when you are finished:"
Write-Host "  az group delete --name $ResourceGroup"
