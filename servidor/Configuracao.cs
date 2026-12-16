using System.Text;

namespace ConversorServidor;

/// <summary>
/// Configuração do serviço, por variável de ambiente (o .env entra pelo docker compose). O serviço não
/// conecta no banco: tudo passa pela API Central, com o login de quem enviou.
/// </summary>
public sealed class Configuracao
{
    public required string ApiCentralUrl { get; init; }

    public static Configuracao DoAmbiente()
    {
        CarregarDotEnv(Path.Combine(AppContext.BaseDirectory, ".env"));
        CarregarDotEnv(Path.Combine(Directory.GetCurrentDirectory(), ".env"));
        var api = (Environment.GetEnvironmentVariable("CONVERSOR_API_CENTRAL_URL") ?? "").Trim();
        return new Configuracao
        {
            ApiCentralUrl = (api.Length > 0 ? api : "https://api.gp7distribuidora.io").TrimEnd('/'),
        };
    }

    /// <summary>Lê um .env simples (CHAVE=valor) sem sobrescrever o que já está no ambiente. Só para rodar fora do Docker.</summary>
    private static void CarregarDotEnv(string caminho)
    {
        if (!File.Exists(caminho))
            return;
        foreach (var linha in File.ReadAllLines(caminho, Encoding.UTF8))
        {
            var l = linha.Trim();
            if (l.Length == 0 || l.StartsWith('#'))
                continue;
            var igual = l.IndexOf('=');
            if (igual <= 0)
                continue;
            var chave = l[..igual].Trim();
            var valor = l[(igual + 1)..].Trim().Trim('"', '\'');
            if (Environment.GetEnvironmentVariable(chave) is null)
                Environment.SetEnvironmentVariable(chave, valor);
        }
    }
}
