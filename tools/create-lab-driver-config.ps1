param(
    [Parameter(Mandatory = $true)][int]$TargetPid,
    [Parameter(Mandatory = $true)][guid]$RuleId,
    [Parameter(Mandatory = $true)][long]$Generation,
    [ValidateSet('Block', 'Proxy')][string]$Mode = 'Proxy',
    [int]$RelayPid = 0,
    [guid]$ProxyId = [guid]::Empty,
    [int]$RelayPort = 0,
    [string]$OutputPath = 'C:\AppRoute\Toolchain\driver-config.json'
)

$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'APPROUTE-LAB') {
    throw 'This script is restricted to the AppRoute-Lab guest.'
}
if ($Generation -le 0 -or $TargetPid -le 0 -or $RuleId -eq [guid]::Empty) {
    throw 'Generation, target PID, and rule ID must be positive and nonempty.'
}
$target = Get-Process -Id $TargetPid -ErrorAction Stop
$relayCreation = 0L
if ($Mode -eq 'Proxy') {
    if ($RelayPid -le 0 -or $RelayPid -eq $TargetPid -or $RelayPort -le 0 -or
        $RelayPort -gt 65535 -or $ProxyId -eq [guid]::Empty) {
        throw 'Proxy mode requires a distinct relay PID, valid port, and proxy ID.'
    }
    $relayCreation = (Get-Process -Id $RelayPid -ErrorAction Stop).StartTime.ToFileTimeUtc()
}
elseif ($RelayPid -ne 0 -or $RelayPort -ne 0 -or $ProxyId -ne [guid]::Empty) {
    throw 'Block mode cannot contain relay fields.'
}

$request = [ordered]@{
    Generation = $Generation
    RuleId = $RuleId
    ProxyId = $ProxyId
    TargetPid = $TargetPid
    RelayPid = $RelayPid
    TargetCreationTime = $target.StartTime.ToFileTimeUtc()
    RelayCreationTime = $relayCreation
    RelayPort = $RelayPort
    Mode = $Mode
}
$parent = Split-Path -Parent $OutputPath
New-Item -ItemType Directory -Force -Path $parent | Out-Null
$request | ConvertTo-Json -Depth 3 | Set-Content -Path $OutputPath -Encoding utf8
Write-Host "Created $OutputPath for generation $Generation."
