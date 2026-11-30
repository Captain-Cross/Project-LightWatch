# File: Project-LightWatch-App/scripts/Verify-ServerIntelPipeline.ps1
# Purpose: End-to-end Pass D3 verification of Project LightWatch's Overwatch server IP
#          database sync, CIDR safety, LWS /api/db/servers.json, /reliability, and /feedback.

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$localDbPath = Join-Path $root 'data\servers.json'
$relayBase = 'https://lightwatch-relay.project-lightwatch.workers.dev'
$githubRaw = 'https://raw.githubusercontent.com/Captain-Cross/Project-LightWatch/main/data/servers.json'

Write-Host '[1/5] Auditing local data\servers.json integrity & CIDR safety...' -ForegroundColor Cyan
$localDb = Get-Content -LiteralPath $localDbPath -Raw | ConvertFrom-Json
if ($localDb.datacenters.Count -lt 10) { throw 'Local servers.json has fewer than 10 datacenters.' }

$totalCidrs = 0
foreach ($dc in $localDb.datacenters) {
    if (-not $dc.probe_endpoint.host) { throw ('Missing probe_endpoint.host on ' + $dc.code) }
    foreach ($cidr in ($dc.cidrs_v4 + $dc.cidrs_v6)) {
        $totalCidrs++
        if ($cidr -match '/0$' -or $cidr -match '^10\.' -or $cidr -match '^192\.168\.' -or $cidr -match '^127\.') {
            throw ('Dangerous or private CIDR detected in ' + $dc.code + ': ' + $cidr)
        }
    }
}
Write-Host ('      [OK] Local DB: ' + $localDb.db_version + ' | Datacenters: ' + $localDb.datacenters.Count + ' | Safe CIDRs: ' + $totalCidrs) -ForegroundColor Green

Write-Host '[2/5] Verifying GitHub raw servers.json matches local version...' -ForegroundColor Cyan
$ghDb = Invoke-RestMethod -Uri $githubRaw -TimeoutSec 15
if ($ghDb.db_version -ne $localDb.db_version) {
    Write-Host ('      [WARN] GitHub has ' + $ghDb.db_version + ' vs local ' + $localDb.db_version + ' (push local changes to sync).') -ForegroundColor Yellow
} else {
    Write-Host ('      [OK] GitHub raw DB matches local (' + $ghDb.db_version + ').') -ForegroundColor Green
}

Write-Host '[3/5] Verifying LWS GET /api/db/reliability (ServerIntelHub SQLite DO)...' -ForegroundColor Cyan
$rel = Invoke-RestMethod -Uri ($relayBase + '/api/db/reliability') -TimeoutSec 15
if (-not $rel.generatedUtc) { throw 'LWS /api/db/reliability returned invalid payload.' }
Write-Host ('      [OK] LWS Reliability Hub online | Privacy: ' + $rel.privacy) -ForegroundColor Green

Write-Host '[4/5] Verifying LWS GET /api/db/servers.json (Edge-Enriched DB)...' -ForegroundColor Cyan
$edgeDb = Invoke-RestMethod -Uri ($relayBase + '/api/db/servers.json') -TimeoutSec 15
if ($edgeDb.datacenters.Count -lt 10) { throw 'LWS /api/db/servers.json returned incomplete datacenter list.' }
Write-Host ('      [OK] LWS Edge DB served ' + $edgeDb.datacenters.Count + ' datacenters (' + $edgeDb.db_version + ').') -ForegroundColor Green

Write-Host '[5/5] Verifying LWS POST /api/db/feedback rejects private RFC1918 IPs...' -ForegroundColor Cyan
$payload = @{
    datacenterCode      = 'unknown'
    confirmedCode       = 'gsg1'
    remoteServerIp      = '192.168.1.42'
    feedback            = 'TAG'
    isUnmappedIp        = $true
    blockedLeakDetected = $false
} | ConvertTo-Json
$fbRes = Invoke-RestMethod -Uri ($relayBase + '/api/db/feedback') -Method Post -ContentType 'application/json' -Body $payload -TimeoutSec 15
if ($null -ne $fbRes.recordedSubnet) {
    throw ('SECURITY FAIL: ServerIntelHub accepted RFC1918 subnet: ' + $fbRes.recordedSubnet)
}
Write-Host '      [OK] RFC1918 private IP cleanly stripped (recordedSubnet = null).' -ForegroundColor Green
Write-Host '[DONE] LWS Game Server IP Database & Reliability Pipeline verified!' -ForegroundColor Green
