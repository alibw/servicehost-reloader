using System.Diagnostics;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;

internal static class Program
{
    internal const string ServiceName = "ServiceHostReloader";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Length == 0)
            {
                using var service = new ReloaderService();
                ServiceBase.Run(service);
                return service.ExitCode;
            }

            if (args is not (["--check"] or ["--console"]))
                throw new ArgumentException("Usage: ServiceHostReloader.exe [--check | --console]");

            using var stopping = new CancellationTokenSource();
            Console.CancelKeyPress += (_, signal) => { signal.Cancel = true; stopping.Cancel(); };
            var settings = Settings.Load();
            if (args is ["--check"])
            {
                var remote = new RemoteIis(settings);
                var state = await remote.Run<PoolReply>("State", stopping.Token);
                var audit = await remote.Run<AuditBatch>("Events", stopping.Token);
                Console.WriteLine($"Pool {settings.Pool} on {settings.Server}: {state.ReadState()}; WAS audit readable ({audit.Events.Length} matching events in the first batch).");
            }
            else
            {
                await new Monitor(settings, Path.Combine(AppContext.BaseDirectory, "logs"), true).Run(stopping.Token);
            }
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    internal static void ReportServiceFailure(Exception error)
    {
        EventLog.WriteEntry(ServiceName, error.ToString(), EventLogEntryType.Error);
    }
}

internal sealed class ReloaderService : ServiceBase
{
    private readonly CancellationTokenSource stopping = new();
    private Task? worker;

    public ReloaderService()
    {
        ServiceName = Program.ServiceName;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        Monitor monitor;
        try
        {
            monitor = new Monitor(Settings.Load(),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), ServiceName), false);
        }
        catch (Exception error)
        {
            Program.ReportServiceFailure(error);
            throw;
        }
        worker = Task.Run(async () =>
        {
            try { await monitor.Run(stopping.Token); }
            catch (Exception error)
            {
                try { Program.ReportServiceFailure(error); }
                finally { Environment.Exit(1); }
            }
        });
    }

    protected override void OnStop()
    {
        stopping.Cancel();
        if (worker?.Wait(TimeSpan.FromSeconds(15)) == false)
            Environment.Exit(1);
    }
}

internal sealed record Settings
{
    public string Server { get; init; } = "";
    public string Pool { get; init; } = "servicehost";
    public bool AutoStart { get; init; }
    public bool UseHttps { get; init; }
    public int PollSeconds { get; init; } = 10;
    public int AuditSeconds { get; init; } = 30;
    public int CommandTimeoutSeconds { get; init; } = 20;
    public int RetrySeconds { get; init; } = 120;
    public int InitialAuditHours { get; init; } = 24;

    public static Settings Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Program.Json)
            ?? throw new InvalidDataException("appsettings.json must contain a settings object.");
        if (string.IsNullOrWhiteSpace(settings.Server) || settings.Server == "iis-server.example.com" ||
            Uri.CheckHostName(settings.Server) != UriHostNameType.Dns || !settings.Server.Contains('.'))
            throw new InvalidDataException("Set Server in appsettings.json to the IIS server's Kerberos DNS name (FQDN).");
        if (string.IsNullOrWhiteSpace(settings.Pool) || settings.Pool.StartsWith('-') ||
            settings.Pool.Any(character => char.IsControl(character) || "*?[]".Contains(character)))
            throw new InvalidDataException("Set Pool to a valid IIS application pool name.");
        if (settings.PollSeconds is < 2 or > 3600 || settings.AuditSeconds is < 5 or > 3600 ||
            settings.CommandTimeoutSeconds is < 5 or > 300 || settings.RetrySeconds is < 30 or > 86400 ||
            settings.InitialAuditHours is < 0 or > 168)
            throw new InvalidDataException("One or more monitoring intervals are outside the supported range; see README.md.");
        return settings;
    }
}

internal sealed class RemoteIis(Settings settings)
{
    public async Task<T> Run<T>(string action, CancellationToken stopping, long afterRecord = 0)
    {
        stopping.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File",
            Path.Combine(AppContext.BaseDirectory, "Invoke-IisPool.ps1"), "-Server", settings.Server,
            "-Pool", settings.Pool, "-Action", action, "-AfterRecord",
            afterRecord.ToString(System.Globalization.CultureInfo.InvariantCulture), "-InitialAuditHours",
            settings.InitialAuditHours.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(argument);
        if (settings.UseHttps) start.ArgumentList.Add("-UseHttps");

        using var command = Process.Start(start) ?? throw new InvalidOperationException("Could not launch Windows PowerShell.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.CommandTimeoutSeconds));
        var output = command.StandardOutput.ReadToEndAsync(deadline.Token);
        var errors = command.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await Task.WhenAll(command.WaitForExitAsync(deadline.Token), output, errors);
        }
        catch (OperationCanceledException)
        {
            try { command.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (command.HasExited) { }
            stopping.ThrowIfCancellationRequested();
            throw new System.TimeoutException($"WinRM {action} exceeded {settings.CommandTimeoutSeconds} seconds.");
        }
        var error = (await errors).Trim();
        if (command.ExitCode != 0 || error.Length > 0)
            throw new InvalidOperationException($"WinRM {action} failed: {error} (exit {command.ExitCode}).");
        return JsonSerializer.Deserialize<T>(await output, Program.Json)
            ?? throw new InvalidDataException($"WinRM {action} returned no result.");
    }
}

internal sealed record PoolReply(string? State, bool Requested, string? Error, string? VerificationError)
{
    public string ReadState() => State switch
    {
        "Starting" or "Started" or "Stopping" or "Stopped" or "Unknown" => State,
        _ => throw new InvalidDataException($"IIS returned an unexpected pool state: {State ?? "(empty)"}.")
    };
}

internal sealed record AuditBatch(long NextRecord, bool Reset, bool Gap, JsonElement[] Events);
