using System.Text.Json;
using System.Text.Json.Serialization;

namespace ConversorDesktop.Services;

public sealed class Contadores
{
    [JsonPropertyName("processados")] public int Processados { get; set; }
    [JsonPropertyName("conversoes")] public int Conversoes { get; set; }
    [JsonPropertyName("enviados")] public int Enviados { get; set; }
    [JsonPropertyName("erros")] public int Erros { get; set; }
}

/// <summary>
/// Números do painel Início, deste computador: os de hoje e os acumulados desde a instalação.
/// Ficam nas preferências do app (sobrevivem a reinícios). O histórico oficial é o da API Central.
/// </summary>
public sealed class Estatisticas
{
    public static Estatisticas Atual { get; } = Carregar();

    private const string Preference = "conversor.estatisticas";
    private readonly object _lock = new();

    [JsonPropertyName("dia")] public string Dia { get; set; } = Hoje();
    [JsonPropertyName("hoje")] public Contadores DoDia { get; set; } = new();
    [JsonPropertyName("total")] public Contadores Total { get; set; } = new();
    [JsonPropertyName("ultima_execucao")] public DateTime? UltimaExecucao { get; set; }
    [JsonPropertyName("ultimo_resultado")] public string? UltimoResultado { get; set; }
    [JsonPropertyName("ultimo_ok")] public bool UltimoOk { get; set; }

    /// <summary>Algum número mudou (chamado na thread de quem registrou).</summary>
    public event Action? Mudou;

    /// <summary>Arquivo convertido e confirmado como gravado pela API.</summary>
    public void RegistrarGravado(string arquivo, string tabela, string linhas) =>
        Registrar(c => { c.Processados++; c.Conversoes++; c.Enviados++; }, $"{arquivo}: {linhas} linhas em {tabela}", true);

    /// <summary>Arquivo que passou pelo processamento e falhou (API recusou, sem conexão, erro de leitura).</summary>
    public void RegistrarErro(string arquivo, string motivo) =>
        Registrar(c => { c.Processados++; c.Erros++; }, $"{arquivo}: {motivo}", false);

    private void Registrar(Action<Contadores> somar, string resultado, bool ok)
    {
        lock (_lock)
        {
            if (Dia != Hoje())
            {
                Dia = Hoje();
                DoDia = new Contadores();
            }
            somar(DoDia);
            somar(Total);
            UltimaExecucao = DateTime.Now;
            UltimoResultado = resultado.Length > 300 ? resultado[..300] : resultado;
            UltimoOk = ok;
            try
            {
                Preferences.Default.Set(Preference, JsonSerializer.Serialize(this));
            }
            catch (Exception)
            {
                // Sem gravar as preferências os números continuam em memória até fechar o app.
            }
        }
        Mudou?.Invoke();
    }

    /// <summary>Os contadores de hoje (zerados se o dia virou desde o último registro).</summary>
    [JsonIgnore]
    public Contadores Hojes =>Dia == Hoje() ? DoDia : new Contadores();

    private static string Hoje() => DateTime.Now.ToString("yyyy-MM-dd");

    private static Estatisticas Carregar()
    {
        try
        {
            var json = Preferences.Default.Get(Preference, "");
            if (!string.IsNullOrEmpty(json) && JsonSerializer.Deserialize<Estatisticas>(json) is { } salvo)
                return salvo;
        }
        catch (Exception)
        {
        }
        return new Estatisticas();
    }
}
