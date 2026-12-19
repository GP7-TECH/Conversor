using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ConversorServidor;

/// <summary>Resultado da conferência. Liberado: o token e a empresa seguem para as chamadas à API Central.</summary>
public sealed record Acesso(bool Ok, int Status, string? Mensagem, int Empresa = 0, string Token = "")
{
    public static Acesso Liberado(int empresa, string token) => new(true, 200, null, empresa, token);
    public static Acesso Negado(int status, string mensagem) => new(false, status, mensagem);
}

/// <summary>
/// Quem pode gravar: o próprio login do app na API Central. O app manda o token de acesso que já tem
/// (Authorization: Bearer) e a empresa escolhida (X-Empresa-Id); o serviço confere na API Central se o
/// Conversor está liberado para esse usuário naquela empresa (GET /empresas/{id}/conversor/permissao).
/// Nada a cadastrar: sem chave, sem painel. A resposta positiva fica 1 minuto em cache. As gravações seguem
/// para a API Central com o mesmo token, que confere a permissão de novo.
/// </summary>
public sealed class Autorizacao(Configuracao config, IHttpClientFactory http, ILogger<Autorizacao> log)
{
    public const string CabecalhoEmpresa = "X-Empresa-Id";
    private static readonly TimeSpan Validade = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<string, DateTime> _liberados = new();

    public static string? Bearer(HttpRequest req)
    {
        var valor = req.Headers.Authorization.ToString();
        var espaco = valor.IndexOf(' ');
        return espaco > 0 && valor[..espaco].Equals("bearer", StringComparison.OrdinalIgnoreCase)
            ? valor[(espaco + 1)..].Trim()
            : null;
    }

    public async Task<Acesso> VerificarAsync(HttpRequest req, CancellationToken ct)
    {
        var token = Bearer(req);
        if (string.IsNullOrEmpty(token))
            return Acesso.Negado(401, "Entre no app Conversor com o seu usuário do GP7.");
        if (token.StartsWith("gp7c_", StringComparison.Ordinal))
            return Acesso.Negado(401, "As chaves de acesso não são mais usadas: atualize o app Conversor (o envio usa o seu login).");
        if (!int.TryParse(req.Headers[CabecalhoEmpresa].ToString(), out var empresa) || empresa <= 0)
            return Acesso.Negado(400, $"Informe a empresa no cabeçalho {CabecalhoEmpresa}. Atualize o app Conversor.");

        var chave = $"{empresa}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))}";
        if (_liberados.TryGetValue(chave, out var expira) && expira > DateTime.UtcNow)
            return Acesso.Liberado(empresa, token);

        HttpResponseMessage resposta;
        try
        {
            HttpRequestMessage Pedido()
            {
                var pedido = new HttpRequestMessage(HttpMethod.Get, $"{config.ApiCentralUrl}/empresas/{empresa}/conversor/permissao");
                pedido.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return pedido;
            }
            resposta = await Retentativa.EnviarAsync(http.CreateClient(Gravador.ClienteConsulta), Pedido, log, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("API Central indisponível ao conferir o acesso: {Erro}", e.Message);
            return Acesso.Negado(503, "Não foi possível conferir o seu acesso na API Central agora. Tente novamente.");
        }

        using (resposta)
        {
            switch (resposta.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    return Acesso.Negado(401, "Sessão expirada. Entre novamente.");
                case HttpStatusCode.Forbidden or HttpStatusCode.NotFound:
                    return Acesso.Negado(403, "Você não tem acesso a esta empresa.");
                case >= HttpStatusCode.InternalServerError:
                    return Acesso.Negado(503, "A API Central está com problemas. Tente novamente em instantes.");
            }
            if (!resposta.IsSuccessStatusCode)
                return Acesso.Negado(403, $"A API Central recusou o acesso ({(int)resposta.StatusCode}).");

            try
            {
                using var doc = JsonDocument.Parse(await resposta.Content.ReadAsStringAsync(ct));
                var raiz = doc.RootElement;
                var permitido = raiz.TryGetProperty("permitido", out var p) && p.ValueKind == JsonValueKind.True;
                var usar = raiz.TryGetProperty("acoes", out var acoes) && acoes.TryGetProperty("usar", out var u)
                           && u.ValueKind == JsonValueKind.True;
                if (!permitido || !usar)
                    return Acesso.Negado(403, "Seu acesso ao Conversor não está liberado. Peça a liberação no app.");
            }
            catch (JsonException)
            {
                return Acesso.Negado(503, "A API Central devolveu uma resposta inesperada.");
            }
        }

        _liberados[chave] = DateTime.UtcNow + Validade;
        if (_liberados.Count > 1000)
            foreach (var (k, v) in _liberados)
                if (v < DateTime.UtcNow)
                    _liberados.TryRemove(k, out _);
        return Acesso.Liberado(empresa, token);
    }
}
