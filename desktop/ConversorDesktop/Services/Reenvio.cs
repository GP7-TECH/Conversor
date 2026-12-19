namespace ConversorDesktop.Services;

/// <summary>
/// Espera crescente para quando a API Central (ou o serviço de conversão) está fora do ar: 2 s, 4 s, 8 s...
/// até 60 s, com uma pequena variação aleatória para vários computadores não voltarem todos no mesmo segundo.
/// O app nunca desiste: espera a API voltar e continua o que estava fazendo.
/// </summary>
public static class Reenvio
{
    public static readonly TimeSpan Minimo = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan Maximo = TimeSpan.FromSeconds(60);

    /// <summary>Espera antes da tentativa seguinte à falha número <paramref name="falhas"/> (1, 2, 3...).</summary>
    public static TimeSpan Atraso(int falhas, TimeSpan? sugerido = null)
    {
        var segundos = Minimo.TotalSeconds * Math.Pow(2, Math.Clamp(falhas - 1, 0, 10));
        segundos = Math.Min(segundos, Maximo.TotalSeconds) * (0.85 + Random.Shared.NextDouble() * 0.3);
        if (sugerido is { } s && s.TotalSeconds > segundos)
            segundos = s.TotalSeconds;      // Retry-After do serviço
        return TimeSpan.FromSeconds(Math.Clamp(segundos, 1, Maximo.TotalSeconds));
    }

    /// <summary>
    /// Falha passageira da API Central: sem conexão, tempo esgotado ou 502/503/504 (fora do ar, reiniciando,
    /// atrás do proxy). 4xx (login, permissão, validação) não é passageiro e volta na hora para quem chamou.
    /// </summary>
    public static bool Passageira(ApiException e) => e.SemConexao || e.Status is 408 or 502 or 503 or 504;

    /// <summary>
    /// Executa <paramref name="acao"/> até a API Central responder. Em falha passageira chama
    /// <paramref name="aoEsperar"/> (para a tela mostrar "aguardando") e tenta de novo depois da espera.
    /// Qualquer outro erro sobe normalmente.
    /// </summary>
    public static async Task<T> AteConseguirAsync<T>(Func<Task<T>> acao, Action<TimeSpan> aoEsperar,
                                                     CancellationToken ct = default)
    {
        for (var falhas = 1; ; falhas++)
        {
            try
            {
                return await acao();
            }
            catch (ApiException e) when (Passageira(e) && !ct.IsCancellationRequested)
            {
                var atraso = Atraso(falhas);
                aoEsperar(atraso);
                await Task.Delay(atraso, ct);
            }
        }
    }
}

/// <summary>
/// Estado compartilhado dos envios enquanto a API Central/serviço está fora: um único relógio de espera para
/// todos os arquivos pendentes, para não martelar o servidor com um pedido por arquivo a cada volta.
/// </summary>
public sealed class EsperaEnvio
{
    private readonly object _trava = new();
    private int _falhas;
    private DateTime _proxima = DateTime.MinValue;
    private CancellationTokenSource _acordar = new();

    /// <summary>Há uma espera em curso: quem for enviar agora deve aguardar.</summary>
    public bool EmEspera
    {
        get
        {
            lock (_trava)
                return DateTime.UtcNow < _proxima;
        }
    }

    /// <summary>Quantas falhas seguidas (0 = tudo normal).</summary>
    public int Falhas
    {
        get
        {
            lock (_trava)
                return _falhas;
        }
    }

    /// <summary>Registra uma falha passageira e devolve quanto tempo esperar até a próxima tentativa.</summary>
    public TimeSpan RegistrarFalha(TimeSpan? sugerido = null)
    {
        lock (_trava)
        {
            _falhas++;
            var atraso = Reenvio.Atraso(_falhas, sugerido);
            _proxima = DateTime.UtcNow + atraso;
            return atraso;
        }
    }

    /// <summary>Um envio deu certo: devolve true se antes havia uma espera (a conexão voltou).</summary>
    public bool RegistrarSucesso()
    {
        lock (_trava)
        {
            var voltou = _falhas > 0;
            _falhas = 0;
            _proxima = DateTime.MinValue;
            return voltou;
        }
    }

    /// <summary>A API voltou a responder (checagem da tela Início): encerra a espera e libera os pendentes já.</summary>
    public void Acordar()
    {
        CancellationTokenSource antigo;
        lock (_trava)
        {
            if (_falhas == 0)
                return;
            _proxima = DateTime.MinValue;
            antigo = _acordar;
            _acordar = new CancellationTokenSource();
        }
        antigo.Cancel();    // sem Dispose: quem está aguardando ainda pode estar ligado a ele
    }

    /// <summary>Aguarda até a hora da próxima tentativa (ou até <see cref="Acordar"/>).</summary>
    public async Task AguardarAsync(CancellationToken ct)
    {
        while (true)
        {
            TimeSpan falta;
            CancellationToken acordar;
            lock (_trava)
            {
                falta = _proxima - DateTime.UtcNow;
                acordar = _acordar.Token;
            }
            if (falta <= TimeSpan.Zero)
                return;
            using var junto = CancellationTokenSource.CreateLinkedTokenSource(ct, acordar);
            try
            {
                await Task.Delay(falta, junto.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Acordado: volta ao laço e confere a hora de novo.
            }
        }
    }
}
