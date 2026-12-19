using System.Net;

namespace ConversorServidor;

/// <summary>
/// Falhas passageiras da API Central (reinício, deploy, proxy sem destino): o serviço tenta de novo por alguns
/// segundos antes de desistir. Se a API continuar fora, o app recebe 503 + Retry-After e reenvia sozinho.
///
/// Tentar de novo é seguro em todas as rotas: as consultas só leem e a gravação é idempotente na API (o mesmo
/// arquivo substitui as próprias linhas e o próprio registro em tb_controle_arquivos, numa transação).
/// Tempo esgotado não é repetido aqui (a gravação já espera até 10 minutos): vira 503 e o app reenvia.
/// </summary>
public static class Retentativa
{
    /// <summary>Esperas entre as tentativas: 3 tentativas no total, ~4 s no pior caso.</summary>
    private static readonly TimeSpan[] Esperas = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    /// <summary>Segundos sugeridos ao app no cabeçalho Retry-After quando a API Central está fora.</summary>
    public const int RetryAfterSegundos = 10;

    public static bool StatusPassageiro(HttpStatusCode status) =>
        status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    /// <summary>
    /// Envia o pedido montado por <paramref name="pedido"/> (um novo a cada tentativa: HttpRequestMessage não
    /// pode ser reenviado). Sem conexão ou 502/503/504: espera e tenta de novo. Na última tentativa devolve a
    /// resposta (ou a exceção) como veio, para quem chamou decidir.
    /// </summary>
    public static async Task<HttpResponseMessage> EnviarAsync(HttpClient http, Func<HttpRequestMessage> pedido,
        ILogger log, CancellationToken ct)
    {
        for (var tentativa = 0; ; tentativa++)
        {
            var ultima = tentativa >= Esperas.Length;
            using var mensagem = pedido();
            var rota = mensagem.RequestUri?.AbsolutePath;
            try
            {
                var resposta = await http.SendAsync(mensagem, ct);
                if (ultima || !StatusPassageiro(resposta.StatusCode))
                    return resposta;
                log.LogWarning("API Central respondeu {Status} em {Rota}; nova tentativa em {Espera} s.",
                    (int)resposta.StatusCode, rota, Esperas[tentativa].TotalSeconds);
                resposta.Dispose();
            }
            catch (HttpRequestException e) when (!ultima)
            {
                log.LogWarning("API Central inacessível em {Rota} ({Erro}); nova tentativa em {Espera} s.",
                    rota, e.Message, Esperas[tentativa].TotalSeconds);
            }
            await Task.Delay(Esperas[tentativa], ct);
        }
    }
}
