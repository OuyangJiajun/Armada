#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Site,
    [Parameter(Mandatory)][string]$AdmiralHome,
    [Parameter(Mandatory)][string]$Address,
    [Parameter(Mandatory)][ValidateRange(1024,65535)][int]$Port,
    [Parameter(Mandatory)][ValidateNotNullOrEmpty()][string[]]$Allowed,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$CertificateSha256,
    [ValidatePattern('^[A-Za-z0-9_.-]{1,128}$')][string]$Tenant='default',
    [ValidateRange(1,16)][int]$MaxJobs=1
)
$ErrorActionPreference='Stop'
function Assert-PrivateAddress([string]$Value) {
    $ip=[Net.IPAddress]::Parse($Value)
    $b=$ip.GetAddressBytes()
    if ($Value -cne $ip.ToString() -or $b.Length -ne 4 -or !(
        $b[0] -eq 10 -or ($b[0] -eq 172 -and $b[1] -in 16..31) -or ($b[0] -eq 192 -and $b[1] -eq 168)
    )) { throw 'Use individual private IPv4 addresses.' }
}
Assert-PrivateAddress $Address
foreach ($peer in $Allowed) { Assert-PrivateAddress $peer }
$repo=(Resolve-Path -LiteralPath "$PSScriptRoot\..\..\..").Path
$Site=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Site)
$AdmiralHome=(Resolve-Path -LiteralPath $AdmiralHome).Path
if (!(Test-Path -LiteralPath "$AdmiralHome\settings.json" -PathType Leaf)) { throw 'Missing Admiral settings.json.' }
if ($Site.StartsWith("$repo\",[StringComparison]::OrdinalIgnoreCase) -or (Test-Path -LiteralPath $Site)) {
    throw 'Choose a new private deployment directory outside the checkout.'
}
$null=New-Item -ItemType Directory -Path $Site
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
& "$env:WINDIR\System32\icacls.exe" $Site '/inheritance:r' '/grant:r' ("*"+$sid+':(OI)(CI)F') '*S-1-5-18:(OI)(CI)F' | Out-Null
if ($LASTEXITCODE) { throw 'Cannot secure the deployment directory.' }
$null=New-Item -ItemType Directory -Path "$Site\devices\requests","$Site\devices\approved","$Site\dist"
$build=Join-Path $Site 'build'
function Publish-ExampleProject([string]$Project, [string]$Destination) {
    & dotnet.exe publish $Project -c Release -f net10.0 -r win-x64 --no-self-contained --artifacts-path "$build\artifacts" -p:DebugType=None -o $Destination
    if ($LASTEXITCODE) { throw "Publish failed for $Project." }
}
Publish-ExampleProject "$PSScriptRoot\..\gateway\Armada.Lan.csproj" "$Site\gateway"
Publish-ExampleProject "$repo\src\Armada.Worker\Armada.Worker.csproj" "$build\worker"
Copy-Item -LiteralPath "$repo\LICENSE.md" -Destination "$build\worker"
if (!(Test-Path -LiteralPath "$build\worker\Armada.Worker.exe")) { throw 'Build on Windows x64.' }
$unexpected=Get-ChildItem -LiteralPath "$build\worker" -Recurse -Force -File | Where-Object {
    $_.Extension -notin '.dll','.exe','.xml','.md','.ts' -and
    $_.Name -notin 'Armada.Worker.deps.json','Armada.Worker.runtimeconfig.json'
}
if ($unexpected) { throw 'Review unexpected files before packaging the worker.' }
$archive=Join-Path $Site 'dist\Armada-Worker.zip'
& "$env:WINDIR\System32\tar.exe" -a -cf $archive -C "$build\worker" .
if ($LASTEXITCODE) { throw 'Cannot create the worker archive.' }
$endpoint=[ordered]@{
    Address=$Address
    Port=$Port
    Allowed=$Allowed
    CertificateSha256=$CertificateSha256.ToUpperInvariant()
    AdmiralHome=$AdmiralHome
    Tenant=$Tenant
}
$endpoint | ConvertTo-Json | Set-Content -LiteralPath "$Site\endpoint.json" -Encoding utf8NoBOM
$hash=(Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
$template=[IO.File]::ReadAllText("$PSScriptRoot\Installer.template.ps1")
$script=$template.Replace('__DER__',$endpoint.CertificateSha256).Replace('__ADDRESS__',$Address).
    Replace('__PORT__',[string]$Port).Replace('__HASH__',$hash).Replace('__JOBS__',[string]$MaxJobs)
$installer=Join-Path $Site 'dist\Install.ps1'
[IO.File]::WriteAllText($installer,$script,[Text.UTF8Encoding]::new($true))
Write-Host "Distribute only the two files under $Site\dist using a trusted channel."
Get-FileHash -LiteralPath $installer -Algorithm SHA256
