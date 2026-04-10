using System.Diagnostics;
using System.Drawing.Printing;
using Microsoft.Extensions.Options;
using PrintAgent.Models;

namespace PrintAgent.Services;

public sealed class PrintExecutor
{
    private static readonly TimeSpan PrinterCheckCacheTtl = TimeSpan.FromSeconds(30);

    private readonly PrintingOptions _printingOptions;
    private readonly ILogger<PrintExecutor> _logger;
    private readonly object _printerCacheLock = new();
    private readonly Dictionary<string, (bool Exists, DateTimeOffset CheckedAt)> _printerCheckCache = new(StringComparer.OrdinalIgnoreCase);

    public PrintExecutor(IOptions<PrintingOptions> printingOptions, ILogger<PrintExecutor> logger)
    {
        _printingOptions = printingOptions.Value;
        _logger = logger;
    }

    public async Task<PrintExecutionResult> ExecuteAsync(
        PrintJobDto job,
        string filePath,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(_printingOptions.SumatraPath))
        {
            return new PrintExecutionResult(
                Success: false,
                ExitCode: -1,
                Message: $"SumatraPDF nao encontrado em '{_printingOptions.SumatraPath}'.");
        }

        if (!File.Exists(filePath))
        {
            return new PrintExecutionResult(
                Success: false,
                ExitCode: -1,
                Message: $"Arquivo PDF nao encontrado em '{filePath}'.");
        }

        var printerName = ResolvePrinter(job.TipoProduto);
        if (string.IsNullOrWhiteSpace(printerName))
        {
            return new PrintExecutionResult(
                Success: false,
                ExitCode: -1,
                Message: "Impressora nao configurada.");
        }

        if (!PrinterExistsCached(printerName))
        {
            return new PrintExecutionResult(
                Success: false,
                ExitCode: -1,
                Message: "Impressora nao encontrada.");
        }

        var printSettings = BuildPrintSettings(job);
        var processStartInfo = BuildProcessInfo(printerName, printSettings, filePath);

        _logger.LogInformation(
            "Executando Sumatra para job {JobId}. Impressora={Printer} Settings={Settings}",
            job.Id,
            printerName,
            printSettings);

        using var process = new Process { StartInfo = processStartInfo };

        try
        {
            if (!process.Start())
            {
                return new PrintExecutionResult(false, -1, "Nao foi possivel iniciar o processo do SumatraPDF.");
            }
        }
        catch (Exception ex)
        {
            return new PrintExecutionResult(false, -1, $"Falha ao iniciar SumatraPDF: {ex.Message}");
        }

        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Ignorado.
            }
        });

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            _logger.LogInformation(
                "Sumatra finalizou para job {JobId}. ExitCode={ExitCode}",
                job.Id,
                process.ExitCode);

            if (process.ExitCode == 0)
            {
                return new PrintExecutionResult(true, process.ExitCode, "Impressao enviada com sucesso.");
            }

            var message = $"Sumatra retornou exit code {process.ExitCode}. Erro: {Truncate(stderr)}";
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                _logger.LogWarning("Saida Sumatra para job {JobId}: {Output}", job.Id, Truncate(stdout));
            }

            return new PrintExecutionResult(false, process.ExitCode, message);
        }
        catch (OperationCanceledException)
        {
            return new PrintExecutionResult(false, -1, "Operacao cancelada.");
        }
    }

    private string ResolvePrinter(TipoProduto tipoProduto)
    {
        return tipoProduto == TipoProduto.FOTO_10x15
            ? _printingOptions.PrinterPhoto
            : _printingOptions.PrinterA4;
    }

    private string BuildPrintSettings(PrintJobDto job)
    {
        var rawSettings = job.TipoProduto == TipoProduto.FOTO_10x15
            ? _printingOptions.PrintSettingsPhoto
            : _printingOptions.PrintSettingsA4;

        var settings = rawSettings
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();

        if (job.ModoCor == ModoCor.PB &&
            !settings.Any(value => value.Equals("monochrome", StringComparison.OrdinalIgnoreCase)))
        {
            settings.Add("monochrome");
        }

        if (job.Quantidade > 1)
        {
            settings.Add($"{job.Quantidade}x");
        }

        var pagesSelection = NormalizePagesSelection(job.PaginasParaImpressao);
        if (!string.IsNullOrWhiteSpace(pagesSelection))
        {
            settings.Add(pagesSelection);
        }

        return string.Join(',', settings);
    }

    private ProcessStartInfo BuildProcessInfo(
        string printerName,
        string printSettings,
        string filePath)
    {
        var processStartInfo = new ProcessStartInfo
        {
            FileName = _printingOptions.SumatraPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        processStartInfo.ArgumentList.Add("-print-to");
        processStartInfo.ArgumentList.Add(printerName);
        processStartInfo.ArgumentList.Add("-print-settings");
        processStartInfo.ArgumentList.Add(printSettings);

        if (_printingOptions.Silent)
        {
            processStartInfo.ArgumentList.Add("-silent");
        }

        processStartInfo.ArgumentList.Add(filePath);
        return processStartInfo;
    }

    private bool PrinterExistsCached(string printerName)
    {
        var now = DateTimeOffset.UtcNow;

        lock (_printerCacheLock)
        {
            if (_printerCheckCache.TryGetValue(printerName, out var cached) &&
                now - cached.CheckedAt <= PrinterCheckCacheTtl)
            {
                return cached.Exists;
            }
        }

        var exists = PrinterExists(printerName);

        lock (_printerCacheLock)
        {
            _printerCheckCache[printerName] = (exists, now);
        }

        return exists;
    }

    private static bool PrinterExists(string printerName)
    {
        foreach (string installedPrinter in PrinterSettings.InstalledPrinters)
        {
            if (installedPrinter.Equals(printerName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string Truncate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "<vazio>";
        }

        const int maxLength = 400;
        return value.Length <= maxLength
            ? value
            : value[..maxLength];
    }

    private static string NormalizePagesSelection(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return value.Replace(" ", string.Empty, StringComparison.Ordinal);
    }
}
