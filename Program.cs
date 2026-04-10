using Microsoft.Extensions.Options;
using PrintAgent;
using PrintAgent.Models;
using PrintAgent.Services;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "PrintAgent";
});

builder.Services.Configure<BackendOptions>(builder.Configuration.GetSection("Backend"));
builder.Services.Configure<PrintingOptions>(builder.Configuration.GetSection("Printing"));
builder.Services.Configure<FileLoggingOptions>(builder.Configuration.GetSection("Logging"));

var loggingOptions = builder.Configuration.GetSection("Logging").Get<FileLoggingOptions>() ?? new FileLoggingOptions();
var minimumLogLevel = Enum.TryParse<LogLevel>(loggingOptions.LogLevel, ignoreCase: true, out var parsedLogLevel)
    ? parsedLogLevel
    : LogLevel.Information;
var resolvedLogFolder = ResolveWritableFolder(
    configuredPath: loggingOptions.LogFolder,
    fallbackSubFolder: "logs");

loggingOptions.LogFolder = resolvedLogFolder;
builder.Services.PostConfigure<FileLoggingOptions>(options =>
{
    options.LogFolder = resolvedLogFolder;
});

builder.Logging.ClearProviders();
builder.Logging.SetMinimumLevel(minimumLogLevel);
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
});
builder.Logging.AddProvider(new DailyFileLoggerProvider(resolvedLogFolder, minimumLogLevel));

builder.Services.AddHttpClient<PrintJobClient>((serviceProvider, client) =>
{
    var backend = serviceProvider.GetRequiredService<IOptions<BackendOptions>>().Value;

    if (string.IsNullOrWhiteSpace(backend.BaseUrl))
    {
        throw new InvalidOperationException("Backend:BaseUrl nao configurado.");
    }

    client.BaseAddress = new Uri(backend.BaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(Math.Max(1, backend.TimeoutSeconds));

    if (!string.IsNullOrWhiteSpace(backend.ApiKey))
    {
        client.DefaultRequestHeaders.Remove("X-API-KEY");
        client.DefaultRequestHeaders.Add("X-API-KEY", backend.ApiKey);
    }
});

builder.Services.AddSingleton<JobSignalClient>();
builder.Services.AddSingleton<PrintExecutor>();
builder.Services.AddHostedService<Worker>();

try
{
    var host = builder.Build();
    await host.RunAsync();
}
catch (Exception ex)
{
    WriteFatalLog(ex, resolvedLogFolder);
    throw;
}

static string ResolveWritableFolder(string configuredPath, string fallbackSubFolder)
{
    if (TryCreateFolder(configuredPath))
    {
        return configuredPath;
    }

    var fallbackFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PrintAgent",
        fallbackSubFolder);

    if (TryCreateFolder(fallbackFolder))
    {
        Console.Error.WriteLine(
            $"Nao foi possivel usar a pasta configurada. Usando fallback em '{fallbackFolder}'.");
        return fallbackFolder;
    }

    throw new InvalidOperationException(
        $"Falha ao criar pasta de trabalho. Configurada='{configuredPath}' Fallback='{fallbackFolder}'.");
}

static bool TryCreateFolder(string path)
{
    if (string.IsNullOrWhiteSpace(path))
    {
        return false;
    }

    try
    {
        Directory.CreateDirectory(path);
        return true;
    }
    catch
    {
        return false;
    }
}

static void WriteFatalLog(Exception exception, string logFolder)
{
    try
    {
        Directory.CreateDirectory(logFolder);
        var filePath = Path.Combine(logFolder, $"print-agent-fatal-{DateTime.Now:yyyy-MM-dd}.log");
        var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {exception}";
        File.AppendAllText(filePath, line + Environment.NewLine);
    }
    catch
    {
        // Evita falha adicional durante escrita do log fatal.
    }
}
