using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed class Monitor(Settings settings, string directory, bool console)
{
    private readonly RemoteIis remote = new(settings);
    private readonly object logLock = new();
    private string? lastState;
    private string? stateError;
    private string? auditError;
    private long? lastAttempt;
    private string? pendingAttempt;

    public async Task Run(CancellationToken stopping)
    {
        Directory.CreateDirectory(directory);
        Log("monitor_started", new { settings.AutoStart });
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var loops = new[] { Poll(lifetime.Token), ReadAudit(lifetime.Token) };
        await Task.WhenAny(loops);
        lifetime.Cancel();
        try { await Task.WhenAll(loops); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        Log("monitor_stopped", new { pendingAttempt });
    }

    private async Task Poll(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            await PollOnce(stopping);
            await Task.Delay(TimeSpan.FromSeconds(settings.PollSeconds), stopping);
        }
    }

    private async Task PollOnce(CancellationToken stopping)
    {
        string state;
        try { state = (await remote.Run<PoolReply>("State", stopping)).ReadState(); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            if (stateError != error.Message)
                Log("state_read_failed", new { error = error.Message });
            stateError = error.Message;
            return;
        }

        if (stateError is not null)
            Log("state_read_restored", new { state });
        stateError = null;
        Observe(state, "poll");
        if (pendingAttempt is { } pending &&
            (state is "Started" or "Stopped" || RetryElapsed()))
        {
            Log("recovery_followup", new { attemptId = pending, observedState = state });
            pendingAttempt = null;
        }

        if (state != "Stopped" || !settings.AutoStart || !RetryElapsed()) return;

        var attemptId = Guid.NewGuid().ToString("N");
        Log("recovery_attempt", new { attemptId, state });
        lastAttempt = Stopwatch.GetTimestamp();
        PoolReply result;
        try { result = await remote.Run<PoolReply>("Start", stopping); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            pendingAttempt = attemptId;
            Log("recovery_unverified", new { attemptId, error = error.Message });
            return;
        }
        catch (OperationCanceledException)
        {
            pendingAttempt = attemptId;
            Log("recovery_unverified", new { attemptId, error = "Monitor stopped before the remote reply." });
            throw;
        }

        if (result.Error is not null)
            Log("recovery_failed", new { attemptId, error = result.Error });
        else if (!result.Requested)
            Log("recovery_skipped", new { attemptId, state = result.State });
        else if (result.State == "Started")
            Log("recovery_confirmed", new { attemptId, state = result.State });
        else
        {
            pendingAttempt = attemptId;
            Log("recovery_unverified", new { attemptId, state = result.State, error = result.VerificationError });
        }
        if (result.State is "Started" or "Stopped" or "Starting" or "Stopping" or "Unknown")
            Observe(result.State, "recovery", attemptId);
    }

    private bool RetryElapsed() =>
        lastAttempt is not { } attempt || Stopwatch.GetElapsedTime(attempt).TotalSeconds >= settings.RetrySeconds;

    private void Observe(string state, string source, string? attemptId = null)
    {
        if (state == lastState) return;
        Log(lastState is null ? "pool_state_initial" : "pool_state_changed",
            new { previous = lastState, state, source, attemptId });
        lastState = state;
    }

    private async Task ReadAudit(CancellationToken stopping)
    {
        var target = $"{settings.Server.ToUpperInvariant()}\n{settings.Pool.ToUpperInvariant()}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(target)));
        var cursorFile = Path.Combine(directory, $"was-{key}.cursor");
        long cursor = 0;
        if (File.Exists(cursorFile) &&
            (!long.TryParse(File.ReadAllText(cursorFile), NumberStyles.None, CultureInfo.InvariantCulture, out cursor) || cursor < 0))
        {
            Log("audit_cursor_invalid", new { cursorFile });
            cursor = 0;
        }
        while (!stopping.IsCancellationRequested)
        {
            AuditBatch? batch = null;
            try
            {
                batch = await remote.Run<AuditBatch>("Events", stopping, cursor);
                if (batch.Events is null || batch.NextRecord < 0 || (batch.NextRecord < cursor && !batch.Reset))
                    throw new InvalidDataException("The WAS audit query returned an invalid cursor or event list.");
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                batch = null;
                if (auditError != error.Message)
                    Log("audit_read_failed", new { error = error.Message });
                auditError = error.Message;
            }
            if (batch is not null)
            {
                if (auditError is not null) Log("audit_read_restored");
                auditError = null;
                if (batch.Reset || batch.Gap) Log("audit_gap", new { previousRecord = cursor, batch.Reset, batch.Gap });
                foreach (var entry in batch.Events) Log("was_event", entry);
                if (batch.NextRecord != cursor)
                {
                    File.WriteAllText(cursorFile + ".tmp", batch.NextRecord.ToString(CultureInfo.InvariantCulture));
                    File.Move(cursorFile + ".tmp", cursorFile, overwrite: true);
                    cursor = batch.NextRecord;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(settings.AuditSeconds), stopping);
        }
    }

    private void Log(string kind, object? detail = null)
    {
        lock (logLock)
        {
            var utc = DateTimeOffset.UtcNow;
            var date = utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var line = JsonSerializer.Serialize(new { utc, kind, settings.Server, settings.Pool, detail }, Program.Json);
            File.AppendAllText(Path.Combine(directory, $"audit-{date}.jsonl"), line + Environment.NewLine);
            if (console) Console.WriteLine(line);
        }
    }
}
