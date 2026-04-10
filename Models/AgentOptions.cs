namespace PrintAgent.Models;

public sealed class BackendOptions
{
    public string BaseUrl { get; set; } = "http://localhost:5000";
    public string ApiKey { get; set; } = string.Empty;
    public string ApiKeyBootstrapPath { get; set; } = "/api/agent/key";
    public string TransportMode { get; set; } = "WebSocket";
    public string WebSocketPath { get; set; } = "/ws/print-jobs";
    public int WebSocketReconnectSeconds { get; set; } = 3;
    public int PollSeconds { get; set; } = 3;
    public int TimeoutSeconds { get; set; } = 30;
    public int NextJobTimeoutSeconds { get; set; } = 10;
    public int StatusTimeoutSeconds { get; set; } = 5;
    public int DownloadTimeoutSeconds { get; set; } = 120;
    public string NextJobPath { get; set; } = "/api/print-jobs/next";
    public string StatusPathTemplate { get; set; } = "/api/print-jobs/{id}/status";
}

public sealed class PrintingOptions
{
    public string SumatraPath { get; set; } = @"C:\Program Files\SumatraPDF\SumatraPDF.exe";
    public string PrinterA4 { get; set; } = string.Empty;
    public string PrinterPhoto { get; set; } = string.Empty;
    public string TempFolder { get; set; } = @"C:\print-agent\temp";
    public string PrintSettingsA4 { get; set; } = "fit";
    public string PrintSettingsPhoto { get; set; } = "fit";
    public bool Silent { get; set; } = true;
    public int MaxPrintAttempts { get; set; } = 3;
    public int RetryDelaySeconds { get; set; } = 2;
}

public sealed class FileLoggingOptions
{
    public string LogFolder { get; set; } = @"C:\print-agent\logs";
    public string LogLevel { get; set; } = "Information";
}
