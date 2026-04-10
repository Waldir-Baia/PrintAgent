using System.Text.Json.Serialization;

namespace PrintAgent.Models;

public enum TipoProduto
{
    A4,
    FOTO_10x15
}

public enum ModoCor
{
    COLOR,
    PB
}

public enum Acabamento
{
    PADRAO,
    SEM_BORDA
}

public enum JobStatusUpdate
{
    IMPRIMINDO,
    CONCLUIDO,
    ERRO
}

public sealed record PrintJobDto(
    string Id,
    string FileUrl,
    TipoProduto TipoProduto,
    ModoCor ModoCor,
    int Quantidade,
    Acabamento? Acabamento,
    int TotalPaginas,
    string? PaginasParaImpressao
);

public sealed record UpdateJobStatusRequest(
    JobStatusUpdate Status,
    string? Message
);

public sealed record PrintExecutionResult(
    bool Success,
    int ExitCode,
    string Message
);
