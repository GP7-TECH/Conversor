// Serviço do Conversor GP7: recebe as planilhas do app desktop (POST /ingest), converte e entrega à API Central.
//
//   GET  /health           saúde do serviço (sem login)
//   GET  /verificar        confere o acesso sem gravar nada
//   POST /ingest           {nome_arquivo, pasta_destino, conteudo_base64} -> converte e grava em t_<pasta>
//   GET  /tabelas          tabelas geradas e os arquivos de cada uma (aba "Tabelas geradas" do app)
//   GET  /modelo-pastas    zip com as pastas, LEIA-ME e modelos que o app monitora
//
// Sem banco e sem chave: o acesso é o login do app na API Central (Bearer + X-Empresa-Id) e a gravação é
// feita pela própria API Central (rotas /empresas/{id}/conversor/gravacoes...), com esse mesmo login.
using System.Text.Json;
using System.Text.RegularExpressions;
using ConversorServidor;
using ConversorServidor.Motor;

if (args.Contains("--saude"))
{
    // Healthcheck do docker compose (a imagem não tem curl).
    using var cliente = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    try
    {
        var porta = Environment.GetEnvironmentVariable("PORTA") ?? "8000";
        return (await cliente.GetAsync($"http://127.0.0.1:{porta}/health")).IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception)
    {
        return 1;
    }
}

const long MaxArquivo = 50L * 1024 * 1024;
const int MaxBase64 = 70_000_000;
var caminhosInternos = new Regex(@"\s*\(/tmp/[^)]*\)|/tmp/\S+", RegexOptions.Compiled);

var builder = WebApplication.CreateBuilder(args);
var config = Configuracao.DoAmbiente();
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = 90L * 1024 * 1024;   // JSON Base64: 50 MB de arquivo viram ~67 MB
    if (Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is null)
        k.ListenAnyIP(int.Parse(Environment.GetEnvironmentVariable("PORTA") ?? "8000"));
});
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = null);
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<Gravador>();
builder.Services.AddSingleton<Autorizacao>();
builder.Services.AddHttpClient(Gravador.ClienteConsulta, c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient(Gravador.ClienteGravacao, c => c.Timeout = TimeSpan.FromMinutes(10));
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.Warning);
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
});

var app = builder.Build();
var log = app.Logger;
var gravador = app.Services.GetRequiredService<Gravador>();
var autorizacao = app.Services.GetRequiredService<Autorizacao>();
var gravando = new SemaphoreSlim(1, 1);
log.LogInformation("Conversor pronto. Gravação pela API Central em {Api}.", config.ApiCentralUrl);

// 503 = API Central fora do ar: vai com Retry-After para o app esperar e reenviar (nada foi gravado pela metade).
static IResult Erro(int status, string detalhe) => new RespostaErro(status, detalhe);

string? SemCaminhos(string? mensagem)
{
    if (string.IsNullOrWhiteSpace(mensagem))
        return null;
    var texto = string.Join(' ', caminhosInternos.Replace(mensagem, "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    return texto.Length == 0 ? null : texto.Length > 300 ? texto[..300] : texto;
}

app.MapGet("/", () => Results.Json(new
{
    servico = "Conversor GP7",
    gravacao = "POST /ingest com o login do app Conversor (API Central)",
}));

app.MapGet("/health", () => Results.Json(new { ok = true }));

app.MapGet("/verificar", async (HttpRequest req, CancellationToken ct) =>
{
    var acesso = await autorizacao.VerificarAsync(req, ct);
    return acesso.Ok ? Results.Json(new { ok = true }) : Erro(acesso.Status, acesso.Mensagem!);
});

app.MapPost("/ingest", async (HttpRequest req, CancellationToken ct) =>
{
    var acesso = await autorizacao.VerificarAsync(req, ct);
    if (!acesso.Ok)
        return Erro(acesso.Status, acesso.Mensagem!);

    PedidoIngest? pedido;
    try
    {
        pedido = await JsonSerializer.DeserializeAsync<PedidoIngest>(req.Body, cancellationToken: ct);
    }
    catch (JsonException)
    {
        return Erro(422, "O corpo do envio não é um JSON válido.");
    }
    var nome = pedido?.NomeArquivo?.Trim() ?? "";
    if (nome.Length is 0 or > 255 || Path.GetFileName(nome) != nome || nome.Contains('/') || nome.Contains('\\')
        || !Leitores.Extensoes.Contains(Path.GetExtension(nome).ToLowerInvariant()))
        return Erro(422, "Nome ou formato de arquivo inválido.");

    var pasta = Texto.TrocarNaoPalavra((pedido!.PastaDestino ?? "").Trim(), "_", ".-").Trim('.', '_');
    if (pasta.Length == 0 || (pedido.PastaDestino ?? "").Length > 100)
        return Erro(422, "Informe uma pasta/tabela de destino válida.");

    var base64 = pedido.ConteudoBase64 ?? "";
    if (base64.Length > MaxBase64 || base64.Length > (MaxArquivo + 2) / 3 * 4)
        return Erro(413, "O arquivo excede o limite de 50 MB.");
    byte[] conteudo;
    try
    {
        conteudo = Convert.FromBase64String(base64);
    }
    catch (FormatException)
    {
        return Erro(422, "O conteúdo enviado não é Base64 válido.");
    }
    if (conteudo.Length == 0 || conteudo.Length > MaxArquivo)
        return Erro(413, "O arquivo está vazio ou excede o limite de 50 MB.");

    // Um arquivo por vez neste serviço (converter usa memória); quem chega espera a vez.
    if (!await gravando.WaitAsync(TimeSpan.FromMinutes(5), ct))
        return Erro(409, "Já existe uma gravação em andamento.");
    try
    {
        log.LogInformation("Recebido {Arquivo} para {Pasta} ({Bytes} bytes, empresa {Empresa})", nome, pasta, conteudo.Length,
            acesso.Empresa);
        var r = await gravador.GravarAsync(acesso, nome, pasta, conteudo, ct);
        if (!r.Ok)
        {
            var motivo = SemCaminhos(r.Erro);
            return Erro(422, motivo is null
                ? "O arquivo não foi gravado. Consulte os logs do serviço Conversor."
                : $"O arquivo não foi gravado: {motivo}");
        }
        return Results.Json(new { ok = true, nome_arquivo = nome, tabela_destino = r.Tabela, linhas_processadas = r.Linhas });
    }
    catch (ErroApiCentral e)
    {
        return Erro(e.Status, e.Message);
    }
    catch (Exception e) when (e is not OperationCanceledException)
    {
        log.LogError(e, "Falha ao receber ou gravar {Arquivo}.", nome);
        return Erro(500, "Falha ao gravar o arquivo. Consulte os logs do serviço Conversor.");
    }
    finally
    {
        gravando.Release();
    }
});

app.MapGet("/tabelas", async (HttpRequest req, CancellationToken ct) =>
{
    var acesso = await autorizacao.VerificarAsync(req, ct);
    if (!acesso.Ok)
        return Erro(acesso.Status, acesso.Mensagem!);
    try
    {
        return Results.Bytes(await gravador.TabelasGeradasAsync(acesso, ct), "application/json");
    }
    catch (ErroApiCentral e)
    {
        return Erro(e.Status, e.Message);
    }
});

app.MapGet("/modelo-pastas", async (HttpRequest req, CancellationToken ct) =>
{
    var acesso = await autorizacao.VerificarAsync(req, ct);
    if (!acesso.Ok)
        return Erro(acesso.Status, acesso.Mensagem!);
    try
    {
        var colunas = await gravador.ColunasAsync(acesso, ModeloPastas.Tabelas, ct);
        return Results.File(ModeloPastas.GerarZip(colunas), "application/zip", "modelo-pastas-gp7.zip");
    }
    catch (ErroApiCentral e)
    {
        return Erro(e.Status, e.Message);
    }
});

await app.RunAsync();
return 0;

/// <summary>{"detail": ...} com o status; em 503 também o cabeçalho Retry-After.</summary>
internal sealed class RespostaErro(int status, string detalhe) : IResult
{
    public Task ExecuteAsync(HttpContext contexto)
    {
        if (status == StatusCodes.Status503ServiceUnavailable)
            contexto.Response.Headers.RetryAfter = Retentativa.RetryAfterSegundos.ToString();
        return Results.Json(new { detail = detalhe }, statusCode: status).ExecuteAsync(contexto);
    }
}

internal sealed record PedidoIngest(
    [property: System.Text.Json.Serialization.JsonPropertyName("nome_arquivo")] string? NomeArquivo,
    [property: System.Text.Json.Serialization.JsonPropertyName("pasta_destino")] string? PastaDestino,
    [property: System.Text.Json.Serialization.JsonPropertyName("conteudo_base64")] string? ConteudoBase64);
