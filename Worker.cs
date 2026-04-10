using System.Diagnostics;
using Microsoft.Extensions.Options;
using PrintAgent.Models;
using PrintAgent.Services;

namespace PrintAgent;

public sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly PrintJobClient _printJobClient;
    private readonly JobSignalClient _jobSignalClient;
    private readonly PrintExecutor _printExecutor;
    private readonly BackendOptions _backendOptions;
    private readonly PrintingOptions _printingOptions;
    private string _effectiveTempFolder = string.Empty;

    public Worker(
        ILogger<Worker> logger,
        PrintJobClient printJobClient,
        JobSignalClient jobSignalClient,
        PrintExecutor printExecutor,
        IOptions<BackendOptions> backendOptions,
        IOptions<PrintingOptions> printingOptions)
    {
        _logger = logger;
        _printJobClient = printJobClient;
        _jobSignalClient = jobSignalClient;
        _printExecutor = printExecutor;
        _backendOptions = backendOptions.Value;
        _printingOptions = printingOptions.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _effectiveTempFolder = ResolveTempFolder(_printingOptions.TempFolder);
        _logger.LogInformation("Pasta temporaria em uso: {TempFolder}", _effectiveTempFolder);
        _logger.LogInformation(
            "PrintAgent iniciado. TransportMode={TransportMode} PollSeconds={PollSeconds}",
            _backendOptions.TransportMode,
            _backendOptions.PollSeconds);
        _logger.LogInformation(
            "Configuracao de impressao: SumatraPath={SumatraPath}, PrinterA4={PrinterA4}, PrinterPhoto={PrinterPhoto}",
            _printingOptions.SumatraPath,
            _printingOptions.PrinterA4,
            _printingOptions.PrinterPhoto);
        _logger.LogInformation(
            "Configuracao de tentativa: MaxPrintAttempts={MaxPrintAttempts}, RetryDelaySeconds={RetryDelaySeconds}",
            Math.Max(1, _printingOptions.MaxPrintAttempts),
            Math.Max(0, _printingOptions.RetryDelaySeconds));

        try
        {
            await _printJobClient.EnsureApiKeyAsync(stoppingToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao inicializar ApiKey do agente.");
        }

        if (string.Equals(_backendOptions.TransportMode, "WebSocket", StringComparison.OrdinalIgnoreCase))
        {
            await RunWebSocketModeAsync(stoppingToken);
            _logger.LogInformation("PrintAgent finalizado.");
            return;
        }

        await RunPollingModeAsync(stoppingToken);
        _logger.LogInformation("PrintAgent finalizado.");
    }

    private async Task RunPollingModeAsync(CancellationToken stoppingToken)
    {
        var pollDelay = TimeSpan.FromSeconds(Math.Max(1, _backendOptions.PollSeconds));
        _logger.LogInformation("Executando em modo polling com intervalo de {PollSeconds}s.", pollDelay.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var hasJob = await ProcessSingleJobAsync(stoppingToken);
                if (!hasJob)
                {
                    await Task.Delay(pollDelay, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha no loop principal do worker.");
                await Task.Delay(pollDelay, stoppingToken);
            }
        }
    }

    private async Task RunWebSocketModeAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Executando em modo WebSocket. Path={SocketPath}",
            _backendOptions.WebSocketPath);

        await _jobSignalClient.RunAsync(
            onConnectedAsync: ProcessAvailableJobsAsync,
            onJobAvailableAsync: ProcessAvailableJobsAsync,
            cancellationToken: stoppingToken);
    }

    private async Task ProcessAvailableJobsAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var hasJob = await ProcessSingleJobAsync(cancellationToken);
            if (!hasJob)
            {
                return;
            }
        }
    }

    private async Task<bool> ProcessSingleJobAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_printingOptions.SumatraPath))
        {
            _logger.LogError("SumatraPDF nao encontrado em {Path}", _printingOptions.SumatraPath);
            return false;
        }

        var job = await _printJobClient.GetNextJobAsync(cancellationToken);
        if (job is null)
        {
            _logger.LogDebug("Nenhum job disponivel na fila.");
            return false;
        }

        _logger.LogInformation(
            "Job reservado: Id={Id} Tipo={TipoProduto} Quantidade={Quantidade} Cor={ModoCor} TotalPaginas={TotalPaginas} PaginasParaImpressao={PaginasParaImpressao}",
            job.Id,
            job.TipoProduto,
            job.Quantidade,
            job.ModoCor,
            job.TotalPaginas,
            string.IsNullOrWhiteSpace(job.PaginasParaImpressao) ? "todas" : job.PaginasParaImpressao);
        var jobStopwatch = Stopwatch.StartNew();

        await TryUpdateStatusAsync(job.Id, JobStatusUpdate.IMPRIMINDO, null, cancellationToken);

        var tempPdfPath = Path.Combine(_effectiveTempFolder, $"{job.Id}.pdf");

        try
        {
            _logger.LogInformation("Baixando PDF do job {Id}...", job.Id);
            var downloadStopwatch = Stopwatch.StartNew();
            await _printJobClient.DownloadFileAsync(job.FileUrl, tempPdfPath, cancellationToken);
            downloadStopwatch.Stop();
            _logger.LogInformation(
                "Download concluido para job {Id} em {ElapsedMs}ms.",
                job.Id,
                downloadStopwatch.ElapsedMilliseconds);

            var printStopwatch = Stopwatch.StartNew();
            var printResult = await TryPrintWithRetryAsync(job, tempPdfPath, cancellationToken);
            printStopwatch.Stop();

            if (printResult.Success)
            {
                await TryUpdateStatusAsync(job.Id, JobStatusUpdate.CONCLUIDO, null, cancellationToken);
                jobStopwatch.Stop();
                _logger.LogInformation("Job {Id} concluido.", job.Id);
                _logger.LogInformation(
                    "Tempos do job {Id}: Impressao={PrintMs}ms Total={TotalMs}ms",
                    job.Id,
                    printStopwatch.ElapsedMilliseconds,
                    jobStopwatch.ElapsedMilliseconds);
                return true;
            }

            _logger.LogError(
                "Job {Id} falhou na impressao. ExitCode={ExitCode} Mensagem={Message}",
                job.Id,
                printResult.ExitCode,
                printResult.Message);

            await TryUpdateStatusAsync(
                job.Id,
                JobStatusUpdate.ERRO,
                printResult.Message,
                cancellationToken);
            jobStopwatch.Stop();
            _logger.LogWarning(
                "Tempos do job {Id} com falha: Impressao={PrintMs}ms Total={TotalMs}ms",
                job.Id,
                printStopwatch.ElapsedMilliseconds,
                jobStopwatch.ElapsedMilliseconds);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Falha ao processar job {Id}.", job.Id);
            await TryUpdateStatusAsync(
                job.Id,
                JobStatusUpdate.ERRO,
                BuildShortError(ex),
                cancellationToken);
            jobStopwatch.Stop();
            _logger.LogWarning(
                "Tempos do job {Id} apos excecao: Total={TotalMs}ms",
                job.Id,
                jobStopwatch.ElapsedMilliseconds);
            return true;
        }
        finally
        {
            TryDeleteTempFile(tempPdfPath);
        }
    }

    private async Task<PrintExecutionResult> TryPrintWithRetryAsync(
        PrintJobDto job,
        string filePath,
        CancellationToken cancellationToken)
    {
        var maxPrintAttempts = Math.Max(1, _printingOptions.MaxPrintAttempts);
        var retryDelay = TimeSpan.FromSeconds(Math.Max(0, _printingOptions.RetryDelaySeconds));
        PrintExecutionResult? lastResult = null;

        for (var attempt = 1; attempt <= maxPrintAttempts; attempt++)
        {
            _logger.LogInformation(
                "Tentativa de impressao {Attempt}/{MaxAttempts} para job {Id}",
                attempt,
                maxPrintAttempts,
                job.Id);

            lastResult = await _printExecutor.ExecuteAsync(job, filePath, cancellationToken);
            if (lastResult.Success)
            {
                return lastResult;
            }

            if (attempt < maxPrintAttempts)
            {
                _logger.LogWarning(
                    "Tentativa {Attempt} falhou para job {Id}. Nova tentativa em {DelaySeconds}s. Mensagem={Message}",
                    attempt,
                    job.Id,
                    retryDelay.TotalSeconds,
                    lastResult.Message);

                if (retryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(retryDelay, cancellationToken);
                }
            }
        }

        return lastResult ?? new PrintExecutionResult(false, -1, "Falha desconhecida na impressao.");
    }

    private async Task TryUpdateStatusAsync(
        string jobId,
        JobStatusUpdate status,
        string? message,
        CancellationToken cancellationToken)
    {
        try
        {
            await _printJobClient.UpdateStatusAsync(jobId, status, message, cancellationToken);
            _logger.LogInformation("Status do job {Id} atualizado para {Status}.", jobId, status);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Falha ao atualizar status do job {Id} para {Status}.",
                jobId,
                status);
        }
    }

    private void TryDeleteTempFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Nao foi possivel remover arquivo temporario {FilePath}", filePath);
        }
    }

    private static string BuildShortError(Exception ex)
    {
        var summary = $"{ex.GetType().Name}: {ex.Message}";
        var firstStackLine = ex.StackTrace?
            .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(firstStackLine))
        {
            return $"{summary} | {firstStackLine.Trim()}";
        }

        return summary;
    }

    private string ResolveTempFolder(string configuredTempFolder)
    {
        if (TryCreateFolder(configuredTempFolder))
        {
            return configuredTempFolder;
        }

        var fallbackTempFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PrintAgent",
            "temp");

        if (TryCreateFolder(fallbackTempFolder))
        {
            _logger.LogWarning(
                "Nao foi possivel usar TempFolder configurado ({Configured}). Usando fallback {Fallback}.",
                configuredTempFolder,
                fallbackTempFolder);
            return fallbackTempFolder;
        }

        throw new InvalidOperationException(
            $"Nao foi possivel criar pasta temporaria. Configurada='{configuredTempFolder}' Fallback='{fallbackTempFolder}'.");
    }

    private static bool TryCreateFolder(string path)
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
}
