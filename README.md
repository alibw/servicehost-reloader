# ServiceHost Reloader

A .NET 8 Windows service that monitors the `servicehost` IIS application pool on another server. It records the pool state it observes, copies relevant Windows Process Activation Service (WAS) events from the IIS server, and can start the pool if it reaches `Stopped`.

State timestamps say **when the monitor observed a change**. A WAS entry has its own source timestamp, Windows event ID, event data, and the message when Windows can render it. Compare those entries to the state changes to investigate the cause. IIS does not always record a reason or the identity behind a manual action. Polling can miss transitions that begin and end between polls. Worker process idle timeouts, recycles, and crashes can happen while the pool remains `Started`; they do not trigger a recovery. If you need recycle reasons, review the pool's **Generate Recycle Event Log Entry** settings in IIS Manager.

## Deploy

1. Use a domain joined Windows service host with the .NET 8 runtime and Windows PowerShell 5.1. The IIS server needs working PowerShell remoting (WinRM), the IIS **Management Scripts and Tools** feature, and a network path from the service host. Use the IIS server's real DNS name for Kerberos. If that server has a trusted WinRM HTTPS listener, set `UseHttps` to `true`.
2. Use a dedicated domain service account. Give it **Log on as a service** on the service host and access to the remote PowerShell endpoint, the IIS pool commands, and the remote System event log. The default endpoint and IIS management tools commonly require an account that is a local administrator on the IIS server; use your organization's approved administrative access. Avoid adding this account to Domain Admins.
3. Build with `dotnet publish -c Release -o publish`. Copy **all** published files to a fixed path on the service host, such as `C:\Program Files\ServiceHostReloader`. The service account needs read and execute access. Keep write access to the binaries, settings, and script limited to administrators. Allow the deployed PowerShell script under the host's execution policy.
4. Edit the installed `appsettings.json` and set `Server` to the IIS server's FQDN. Leave `AutoStart` set to `false` while verifying connectivity. Run `ServiceHostReloader.exe --check` under the service identity where possible; this reads pool state and the System log without starting the pool. `--console` runs the monitor interactively and writes to a `logs` folder beside the executable, subject to directory permissions.
5. Run the following from an elevated **Windows PowerShell** session on the service host. Run the installer script from the project folder or use its full path.

   ```powershell
   $credential = Get-Credential 'CONTOSO\IisPoolMonitor'
   .\Install-Service.ps1 -InstallDirectory 'C:\Program Files\ServiceHostReloader' -Credential $credential
   Start-Service ServiceHostReloader
   ```

6. Confirm the log shows `pool_state_initial` without `state_read_failed` or `audit_read_failed`. Set `AutoStart` to `true` and run `Restart-Service ServiceHostReloader`. If the pool is already stopped, the service will attempt to start it immediately after its first successful state poll. Verify a controlled stop and recovery on a test pool before relying on it in production.

## Read the log

The Windows service writes one JSON line per entry in `%ProgramData%\ServiceHostReloader\audit-YYYY-MM-DD.jsonl` (UTC date). Startup and fatal service errors are reported to the local Windows Application log under source `ServiceHostReloader` when the installer has registered it.

```powershell
$date = [DateTime]::UtcNow.ToString('yyyy-MM-dd')
Get-Content "$env:ProgramData\ServiceHostReloader\audit-$date.jsonl" -Tail 20 -Wait
```

| Log entry | What it tells you |
| --- | --- |
| `pool_state_initial`, `pool_state_changed` | The IIS state observed by polling or read after a recovery request. |
| `was_event` | Remote WAS evidence whose structured fields name the pool. |
| `recovery_attempt` | The monitor tried recovery. The same `attemptId` ties this to its result. |
| `recovery_confirmed`, `recovery_failed`, `recovery_skipped` | The follow-up IIS read reported `Started`, IIS rejected the request, or the pool was already no longer stopped when checked on the server. |
| `recovery_unverified`, `recovery_followup` | The start result was uncertain; a later poll records the observed state when available. |
| `state_read_failed`, `audit_read_failed`, `audit_gap` | State or audit data is unavailable, or the remote event log appears to have rolled over or reset. |

The audit reader saves its position per IIS host and pool. Keep the cursor files when archiving daily logs. If the monitor exits while writing an audit batch, it can replay some entries on restart. Configure archive and retention for the daily logs as needed.

## Operation

- Plan maintenance by setting `AutoStart` to `false` and restarting the monitor before intentionally stopping the pool. This keeps auditing enabled. The monitor cannot reliably tell an intentional stop from a failure.
- Recovery only issues a start for a pool IIS reports as `Stopped`. It leaves unknown and transitional states alone and does not recycle a running pool. `Started` is an IIS state, not an HTTP health check.
- Connection and audit errors are logged independently. A failed poll does not trigger recovery. Recovery retries are spaced by `RetrySeconds` while the monitor is running; recurring attempts indicate a problem that should be fixed on the IIS server.
- Restart the monitor after editing settings.

| Setting | Default | Range |
| --- | --- | --- |
| `PollSeconds` | 10 | 2–3600 |
| `AuditSeconds` | 30 | 5–3600 |
| `CommandTimeoutSeconds` | 20 | 5–300 |
| `RetrySeconds` | 120 | 30–86400 |
| `InitialAuditHours` | 24 | 0–168; use 0 to skip historical events on first run |
