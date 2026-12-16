using System.Net;
using System.Net.Http.Headers;

namespace ConversorDesktop.Services;

/// <summary>
/// Comunicação com o serviço de gravação do Conversor (POST /ingest, /tabelas, /modelo-pastas).
/// Não há URL nem chave a cadastrar: o endereço é fixo e o acesso é o próprio login do app — o token da
/// API Central (Bearer) e a empresa escolhida (X-Empresa-Id), que o serviço confere na API Central.
/// </summary>
public static class ServicoConversor
{
    public const string UrlPadrao = "https://conversor.gp7distribuidora.io";
    private const string UrlPreference = "conversor.servico_url";
    public const string CabecalhoEmpresa = "X-Empresa-Id";

    // Um cliente por timeout: o envio de planilha grande demora; as consultas, não.
    private static readonly HttpClient Envio = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly HttpClient Consulta = new() { Timeout = TimeSpan.FromMinutes(2) };

    /// <summary>Endereço do serviço. Fica fixo no padrão; só muda em "Configuração avançada" (teste local).</summary>
    public static string BaseUrl
    {
        get => Preferences.Default.Get(UrlPreference, UrlPadrao);
        set
        {
            var url = (value ?? "").Trim().TrimEnd('/');
            if (url.EndsWith("/ingest", StringComparison.OrdinalIgnoreCase))
                url = url[..^"/ingest".Length];
            if (string.IsNullOrEmpty(url) || url.Equals(UrlPadrao, StringComparison.OrdinalIgnoreCase))
                Preferences.Default.Remove(UrlPreference);
            else
                Preferences.Default.Set(UrlPreference, url);
        }
    }

    public static async Task<bool> SaudavelAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var resposta = await Consulta.GetAsync($"{BaseUrl}/health", cts.Token);
            return resposta.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    public static Task<HttpResponseMessage> EnviarArquivoAsync(Func<HttpContent> corpo, CancellationToken ct) =>
        SendAsync(Envio, HttpMethod.Post, "/ingest", corpo, ct);

    public static Task<HttpResponseMessage> GetAsync(string rota, CancellationToken ct = default) =>
        SendAsync(Consulta, HttpMethod.Get, rota, null, ct);

    /// <summary>
    /// Envia com o login atual; se o serviço responder 401 (token de acesso venceu), renova o token uma vez
    /// e tenta de novo. Erros de rede chegam como HttpRequestException/TaskCanceledException.
    /// </summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod metodo, string rota,
                                                             Func<HttpContent>? corpo, CancellationToken ct)
    {
        var sessao = Sessao.Atual;
        using (var primeiro = Pedido(metodo, rota, corpo, sessao))
        {
            var resposta = await http.SendAsync(primeiro, ct);
            if (resposta.StatusCode != HttpStatusCode.Unauthorized || sessao.Api.RenovarTokenAsync is not { } renovar
                || !await renovar())
                return resposta;
            resposta.Dispose();
        }
        using var segundo = Pedido(metodo, rota, corpo, sessao);
        return await http.SendAsync(segundo, ct);
    }

    private static HttpRequestMessage Pedido(HttpMethod metodo, string rota, Func<HttpContent>? corpo, Sessao sessao)
    {
        var pedido = new HttpRequestMessage(metodo, $"{BaseUrl}{rota}");
        if (!string.IsNullOrEmpty(sessao.Api.AccessToken))
            pedido.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sessao.Api.AccessToken);
        if (sessao.Empresa is { } empresa)
            pedido.Headers.Add(CabecalhoEmpresa, empresa.Id.ToString());
        if (corpo is not null)
            pedido.Content = corpo();
        return pedido;
    }
}
