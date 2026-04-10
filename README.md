# PrintAgent (Windows Service)

Agente de impressao para Windows que recebe eventos via WebSocket do backend, baixa PDF e imprime via SumatraPDF.

## Stack

- \.NET 10
- Worker Service (`BackgroundService`)
- `Microsoft.Extensions.Hosting.WindowsServices`
- `HttpClientFactory`
- `System.Text.Json`

## Fluxo implementado

Para cada job retornado por `GET /api/print-jobs/next`:

1. Atualiza status para `IMPRIMINDO`
2. Baixa o arquivo PDF (`fileUrl`) para `TempFolder\\{id}.pdf`
3. Imprime via SumatraPDF
4. Em sucesso: `POST status CONCLUIDO`
5. Em falha: `POST status ERRO` com mensagem resumida

Regras extras:

- Retry de impressao: 3 tentativas com delay de 2s
- Modo de transporte configuravel (`WebSocket` ou `Polling`)
- Logging em arquivo diario (`print-agent-YYYY-MM-DD.log`)
- Suporte a `A4` e `FOTO_10x15` (impressoras logicas diferentes ou mesma impressora)

## Estrutura

```text
PrintAgent/
  Program.cs
  Worker.cs
  Models/
    AgentOptions.cs
    PrintJobDto.cs
  Services/
    JobSignalClient.cs
    PrintJobClient.cs
    PrintExecutor.cs
    DailyFileLogger.cs
  appsettings.json
  appsettings.Production.json
```

## Configuracao

Arquivo: [appsettings.json](c:/Apps/Apis/wbn_aut_imp/PrintAgent/appsettings.json)

```json
{
  "Backend": {
    "BaseUrl": "http://localhost:5000",
    "ApiKey": "homolog-print-agent-key-2026",
    "ApiKeyBootstrapPath": "/api/agent/key",
    "TransportMode": "WebSocket",
    "WebSocketPath": "/ws/print-jobs",
    "WebSocketReconnectSeconds": 3,
    "PollSeconds": 3,
    "TimeoutSeconds": 30,
    "NextJobTimeoutSeconds": 10,
    "StatusTimeoutSeconds": 5,
    "DownloadTimeoutSeconds": 120,
    "NextJobPath": "/api/print-jobs/next",
    "StatusPathTemplate": "/api/print-jobs/{id}/status"
  },
  "Printing": {
    "SumatraPath": "C:\\Program Files\\SumatraPDF\\SumatraPDF.exe",
    "PrinterA4": "Minha Impressora A4",
    "PrinterPhoto": "Minha Impressora Foto 10x15",
    "TempFolder": "C:\\print-agent\\temp",
    "PrintSettingsA4": "fit",
    "PrintSettingsPhoto": "fit",
    "Silent": true,
    "MaxPrintAttempts": 3,
    "RetryDelaySeconds": 2
  },
  "Logging": {
    "LogFolder": "C:\\print-agent\\logs",
    "LogLevel": "Information"
  }
}
```

## Comando Sumatra usado

Formato:

```bash
SumatraPDF.exe -print-to "<PrinterName>" -print-settings "<settings-list>" -silent "<File.pdf>"
```

Notas:

- O agente adiciona `Nx` automaticamente na lista quando `quantidade > 1` (ex.: `2x`, `3x`)
- Para `PB`, o agente adiciona `monochrome` se ainda nao estiver na lista de settings

## ApiKey em homologacao

- API exposta para bootstrap da chave: `GET /api/agent/key`
- Se `Backend:ApiKey` estiver vazio, o agente tenta obter a chave automaticamente por `ApiKeyBootstrapPath`.
- Em homologacao atual, a chave padrao configurada e `homolog-print-agent-key-2026`.

## Publicacao e instalacao como Windows Service

1. Publicar:

```bash
dotnet publish -c Release -o C:\print-agent
```

2. Criar servico:

```bash
sc.exe create PrintAgent binPath= "C:\print-agent\PrintAgent.exe" start= auto
```

3. Iniciar servico:

```bash
sc.exe start PrintAgent
```

4. Parar e remover:

```bash
sc.exe stop PrintAgent
sc.exe delete PrintAgent
```

Observacao: no `sc.exe` precisa existir espaco depois do `=`.

## Checklist de validacao

1. Validar endpoint de fila:
   - `GET {BaseUrl}/api/print-jobs/next` retorna `204` sem job ou um payload valido.
2. Validar endpoint WebSocket:
   - conectar em `ws://{host}/ws/print-jobs` com header `X-API-KEY`.
3. Validar download de arquivo:
   - testar manualmente `fileUrl` retornada pelo backend.
4. Validar Sumatra:
   - executar manualmente um comando de teste com a impressora real.
5. Validar nome da impressora:
   - conferir nome exato em "Impressoras e scanners" do Windows.
6. Validar permissao do servico:
   - LocalSystem ou usuario especifico com acesso a impressora e pasta.
7. Validar pastas:
   - `TempFolder` e `LogFolder` existem e possuem permissao de escrita.
8. Validar API key:
   - confirmar `X-API-KEY` no backend (o agente nao loga esse valor).

## Observacoes operacionais

- Se `SumatraPath` nao existir, o agente loga erro e aguarda novo evento do backend.
- Se impressora nao existir, o job e marcado como `ERRO` com mensagem `"Impressora nao encontrada."`.
- O agente nao expoe endpoints locais.
