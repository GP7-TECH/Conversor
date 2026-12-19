using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ConversorServidor.Motor;

namespace ConversorServidor;

public sealed record ResultadoGravacao(bool Ok, string Tabela, int Linhas, string? Erro);

/// <summary>A API Central recusou ou não respondeu: o status já é o que o app deve receber.</summary>
public sealed class ErroApiCentral(int status, string mensagem) : Exception(mensagem)
{
    public int Status { get; } = status;
}

/// <summary>
/// O serviço não tem banco: converte o arquivo aqui e entrega as linhas prontas à API Central, que grava
/// (rotas /empresas/{id}/conversor/gravacao/contexto, /gravacoes, /gravacoes/falha, /tabelas-geradas e
/// /colunas). Toda chamada vai com o login de quem enviou (Bearer + X-Empresa-Id).
/// </summary>
public sealed class Gravador(Configuracao config, IHttpClientFactory http, ILogger<Gravador> log)
{
    public const string ClienteConsulta = "api-central";
    public const string ClienteGravacao = "api-central-gravacao";

    private sealed record Contexto(string Tabela, Dictionary<string, DecisaoTipo> Fixos, Dictionary<string, DecisaoTipo> Padrao);

    /// <summary>
    /// Converte e grava. Problema do ARQUIVO (ilegível, vazio, valor que o banco recusa) volta com Ok = false e
    /// fica registrado na lista de tabelas; API Central fora do ar ou login recusado sobe como <see cref="ErroApiCentral"/>.
    /// </summary>
    public async Task<ResultadoGravacao> GravarAsync(Acesso acesso, string nomeArquivo, string pasta, byte[] conteudo,
        CancellationToken ct)
    {
        var contexto = await ContextoAsync(acesso, pasta, ct);
        var relogio = Stopwatch.StartNew();
        ResultadoPipeline r;
        try
        {
            r = Pipeline.ProcessarArquivo(nomeArquivo, conteudo, contexto.Padrao, contexto.Fixos);
            if (r.Linhas == 0)
                throw new FormatException("Arquivo ficou vazio após a limpeza de dados.");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError("ERRO em {Arquivo}: {Erro}", nomeArquivo, e.Message);
            await RegistrarFalhaAsync(acesso, nomeArquivo, pasta, e.Message, ct);
            return new ResultadoGravacao(false, contexto.Tabela, 0, e.Message);
        }

        foreach (var (coluna, decisao) in r.Colunas)
            if (!contexto.Fixos.ContainsKey(coluna) && contexto.Padrao.TryGetValue(coluna, out var antes) && antes.Tipo != decisao.Tipo)
                log.LogInformation("Coluna '{Coluna}' padronizada como {Tipo} para manter o mesmo tipo em todas as tabelas.", coluna, decisao.Tipo);
        if (r.Estrutura.ExportacaoCortada)
            log.LogWarning("{Arquivo}: o próprio arquivo avisa que a exportação passou do limite da origem e veio INCOMPLETA.", nomeArquivo);

        var corpo = CorpoGravacao(nomeArquivo, pasta, r, relogio.Elapsed.TotalSeconds);
        HttpRequestMessage PedidoGravacao()
        {
            var pedido = Pedido(HttpMethod.Post, acesso, "/gravacoes");
            pedido.Content = new ByteArrayContent(corpo);
            pedido.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            pedido.Content.Headers.ContentEncoding.Add("gzip");
            return pedido;
        }
        try
        {
            using var doc = await EnviarAsync(PedidoGravacao, ClienteGravacao, ct);
            var raiz = doc.RootElement;
            var linhas = raiz.GetProperty("linhas_processadas").GetInt32();
            log.LogInformation("SUCESSO: {Arquivo} | {Linhas} linhas | {Veredito} | {Segundos:F2}s", nomeArquivo, linhas,
                r.Veredito, relogio.Elapsed.TotalSeconds);
            return new ResultadoGravacao(true, raiz.GetProperty("tabela_destino").GetString() ?? contexto.Tabela, linhas, null);
        }
        catch (ArquivoRecusadoPelaApi e)
        {
            // A API já registrou o ERRO em tb_controle_arquivos.
            log.LogError("ERRO em {Arquivo}: {Erro}", nomeArquivo, e.Message);
            return new ResultadoGravacao(false, contexto.Tabela, 0, e.Message);
        }
    }

    public async Task<byte[]> TabelasGeradasAsync(Acesso acesso, CancellationToken ct)
    {
        using var doc = await EnviarAsync(() => Pedido(HttpMethod.Get, acesso, "/tabelas-geradas"), ClienteConsulta, ct);
        return JsonSerializer.SerializeToUtf8Bytes(doc.RootElement);
    }

    public async Task<Dictionary<string, List<(string Coluna, string Tipo)>>> ColunasAsync(Acesso acesso,
        IEnumerable<string> tabelas, CancellationToken ct)
    {
        var consulta = string.Join("&", tabelas.Select(t => "tabela=" + Uri.EscapeDataString(t)));
        using var doc = await EnviarAsync(() => Pedido(HttpMethod.Get, acesso, "/colunas?" + consulta), ClienteConsulta, ct);
        var saida = new Dictionary<string, List<(string, string)>>();
        foreach (var tabela in doc.RootElement.GetProperty("colunas").EnumerateObject())
            saida[tabela.Name] = tabela.Value.EnumerateArray()
                .Select(c => (c.GetProperty("coluna").GetString()!, c.GetProperty("tipo").GetString() ?? "text"))
                .ToList();
        return saida;
    }

    // ================================================================== chamadas

    private async Task<Contexto> ContextoAsync(Acesso acesso, string pasta, CancellationToken ct)
    {
        using var doc = await EnviarAsync(() => Pedido(HttpMethod.Get, acesso, "/gravacao/contexto?pasta=" + Uri.EscapeDataString(pasta)),
            ClienteConsulta, ct);
        var raiz = doc.RootElement;
        return new Contexto(raiz.GetProperty("tabela").GetString()!,
            Decisoes(raiz.GetProperty("fixos"), "tipo fixo da tabela"),
            Decisoes(raiz.GetProperty("padrao"), "padrão global consolidado"));
    }

    private async Task RegistrarFalhaAsync(Acesso acesso, string nomeArquivo, string pasta, string erro, CancellationToken ct)
    {
        try
        {
            var corpo = new Dictionary<string, string>
            {
                ["nome_arquivo"] = nomeArquivo, ["pasta"] = pasta, ["erro"] = erro.Length > 4000 ? erro[..4000] : erro,
            };
            HttpRequestMessage PedidoFalha()
            {
                var pedido = Pedido(HttpMethod.Post, acesso, "/gravacoes/falha");
                pedido.Content = JsonContent(corpo);
                return pedido;
            }
            using var _ = await EnviarAsync(PedidoFalha, ClienteConsulta, ct);
        }
        catch (Exception e) when (e is ErroApiCentral or ArquivoRecusadoPelaApi)
        {
            log.LogWarning("Não deu para registrar o erro de {Arquivo} na API Central: {Erro}", nomeArquivo, e.Message);
        }
    }

    private HttpRequestMessage Pedido(HttpMethod metodo, Acesso acesso, string rota)
    {
        var pedido = new HttpRequestMessage(metodo, $"{config.ApiCentralUrl}/empresas/{acesso.Empresa}/conversor{rota}");
        pedido.Headers.Authorization = new AuthenticationHeaderValue("Bearer", acesso.Token);
        return pedido;
    }

    private static ByteArrayContent JsonContent(object corpo)
    {
        var conteudo = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(corpo));
        conteudo.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return conteudo;
    }

    private sealed class ArquivoRecusadoPelaApi(string mensagem) : Exception(mensagem);

    /// <summary>
    /// Chama a API Central (com novas tentativas curtas em falha passageira, ver <see cref="Retentativa"/>).
    /// API fora do ar vira <see cref="ErroApiCentral"/> 503: o app recebe Retry-After e reenvia o arquivo.
    /// </summary>
    private async Task<JsonDocument> EnviarAsync(Func<HttpRequestMessage> montar, string cliente, CancellationToken ct)
    {
        HttpResponseMessage resposta;
        string? rota = null;
        HttpRequestMessage Montar()
        {
            var pedido = montar();
            rota = pedido.RequestUri?.AbsolutePath;
            return pedido;
        }
        try
        {
            resposta = await Retentativa.EnviarAsync(http.CreateClient(cliente), Montar, log, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("API Central indisponível ({Rota}): {Erro}", rota, e.Message);
            throw new ErroApiCentral(503, "API Central indisponível no momento. O app vai reenviar o arquivo sozinho.");
        }
        using (resposta)
        {
            var corpo = await resposta.Content.ReadAsStringAsync(ct);
            if (resposta.IsSuccessStatusCode)
            {
                try
                {
                    return JsonDocument.Parse(corpo);
                }
                catch (JsonException)
                {
                    throw new ErroApiCentral(503, "A API Central devolveu uma resposta inesperada.");
                }
            }
            var detalhe = Detalhe(corpo);
            var status = (int)resposta.StatusCode;
            if (resposta.StatusCode == HttpStatusCode.UnprocessableEntity)
                throw new ArquivoRecusadoPelaApi(detalhe ?? "A API Central recusou o arquivo.");
            log.LogWarning("API Central respondeu {Status} em {Rota}: {Detalhe}", status, rota, detalhe);
            throw resposta.StatusCode switch
            {
                HttpStatusCode.Unauthorized => new ErroApiCentral(401, detalhe ?? "Sessão expirada. Entre novamente."),
                HttpStatusCode.Forbidden => new ErroApiCentral(403, detalhe ?? "Seu acesso ao Conversor não está liberado."),
                HttpStatusCode.NotFound => new ErroApiCentral(403, "A API Central não tem a gravação do Conversor ou você não tem acesso a esta empresa."),
                HttpStatusCode.RequestEntityTooLarge => new ErroApiCentral(413, detalhe ?? "O arquivo é grande demais."),
                _ => new ErroApiCentral(503, detalhe ?? "A API Central está com problemas. Tente novamente em instantes."),
            };
        }
    }

    private static string? Detalhe(string corpo)
    {
        try
        {
            using var doc = JsonDocument.Parse(corpo);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("detail", out var d))
                return d.ValueKind == JsonValueKind.String ? d.GetString() : d.ToString();
        }
        catch (JsonException)
        {
        }
        return null;
    }

    private static Dictionary<string, DecisaoTipo> Decisoes(JsonElement objeto, string motivo)
    {
        static int? Inteiro(JsonElement o, string nome) =>
            o.TryGetProperty(nome, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

        var saida = new Dictionary<string, DecisaoTipo>(StringComparer.Ordinal);
        foreach (var p in objeto.EnumerateObject())
        {
            var o = p.Value;
            if (!Enum.TryParse<TipoAlvo>(o.GetProperty("tipo").GetString(), out var tipo))
                continue;
            saida[p.Name] = new DecisaoTipo
            {
                Tipo = tipo,
                Escala = Inteiro(o, "escala"),
                Precisao = Inteiro(o, "precisao"),
                VarcharLen = Inteiro(o, "varchar_len"),
                Identificador = o.TryGetProperty("identificador", out var id) && id.ValueKind == JsonValueKind.True,
                TipoIdentificador = o.TryGetProperty("tipo_identificador", out var ti) && ti.ValueKind == JsonValueKind.String
                    ? ti.GetString() : null,
                Confianca = 1,
                Motivo = motivo,
            };
        }
        return saida;
    }

    // ================================================================== corpo da gravação

    /// <summary>
    /// JSON compactado (gzip) com as colunas, as linhas em formato COPY texto (o Postgres converte cada valor
    /// pelo tipo da coluna: NUMERIC entra exato, sem passar por double) e as anomalias.
    /// </summary>
    internal static byte[] CorpoGravacao(string nomeArquivo, string pasta, ResultadoPipeline r, double segundos)
    {
        using var memoria = new MemoryStream();
        using (var gz = new GZipStream(memoria, CompressionLevel.Fastest, leaveOpen: true))
        using (var w = new Utf8JsonWriter(gz))
        {
            w.WriteStartObject();
            w.WriteString("nome_arquivo", nomeArquivo);
            w.WriteString("pasta", pasta);
            w.WriteStartArray("colunas");
            foreach (var (nome, d) in r.Colunas)
            {
                w.WriteStartObject();
                w.WriteString("nome", nome);
                w.WriteString("tipo", d.Tipo.ToString());
                EscreverInteiro(w, "escala", d.Escala);
                EscreverInteiro(w, "precisao", d.Precisao);
                EscreverInteiro(w, "varchar_len", d.VarcharLen);
                w.WriteBoolean("identificador", d.Identificador);
                if (d.TipoIdentificador is null)
                    w.WriteNull("tipo_identificador");
                else
                    w.WriteString("tipo_identificador", d.TipoIdentificador);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteNumber("linhas", r.Linhas);

            // Uma linha por vez: o texto inteiro de um arquivo grande não precisa existir na memória.
            w.WritePropertyName("dados");
            var linha = new StringBuilder();
            for (var i = 0; i < r.Linhas; i++)
            {
                linha.Clear();
                for (var c = 0; c < r.Valores.Count; c++)
                {
                    if (c > 0)
                        linha.Append('\t');
                    linha.Append(ValorCopia(r.Valores[c][i]));
                }
                linha.Append('\n');
                w.WriteStringValueSegment(linha.ToString(), isFinalSegment: i == r.Linhas - 1);
            }
            if (r.Linhas == 0)
                w.WriteStringValue("");

            w.WriteStartArray("anomalias");
            foreach (var a in r.Anomalias)
            {
                w.WriteStartObject();
                w.WriteNumber("linha", a.Linha + 2);   // +1 cabeçalho, +1 base 1
                w.WriteString("coluna", a.Coluna);
                w.WriteString("valor", a.Valor.Length > 2000 ? a.Valor[..2000] : a.Valor);
                w.WriteString("motivo", a.Motivo);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteNumber("linhas_ignoradas", r.Estrutura.LinhasLixo + r.Estrutura.LinhasVazias);
            w.WriteNumber("colunas_removidas", r.Estrutura.ColunasVazias.Count);
            w.WriteNumber("tempo_segundos", Math.Round(segundos, 2));
            w.WriteEndObject();
        }
        return memoria.ToArray();
    }

    private static void EscreverInteiro(Utf8JsonWriter w, string nome, int? valor)
    {
        if (valor is { } v)
            w.WriteNumber(nome, v);
        else
            w.WriteNull(nome);
    }

    internal static string ValorCopia(object? v) => v switch
    {
        null => "\\N",
        bool b => b ? "t" : "f",
        long l => l.ToString(CultureInfo.InvariantCulture),
        ValorData { SoData: true } d => d.Valor.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ValorData d => d.Valor.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
        string s => EscaparCopia(s),
        _ => EscaparCopia(Convert.ToString(v, CultureInfo.InvariantCulture) ?? ""),
    };

    internal static string EscaparCopia(string s)
    {
        if (s.AsSpan().IndexOfAny("\\\t\n\r\0") < 0)
            return s;
        var sb = new StringBuilder(s.Length + 8);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\t': sb.Append("\\t"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\0': break;   // o Postgres não aceita NUL em texto
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }
}
