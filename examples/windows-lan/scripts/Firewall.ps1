#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess)]
param([Parameter(Mandatory)][string]$Site, [switch]$Remove)
$ErrorActionPreference='Stop'
$siteRoot=(Resolve-Path -LiteralPath $Site).Path
$config=Get-Content -LiteralPath "$siteRoot\endpoint.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$address=[Net.IPAddress]::Parse($config.Address).ToString()
$workers=@($config.Allowed | ForEach-Object { [Net.IPAddress]::Parse($_).ToString() })
$port=[int]$config.Port
if (!$workers.Count -or $port -lt 1024 -or $port -gt 65535) { throw 'Invalid endpoint.' }
$name="Armada-Lan-$address-$port"
if ($Remove) {
    if ($PSCmdlet.ShouldProcess($name,'Remove firewall rule')) { Remove-NetFirewallRule -Name $name }
    return
}
$program=(Resolve-Path -LiteralPath "$siteRoot\gateway\Armada.Lan.exe").Path
if (Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue) { throw 'Rule exists. Review and remove it before replacing.' }
if ($PSCmdlet.ShouldProcess($name,'Allow selected workers on private and domain networks')) {
    New-NetFirewallRule -Name $name -DisplayName $name -Direction Inbound -Action Allow -Program $program -Protocol TCP -LocalPort $port -LocalAddress $address -RemoteAddress $workers -Profile Private,Domain -EdgeTraversalPolicy Block
}
