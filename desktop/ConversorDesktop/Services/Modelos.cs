using System.Text.Json.Serialization;

namespace ConversorDesktop.Services;

// Contratos da API Central (nomes em snake_case como a API devolve).

public sealed record TokenResposta(
    [property: JsonPropertyName("access_token")] string AccessToken,
    [property: JsonPropertyName("expires_in")] int ExpiresIn,
    [property: JsonPropertyName("refresh_token")] string RefreshToken,
    [property: JsonPropertyName("refresh_expires_in")] int RefreshExpiresIn);

public sealed record Usuario(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Nome,
    [property: JsonPropertyName("username")] string? Login,
    [property: JsonPropertyName("email")] string Email);

public sealed record Empresa(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Nome,
    [property: JsonPropertyName("trade_name")] string? NomeFantasia,
    [property: JsonPropertyName("role")] string Perfil)
{
    public string Exibicao => string.IsNullOrWhiteSpace(NomeFantasia) ? Nome : NomeFantasia!;
}

public sealed record SolicitacaoAcesso(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("motivo")] string? Motivo,
    [property: JsonPropertyName("criado_em")] DateTimeOffset? CriadoEm,
    [property: JsonPropertyName("observacao")] string? Observacao);

public sealed record PermissaoConversor(
    [property: JsonPropertyName("permitido")] bool Permitido,
    [property: JsonPropertyName("nivel")] string? Nivel,
    [property: JsonPropertyName("fonte")] string Fonte,
    [property: JsonPropertyName("acoes")] Dictionary<string, bool> Acoes,
    [property: JsonPropertyName("solicitacao")] SolicitacaoAcesso? Solicitacao)
{
    public bool Pode(string acao) => Permitido && Acoes.TryGetValue(acao, out var ok) && ok;

    public string NivelExibicao => Nivel switch
    {
        "admin" => "Administrador",
        "gestor" => "Gestor",
        "operador" => "Operador",
        _ => "Sem acesso"
    };
}

public sealed record PedidoAcesso([property: JsonPropertyName("motivo")] string? Motivo);

public sealed record LoginPedido(
    [property: JsonPropertyName("login")] string Login,
    [property: JsonPropertyName("password")] string Senha);

public sealed record RefreshPedido([property: JsonPropertyName("refresh_token")] string RefreshToken);

public sealed record Mensagem([property: JsonPropertyName("message")] string Texto);
