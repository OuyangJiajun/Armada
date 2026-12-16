# Windows LAN workers

Use this example on a private IPv4 network with stable addresses and trusted operators.
The gateway accepts only explicitly listed worker addresses. It forwards Harbor connections
and authenticated MCP calls to a local Admiral. Its certificate is pinned on each worker.
It serves neither the dashboard nor the installer.

## Admiral machine

Use Windows x64, PowerShell 7.4 or newer and the .NET 10 SDK. Start an existing Admiral on
loopback. In its own `settings.json`, check that `rest.hostname` is the IPv4 loopback address,
`harbor.requireAuth` is true, `mcp.allowUnauthenticatedLoopback` is false, and `apiKey`,
`admiralPort` and `mcpPort` are configured. Keep that file private. All paired workers
share this Admiral identity and tenant. Use a dedicated trusted environment.

Choose a valid TLS server certificate with a private key in the gateway user's
`CurrentUser\My` store and the gateway's IPv4 address as an IP subject alternative name.
Run the following in this example directory. The deployment directory must be new and
outside the checkout.

```powershell
$site = Join-Path $env:LOCALAPPDATA 'Armada-Lan-Gateway'
$homePath = Read-Host 'Directory containing Admiral settings.json'
$ip = Read-Host 'Gateway LAN IPv4'
$peers = (Read-Host 'Worker IPv4 addresses separated by commas').Split(',').Trim()
$port = [int](Read-Host 'Gateway TCP port, 1024 to 65535')
$thumb = Read-Host 'Gateway certificate thumbprint'
$cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$thumb"
$pin = $cert.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256)
.\scripts\Package.ps1 -Site $site -AdmiralHome $homePath -Address $ip -Allowed $peers -Port $port -CertificateSha256 $pin
& "$site\gateway\Armada.Lan.exe"
```

The default tenant is `default`. Use `-Tenant` to select another and `-MaxJobs` to change the
initial per-worker job limit from one. Leave the gateway in the foreground. Ctrl+C stops it.
In a second terminal, set the same `$site`. If needed, an administrator can review and run
`.\scripts\Firewall.ps1 -Site $site` to allow the listed hosts on Private and Domain profiles.
Use `-WhatIf` to preview or `-Remove` to undo the rule.

## Workers and pairing

1. Install the ASP.NET Core 10 x64 runtime, Git for Windows and native `codex.exe` on each
   Windows x64 worker. Sign in locally to Codex and configure Git access to the project.
   Run the worker as the user who has those accounts and software.
2. Deliver **only** `dist\Install.ps1` and `dist\Armada-Worker.zip` together over a trusted
   channel. Verify `(Get-FileHash .\Install.ps1).Hash` against the administrator's build
   output before running `.\Install.ps1` in a 64-bit PowerShell session. The installer
   verifies the archive, generates a per-device key locally and starts the worker.
3. On the Admiral machine, run `.\scripts\Pair.ps1 -Site $site`. Verify the name, address
   and 12-character pairing ID directly with the worker operator before clicking **Approve**.
   The worker retries automatically. Check its Harbor ID in Armada before assigning tasks.
4. Use `Start.cmd`, `Status.cmd` and `Stop.cmd` in `%LOCALAPPDATA%\Armada-Lan-Worker`.
   **Revoke** in the pairing dialog disconnects the worker. A changed address or name needs
   a fresh verification. For certificate rotation, distribute a newly built installer and
   matching archive over the same trusted channel, then stop and reinstall each worker.

Keep deployment directories, generated installers, logs and worker credentials out of Git.
A paired worker can run code as its Windows user. Approve only machines you control.
