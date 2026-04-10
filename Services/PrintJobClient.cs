using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using PrintAgent.Models;

namespace PrintAgent.Services;

public sealed class PrintJobClient
{
    private sealed record AgentKeyResponse(string ApiKey);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient _httpClient;
    private readonly BackendOptions _backendOptions;
    private readonly ILogger<PrintJobClient> _logger;
    private bool _apiKeyHeaderConfigured;

    public PrintJobClient(
        HttpClient httpClient,
        IOptions<BackendOptions> backendOptions,
        ILogger<PrintJobClient> logger)
    {
        _httpClient = httpClient;
        _backendOptions = backendOptions.Value;
        _logger = logger;

        TryApplyApiKeyHeader(_backendOptions.ApiKey);
    }

    public async Task<PrintJobDto?> GetNextJobAsync(CancellationToken cancellationToken)
    {
        var timeoutSeconds = ResolveTimeoutSeconds(
            _backendOptions.NextJobTimeoutSeconds,
            _backendOptions.TimeoutSeconds,
            defaultTimeoutSeconds: 10);
        using var timeoutCts = CreateOperationTimeoutCts(timeoutSeconds, cancellationToken);
        var requestToken = timeoutCts.Token;

        try
        {
            await EnsureApiKeyAsync(requestToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, _backendOptions.NextJobPath);
            using var response = await _httpClient.SendAsync(request, requestToken);

            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await SafeReadBodyAsync(response, requestToken);
                throw new HttpRequestException(
                    $"Falha ao buscar proximo job. Status={(int)response.StatusCode}. Body={body}");
            }

            var result = await response.Content.ReadFromJsonAsync<PrintJobDto>(JsonOptions, requestToken);
            if (result is null)
            {
                throw new InvalidOperationException("Backend retornou payload vazio para o proximo job.");
            }

            return result;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw BuildTimeoutException("buscar proximo job", timeoutSeconds, ex);
        }
    }

    public async Task UpdateStatusAsync(
        string jobId,
        JobStatusUpdate status,
        string? message,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = ResolveTimeoutSeconds(
            _backendOptions.StatusTimeoutSeconds,
            _backendOptions.TimeoutSeconds,
            defaultTimeoutSeconds: 5);
        using var timeoutCts = CreateOperationTimeoutCts(timeoutSeconds, cancellationToken);
        var requestToken = timeoutCts.Token;

        await EnsureApiKeyAsync(requestToken);
        var path = _backendOptions.StatusPathTemplate.Replace(
            "{id}",
            Uri.EscapeDataString(jobId),
            StringComparison.OrdinalIgnoreCase);

        var payload = new UpdateJobStatusRequest(status, message);
        using var response = await _httpClient.PostAsJsonAsync(path, payload, JsonOptions, requestToken);

        if (!response.IsSuccessStatusCode)
        {
            var body = await SafeReadBodyAsync(response, requestToken);
            throw new HttpRequestException(
                $"Falha ao atualizar status do job {jobId}. Status={(int)response.StatusCode}. Body={body}");
        }
    }

    public async Task DownloadFileAsync(
        string fileUrl,
        string destinationFilePath,
        CancellationToken cancellationToken)
    {
        var timeoutSeconds = ResolveTimeoutSeconds(
            _backendOptions.DownloadTimeoutSeconds,
            _backendOptions.TimeoutSeconds,
            defaultTimeoutSeconds: 120);
        using var timeoutCts = CreateOperationTimeoutCts(timeoutSeconds, cancellationToken);
        var requestToken = timeoutCts.Token;

        await EnsureApiKeyAsync(requestToken);
        var fileUri = BuildFileUri(fileUrl);

        using var request = new HttpRequestMessage(HttpMethod.Get, fileUri);
        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            requestToken);

        if (!response.IsSuccessStatusCode)
        {
            var body = await SafeReadBodyAsync(response, requestToken);
            throw new HttpRequestException(
                $"Falha ao baixar arquivo do job. Status={(int)response.StatusCode}. Body={body}");
        }

        await using var inputStream = await response.Content.ReadAsStreamAsync(requestToken);
        await using var outputStream = new FileStream(
            destinationFilePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);

        await inputStream.CopyToAsync(outputStream, requestToken);
        _logger.LogInformation("Arquivo baixado para {FilePath}", destinationFilePath);
    }

    public async Task EnsureApiKeyAsync(CancellationToken cancellationToken)
    {
        if (_apiKeyHeaderConfigured)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_backendOptions.ApiKey))
        {
            TryApplyApiKeyHeader(_backendOptions.ApiKey);
            return;
        }

        if (string.IsNullOrWhiteSpace(_backendOptions.ApiKeyBootstrapPath))
        {
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, _backendOptions.ApiKeyBootstrapPath);
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Timeout ao tentar bootstrap da ApiKey do agente.");
            return;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Nao foi possivel obter ApiKey via bootstrap. Status={StatusCode}",
                    (int)response.StatusCode);
                return;
            }

            var bootstrapResult = await response.Content.ReadFromJsonAsync<AgentKeyResponse>(JsonOptions, cancellationToken);
            if (bootstrapResult is null || string.IsNullOrWhiteSpace(bootstrapResult.ApiKey))
            {
                _logger.LogWarning("Bootstrap de ApiKey retornou valor vazio.");
                return;
            }

            _backendOptions.ApiKey = bootstrapResult.ApiKey;
            TryApplyApiKeyHeader(bootstrapResult.ApiKey);
            _logger.LogInformation("ApiKey do agente carregada via endpoint de bootstrap.");
        }
    }

    private Uri BuildFileUri(string fileUrl)
    {
        if (Uri.TryCreate(fileUrl, UriKind.Absolute, out var absoluteUri))
        {
            return absoluteUri;
        }

        if (_httpClient.BaseAddress is null)
        {
            throw new InvalidOperationException("BaseAddress do HttpClient nao configurado.");
        }

        return new Uri(_httpClient.BaseAddress, fileUrl);
    }

    private static async Task<string> SafeReadBodyAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            return body.Length > 500 ? body[..500] : body;
        }
        catch
        {
            return "<body indisponivel>";
        }
    }

    private void TryApplyApiKeyHeader(string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return;
        }

        _httpClient.DefaultRequestHeaders.Remove("X-API-KEY");
        _httpClient.DefaultRequestHeaders.Add("X-API-KEY", apiKey);
        _apiKeyHeaderConfigured = true;
    }

    private static CancellationTokenSource CreateOperationTimeoutCts(
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
        return cts;
    }

    private static int ResolveTimeoutSeconds(
        int operationTimeoutSeconds,
        int fallbackTimeoutSeconds,
        int defaultTimeoutSeconds)
    {
        if (operationTimeoutSeconds > 0)
        {
            return operationTimeoutSeconds;
        }

        if (fallbackTimeoutSeconds > 0)
        {
            return fallbackTimeoutSeconds;
        }

        return Math.Max(1, defaultTimeoutSeconds);
    }

    private static TimeoutException BuildTimeoutException(
        string operation,
        int timeoutSeconds,
        Exception innerException)
    {
        return new TimeoutException(
            $"Tempo limite de {timeoutSeconds}s excedido ao {operation}.",
            innerException);
    }
}
