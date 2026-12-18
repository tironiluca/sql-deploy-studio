[CmdletBinding()]
param(
    [Parameter(Mandatory)][uri]$BaseUri,
    [Parameter(Mandatory)][string]$Workspace,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.:-]{0,99}$')][string]$RunKey,
    [Parameter(Mandatory)][string]$ReleaseRequestFile,
    [Parameter(Mandatory)][string]$PlanRequestFile,
    [string]$EvidenceFile = 'deployment-evidence.json',
    [ValidateRange(1,1440)][int]$TimeoutMinutes = 60
)
$ErrorActionPreference = 'Stop'
if ($BaseUri.Scheme -ne 'https' -and -not $BaseUri.IsLoopback) { throw 'Use HTTPS for the API.' }
if ([string]::IsNullOrWhiteSpace($env:SQLDEPLOY_CI_TOKEN)) { throw 'Set SQLDEPLOY_CI_TOKEN in the CI secret store.' }
$headers = @{ Authorization = "Bearer $env:SQLDEPLOY_CI_TOKEN"; 'X-SqlDeploy-Workspace' = $Workspace }
function Submit([string]$Path, [object]$Body, [string]$Key) {
    $requestHeaders = $headers.Clone()
    $requestHeaders['Idempotency-Key'] = "$RunKey`:$Key"
    Invoke-RestMethod -Uri ([uri]::new($BaseUri, $Path)) -Method Post -Headers $requestHeaders -ContentType 'application/json' -Body ($Body | ConvertTo-Json -Depth 30 -Compress)
}
$releaseRequest = Get-Content -LiteralPath $ReleaseRequestFile -Raw | ConvertFrom-Json -AsHashtable
$release = Submit '/api/releases' $releaseRequest 'release'
$planRequest = Get-Content -LiteralPath $PlanRequestFile -Raw | ConvertFrom-Json -AsHashtable
$planRequest['releaseId'] = $release.id
$plan = Submit '/api/plans' $planRequest 'plan'
$deployment = Submit '/api/deployments' @{
    mode = $planRequest.mode; targetIds = $planRequest.targetIds; toVersion = $planRequest.toVersion
    releaseId = $release.id; planId = $plan.id; profileSelections = $planRequest.profileSelections
} 'deployment'
Write-Host "Deployment $($deployment.deploymentId); release $($release.sha256); plan $($plan.sha256)"
$deadline = [DateTime]::UtcNow.AddMinutes($TimeoutMinutes)
do {
    $status = Invoke-RestMethod -Uri ([uri]::new($BaseUri, "/api/deployments/$($deployment.deploymentId)/status")) -Headers $headers
    if ($status.terminal) { break }
    if ([DateTime]::UtcNow -ge $deadline) { throw 'Polling timed out. The deployment remains reviewable; retry with the same RunKey and inputs.' }
    Start-Sleep -Seconds 10
} while ($true)
Invoke-WebRequest -Uri ([uri]::new($BaseUri, $status.evidenceUrl)) -Headers $headers -OutFile $EvidenceFile
if ($status.status -ne 'Succeeded') { throw "Deployment finished as $($status.status). Inspect the evidence and authorized recovery actions." }
Write-Host "Deployment succeeded; evidence saved to $EvidenceFile"
