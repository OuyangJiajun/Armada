# Windows x64, current user only. Install together with the matching worker archive.
[CmdletBinding()]
param([ValidateSet('Install','Start','Stop','Status')][string]$Action='Install')
$ErrorActionPreference='Stop'
$address='__ADDRESS__'
$base="https://${address}:__PORT__"
$ws="wss://${address}:__PORT__/v1.0/harbor/connect"
$der='__DER__'
$packageHash='__HASH__'
$root=Join-Path $env:LOCALAPPDATA 'Armada-Lan-Worker'
$homeDir=Join-Path $root 'host'
$release=Join-Path $root ('v-'+$packageHash.Substring(0,12))
$workerExe=Join-Path $release 'Armada.Worker.exe'
$procFile=Join-Path $homeDir 'worker.pid'
$site=Join-Path $homeDir 'settings.json'
$utf8=[Text.UTF8Encoding]::new($false)
function Save-WorkerFile([string]$path,[string]$content) { [IO.File]::WriteAllText($path,$content,$utf8) }
function Get-WorkerHash([byte[]]$bytes) {
  $hasher=[Security.Cryptography.SHA256]::Create()
  try {return [BitConverter]::ToString($hasher.ComputeHash($bytes)).Replace('-','')} finally {$hasher.Dispose()}
}
function Get-RunningWorker {
    if (!(Test-Path -LiteralPath $procFile)){return}
    $idValue=[int][IO.File]::ReadAllText($procFile)
    $p=Get-Process -Id $idValue -ErrorAction SilentlyContinue
    if ($p -and $p.Path -and $p.Path.StartsWith("$root\v-", [StringComparison]::OrdinalIgnoreCase) -and
        $p.Path.EndsWith('\Armada.Worker.exe', [StringComparison]::OrdinalIgnoreCase)) { return $p }
}
function Show-WorkerStatus {
    $running=Get-RunningWorker
    if(!$running){Write-Host 'Worker stopped.';return}
    $entry=[IO.File]::ReadAllText($site)|ConvertFrom-Json
    $code=(Get-WorkerHash ([Text.Encoding]::ASCII.GetBytes($entry.AccessKey))).Substring(20,12)
    $last=Select-String -LiteralPath "$homeDir\worker.log" -Pattern '^Harbor (Connected|Connecting|Disconnected|Stopped|Error)$' -ErrorAction SilentlyContinue|Select-Object -Last 1 -ExpandProperty Line
    Write-Host "Host $($entry.Name) | Harbor $($entry.HarborId) | Pairing ID $code | PID $($running.Id)"
    if($last -eq 'Harbor Connected'){Write-Host 'Connected to Armada.'}
    else {Write-Host "Waiting for device approval or reconnection. $last"}
}
if($Action -eq 'Stop'){
    $old=Get-RunningWorker
    if($old){$old | Stop-Process;[void]$old.WaitForExit(6000)}
    Write-Host 'Worker stopped.'
    return
}
if($Action -eq 'Status'){Show-WorkerStatus; return}
if(!$env:LOCALAPPDATA -or ![Environment]::Is64BitProcess){throw 'Expected Windows x64.'}
if((Get-RunningWorker)){
    if ($Action -eq 'Install'){throw 'Stop the existing worker before reinstalling.'}
    Show-WorkerStatus
    return
}
$runtimeList = & dotnet.exe --list-runtimes
if (!($runtimeList -match '^Microsoft.AspNetCore.App 10\.')){throw 'Install the ASP.NET Core 10 runtime (Windows x64).'}
if ($packageHash -cnotmatch '^[A-F0-9]{64}$' -or $der -cnotmatch '^[A-F0-9]{64}$'){throw 'Use the generated installer from the administrator.'}
if(!(Get-Command git.exe -ErrorAction SilentlyContinue)){throw 'Git for Windows is required.'}
$cli=Get-Command codex.exe -ErrorAction SilentlyContinue
if(!$cli){
 $dir=Join-Path $env:LOCALAPPDATA 'OpenAI\Codex\bin'
 if(Test-Path -LiteralPath $dir){
   $found=Get-ChildItem -LiteralPath $dir -Recurse -Filter codex.exe -File|Sort-Object LastWriteTime -Descending|Select-Object -First 1
   if($found){$env:Path=$found.DirectoryName+';'+$env:Path;$cli=Get-Command codex.exe}
 }
}
if(!$cli){throw 'Native Codex CLI codex.exe not found. Install or add it to PATH first.'}
$login=Start-Process -FilePath $cli.Source -ArgumentList 'login status' -WindowStyle Hidden -PassThru -Wait
if($login.ExitCode -ne 0){throw 'Codex CLI is not signed in. Sign in locally and rerun.'}
if($Action -eq 'Install'){
    if((Test-Path -LiteralPath $root) -and !(Test-Path "$root\.armada-lan-worker")){throw 'Existing directory not managed by this installer. Nothing changed.'}
    $null=New-Item -Path $root -ItemType Directory -Force
    if((Get-Item -LiteralPath $root).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Refusing redirected installation directory.'}
    $sid=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    & "$env:WINDIR\System32\icacls.exe" $root '/inheritance:r' '/grant:r' ("*"+$sid+':(OI)(CI)F') '*S-1-5-18:(OI)(CI)F' |Out-Null
    if($LASTEXITCODE -ne 0){throw 'Could not secure private host directory.'}
    Save-WorkerFile "$root\.armada-lan-worker" '1'
    $null=New-Item -ItemType Directory -Path $homeDir -Force
    if(!(Test-Path -LiteralPath "$release\.ready")){
        $zip=Join-Path $PSScriptRoot 'Armada-Worker.zip'
        if (!(Test-Path -LiteralPath $zip -PathType Leaf)){throw 'Place the matching worker archive next to this installer.'}
        $stream=[IO.File]::OpenRead($zip)
        $sha=[Security.Cryptography.SHA256]::Create()
        try {$actual=[BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','')} finally {$stream.Dispose();$sha.Dispose()}
        if($actual -ne $packageHash){throw 'Archive hash does not match. Stopped.'}
        $null=New-Item -ItemType Directory -Path $release -Force
        & "$env:WINDIR\System32\tar.exe" -xf $zip -C $release
        if($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $workerExe)){throw 'Worker extraction failed.'}
        Save-WorkerFile "$release\.ready" $actual
    }
    if(!(Test-Path -LiteralPath $site)){
        $secret=New-Object byte[] 32
        $rng=[Security.Cryptography.RandomNumberGenerator]::Create()
        try {$rng.GetBytes($secret)} finally {$rng.Dispose()}
        $key=[BitConverter]::ToString($secret).Replace('-','')
        $hash=Get-WorkerHash ([Text.Encoding]::ASCII.GetBytes($key))
        $conf=[ordered]@{Name=$env:COMPUTERNAME;HarborId=('hbr_'+$hash.Substring(0,20).ToLowerInvariant());ServerLinkUrl=$ws;AccessKey=$key;MaxConcurrentJobs=__JOBS__;Capabilities=@('git','codex');RepositoryRoots=@()}
        Save-WorkerFile $site ($conf|ConvertTo-Json)
    } else {
        $conf=[IO.File]::ReadAllText($site)|ConvertFrom-Json
        if($conf.ServerLinkUrl -ne $ws){throw 'A different gateway is configured. No credential sent.'}
    }
    if ($conf.Name -cne $env:COMPUTERNAME){throw 'Machine name changed. Re-enroll with your administrator.'}
    Save-WorkerFile "$homeDir\lan.json" (@{BaseUrl=$base;CertificateSha256=$der}|ConvertTo-Json)
    if($PSCommandPath -ne "$root\Worker.ps1"){Copy-Item -LiteralPath $PSCommandPath -Destination "$root\Worker.ps1" -Force}
    foreach($verb in 'Start','Stop','Status'){
        $line='"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NoLogo -ExecutionPolicy RemoteSigned -File "%~dp0Worker.ps1" -Action '+$verb
        $pause=if($verb -eq 'Status'){'pause'}else{'if errorlevel 1 pause'}
        Save-WorkerFile "$root\$verb.cmd" (("@echo off",$line,$pause,'') -join [Environment]::NewLine)
    }
    Write-Host "Installed in $root"
}
if(!(Test-Path -LiteralPath "$release\.ready") -or !(Test-Path -LiteralPath "$homeDir\lan.json")){throw 'Run a verified installer first.'}
$priorHome=$env:ARMADA_HARBOR_HOME
try {
    $env:ARMADA_HARBOR_HOME=$homeDir
    $worker=Start-Process -FilePath $workerExe -WorkingDirectory $release -WindowStyle Hidden -PassThru -RedirectStandardOutput "$homeDir\worker.log" -RedirectStandardError "$homeDir\worker.err"
} finally {
    $env:ARMADA_HARBOR_HOME=$priorHome
}
Save-WorkerFile $procFile ([string]$worker.Id)
Start-Sleep -Seconds 5
if($worker.HasExited){throw "Worker exited ($($worker.ExitCode)). Check $homeDir\worker.err locally."}
Show-WorkerStatus
