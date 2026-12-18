[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$Pool,
    [Parameter(Mandatory)][ValidateSet('State', 'Start', 'Events')][string]$Action,
    [long]$AfterRecord = 0,
    [int]$InitialAuditHours = 24,
    [switch]$UseHttps
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$remote = {
    param($Pool, $Action, $AfterRecord, $InitialAuditHours)

    $ErrorActionPreference = 'Stop'
    if ($Action -eq 'Events') {
        $head = (Get-WinEvent -LogName System -MaxEvents 1).RecordId
        $oldest = (Get-WinEvent -LogName System -Oldest -MaxEvents 1).RecordId
        $reset = $AfterRecord -gt $head
        $gap = $AfterRecord -gt 0 -and $AfterRecord -lt ($oldest - 1)
        $boundary = if ($reset -or $AfterRecord -eq 0) {
            $milliseconds = [long]([TimeSpan]::FromHours($InitialAuditHours).TotalMilliseconds)
            "TimeCreated[timediff(@SystemTime) <= $milliseconds]"
        } else {
            "EventRecordID > $AfterRecord"
        }
        $xpath = "*[System[Provider[@Name='Microsoft-Windows-WAS'] and ($boundary) and EventRecordID <= $head]]"
        $batch = @()
        try {
            $batch = @(Get-WinEvent -LogName System -FilterXPath $xpath -Oldest -MaxEvents 250)
        } catch {
            if ($_.FullyQualifiedErrorId -notlike 'NoMatchingEventsFound,*') { throw }
        }
        $events = @(
            foreach ($entry in $batch) {
                $xml = [xml]$entry.ToXml()
                $values = $xml.SelectNodes("//*[local-name()='EventData']/*[local-name()='Data'] | //*[local-name()='UserData']//*[not(*)]")
                if (@($values | Where-Object { $_.InnerText -ieq $Pool }).Count -eq 0) { continue }
                $message = $null
                try { $message = $entry.FormatDescription() } catch {}
                [ordered]@{
                    recordId = $entry.RecordId
                    eventId = $entry.Id
                    level = $entry.LevelDisplayName
                    occurredUtc = $entry.TimeCreated.ToUniversalTime().ToString('o')
                    message = $message
                    eventData = @($values | ForEach-Object { $_.InnerText })
                }
            }
        )
        $next = if ($batch.Count -eq 250) { $batch[-1].RecordId } else { $head }
        return [pscustomobject]@{ nextRecord = $next; reset = $reset; gap = $gap; events = $events }
    }

    Import-Module WebAdministration
    $before = [string](Get-WebAppPoolState -Name $Pool -ErrorAction Stop).Value
    if ([string]::IsNullOrWhiteSpace($before)) { throw "IIS did not return a state for pool '$Pool'." }
    if ($Action -eq 'State') { return [pscustomobject]@{ state = $before } }
    if ($before -ne 'Stopped') {
        return [pscustomobject]@{ state = $before; requested = $false }
    }
    try {
        Start-WebAppPool -Name $Pool -ErrorAction Stop | Out-Null
    } catch {
        return [pscustomobject]@{ requested = $true; error = $_.Exception.Message }
    }
    try {
        $after = [string](Get-WebAppPoolState -Name $Pool -ErrorAction Stop).Value
        return [pscustomobject]@{ state = $after; requested = $true }
    } catch {
        return [pscustomobject]@{ requested = $true; verificationError = $_.Exception.Message }
    }
}

$options = @{
    ComputerName = $Server
    Authentication = 'Kerberos'
    UseSSL = $UseHttps
    ScriptBlock = $remote
    ArgumentList = @($Pool, $Action, $AfterRecord, $InitialAuditHours)
}
Invoke-Command @options | ConvertTo-Json -Depth 8 -Compress
