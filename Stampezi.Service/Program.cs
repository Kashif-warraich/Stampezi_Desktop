using Serilog;
using Serilog.Events;
using Stampezi.Service;

if (args.Contains("--self-check")) return SelfCheck.Run();

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options => options.ServiceName = "Stampezi");

// The default is 30 seconds, and a hosted service that does not return on cancellation
// makes the host wait every one of them before killing itself. That is not academic: the
// updater stops this service before replacing its exe, and an installer that waits 30s to
// see STOPPED gave up first - the update aborted, every time, on every shop. Nothing here
// has cleanup worth more than a few seconds.
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(5));

// Per-shop settings, editable on the shop PC without touching the published app. Added last
// so it overrides appsettings.json. reloadOnChange: an edit takes effect on the next cycle.
// Optional so a dev machine still starts; Validate() then fails loudly on a missing licence.
builder.Configuration.AddIniFile(StampeziOptions.SetupIniPath, optional: true, reloadOnChange: true);

// Serilog: rolling files under ProgramData, which a service account can always write to
// (unlike the install directory) and support can zip up from a shop PC. Console stays for
// `dotnet run`. Settings can be overridden from appsettings.json under "Serilog".
builder.Services.AddSerilog((services, configuration) => configuration
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services)
    .MinimumLevel.Information()
    .MinimumLevel.Override("System.Net.Http.HttpClient", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Service", "Stampezi.Service")
    .WriteTo.Console()
    .WriteTo.File(
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Stampezi", "logs", "service-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 14,
        // Structured payload per line: greppable by field, not just by message text.
        outputTemplate: "{Timestamp:o} [{Level:u3}] {SourceContext} {Message:lj} {Properties:j}{NewLine}{Exception}"));

builder.Services.AddOptions<StampeziOptions>()
    .Bind(builder.Configuration)
    .Validate(options =>
    {
        options.Validate();
        return true;
    })
    .ValidateOnStart();

var apiBaseUrl = builder.Configuration["ApiBaseUrl"] ?? "";
builder.Services.AddHttpClient("api", client =>
{
    // Trailing slash matters: without it, BaseAddress + "api/…" drops the last path segment.
    client.BaseAddress = new Uri(apiBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(30);
});
builder.Services.AddHttpClient("storage", client => client.Timeout = TimeSpan.FromMinutes(10));
// The installer is ~230 MB and shops are on ordinary broadband; ten minutes is not enough.
builder.Services.AddHttpClient("update", client => client.Timeout = TimeSpan.FromHours(2));

builder.Services.AddSingleton<ServiceEvents>();
builder.Services.AddSingleton<LicenseCacheStore>();
builder.Services.AddSingleton<AgentUpdater>();

// Singleton + hosted, so other code can call BroadcastEvent on the same instance.
builder.Services.AddSingleton<PipeServerService>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<PipeServerService>());

builder.Services.AddHostedService<PollingFallbackService>();
builder.Services.AddHostedService<LicenseCheckService>();
builder.Services.AddHostedService<LocalCleanupService>();
builder.Services.AddHostedService<NotifierSupervisorService>();

var host = builder.Build();
host.Run();
return 0;
