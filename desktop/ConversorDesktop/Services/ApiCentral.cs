using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace ConversorDesktop.Services;

/// <summary>Erro devolvido pela API Central (ou falta de conexão, com Status 0), com mensagem para o usuário.</summary>
public sealed class ApiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
    public bool SemConexao => Status == 0;
}

/// <summary>
/// Comunicação HTTP com a API Central GP7. Não conhece tela: quem guarda tokens e decide o que fazer
/// com um 401 é a <see cref="Sessao"/>, por meio de <see cref="RenovarTokenAsync"/>.
/// </summary>
public sealed class ApiCentral
{
    public const string UrlPadrao = "https://api.gp7distribuidora.io";
    private const string UrlPreference = "conversor.api_central_url";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>Endereço da API. Fica fixo no padrão; só muda em "Configuração avançada" (teste local).</summary>
    public string BaseUrl
    {
        get => Preferences.Default.Get(UrlPreference, UrlPadrao);
        set
        {
            var url = (value ?? "").Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(url) || url.Equals(UrlPadrao, StringComparison.OrdinalIgnoreCase))
                Preferences.Default.Remove(UrlPreference);
            else
                Preferences.Default.Set(UrlPreference, url);
        }
    }

    public static bool UrlValida(string? url, out string erro)
    {
        erro = "";
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            erro = "Informe um endereço completo, por exemplo https://api.gp7distribuidora.io.";
            return false;
        }
        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback)
        {
            erro = "Fora deste computador a API precisa ser HTTPS.";
            return false;
        }
        return true;
    }

    /// <summary>Token de acesso atual (vida curta). Definido pela sessão.</summary>
    public string? AccessToken { get; set; }

    /// <summary>Chamado uma vez quando a API responde 401; devolve true se conseguiu um token novo.</summary>
    public Func<Task<bool>>? RenovarTokenAsync { get; set; }

    public Task<T> GetAsync<T>(string rota, CancellationToken ct = default) =>
        EnviarAsync<T>(HttpMethod.Get, rota, null, autenticado: true, ct);

    public Task<T> PostAsync<T>(string rota, object? corpo, CancellationToken ct = default) =>
        EnviarAsync<T>(HttpMethod.Post, rota, corpo, autenticado: true, ct);

    public Task<T> PostAnonimoAsync<T>(string rota, object corpo, CancellationToken ct = default) =>
        EnviarAsync<T>(HttpMethod.Post, rota, corpo, autenticado: false, ct);

    public async Task<bool> SaudavelAsync(CancellationToken ct = default)
    {
        try
        {
            using var resposta = await _http.GetAsync($"{BaseUrl}/health", ct);
            return resposta.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    private async Task<T> EnviarAsync<T>(HttpMethod metodo, string rota, object? corpo, bool autenticado,
                                          CancellationToken ct)
    {
        using var resposta = await TentarAsync(metodo, rota, corpo, autenticado, ct);
        if (resposta.StatusCode == HttpStatusCode.Unauthorized && autenticado && RenovarTokenAsync is not null
            && await RenovarTokenAsync())
        {
            using var segunda = await TentarAsync(metodo, rota, corpo, autenticado, ct);
            return await LerAsync<T>(segunda, ct);
        }
        return await LerAsync<T>(resposta, ct);
    }

    private async Task<HttpResponseMessage> TentarAsync(HttpMethod metodo, string rota, object? corpo, bool autenticado,
                                                        CancellationToken ct)
    {
        using var pedido = new HttpRequestMessage(metodo, $"{BaseUrl}{rota}");
        if (autenticado && !string.IsNullOrEmpty(AccessToken))
            pedido.Headers.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken);
        if (corpo is not null)
            pedido.Content = JsonContent.Create(corpo, options: Json);
        try
        {
            return await _http.SendAsync(pedido, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiException(0, "A API Central não respondeu a tempo. Verifique a internet.");
        }
        catch (HttpRequestException)
        {
            throw new ApiException(0, "Não foi possível conectar à API Central. Verifique a internet.");
        }
    }

    private static async Task<T> LerAsync<T>(HttpResponseMessage resposta, CancellationToken ct)
    {
        var texto = await resposta.Content.ReadAsStringAsync(ct);
        if (!resposta.IsSuccessStatusCode)
            throw new ApiException((int)resposta.StatusCode, MensagemDeErro((int)resposta.StatusCode, texto));
        try
        {
            return JsonSerializer.Deserialize<T>(texto, Json)
                   ?? throw new ApiException((int)resposta.StatusCode, "A API Central devolveu uma resposta vazia.");
        }
        catch (JsonException)
        {
            throw new ApiException((int)resposta.StatusCode, "A API Central devolveu uma resposta inesperada.");
        }
    }

    /// <summary>O "detail" do FastAPI (texto ou lista de erros de validação), ou uma frase pelo status.</summary>
    public static string MensagemDeErro(int status, string corpo)
    {
        try
        {
            using var doc = JsonDocument.Parse(corpo);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("detail", out var detalhe))
            {
                // "Not Found"/"Method Not Allowed" são as respostas padrão do FastAPI para rota inexistente:
                // não dizem nada ao usuário; a frase pelo status (abaixo) explica melhor.
                if (detalhe.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(detalhe.GetString())
                    && detalhe.GetString() is not ("Not Found" or "Method Not Allowed"))
                    return detalhe.GetString()!;
                if (detalhe.ValueKind == JsonValueKind.Array && detalhe.GetArrayLength() > 0
                    && detalhe[0].TryGetProperty("msg", out var msg))
                    return $"Dados inválidos: {msg.GetString()}";
            }
        }
        catch (JsonException)
        {
        }
        return status switch
        {
            401 => "Sessão expirada. Entre novamente.",
            403 => "Acesso negado.",
            404 => "Esta API Central ainda não tem o Conversor (versão antiga da API). Confira o endereço em Configuração avançada.",
            429 => "Muitas tentativas. Aguarde alguns minutos.",
            >= 500 => "A API Central está com problemas. Tente novamente em instantes.",
            _ => $"A API Central respondeu {status}."
        };
    }
}
