namespace ConversorDesktop.Services;

public enum EstadoEntrada
{
    /// <summary>Logado, empresa escolhida e Conversor liberado pela API.</summary>
    Liberado,
    /// <summary>Logado em mais de uma empresa: falta escolher.</summary>
    EscolherEmpresa,
    /// <summary>Logado, mas sem vínculo ativo com nenhuma empresa (cadastro aguardando aprovação).</summary>
    SemEmpresa,
    /// <summary>Logado, mas a API não libera o Conversor para este usuário.</summary>
    SemPermissao,
}

/// <summary>
/// Sessão do usuário no Conversor. A senha nunca é guardada: só o refresh token, no cofre do Windows
/// (SecureStorage/DPAPI). O access token vive em memória. A permissão é sempre a que a API devolve e é
/// conferida de novo a cada <see cref="IntervaloVerificacao"/>: revogada no Painel DEV, o app para.
/// </summary>
public sealed class Sessao
{
    public static Sessao Atual { get; } = new();

    private const string RefreshKey = "conversor.refresh_token";
    private const string EmpresaPreference = "conversor.empresa_id";
    private const string UltimoLoginPreference = "conversor.ultimo_login";
    public static readonly TimeSpan IntervaloVerificacao = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _renovando = new(1, 1);
    private CancellationTokenSource? _verificacao;

    private Sessao()
    {
        Api.RenovarTokenAsync = RenovarAsync;
    }

    public ApiCentral Api { get; } = new();
    public Usuario? Usuario { get; private set; }
    public IReadOnlyList<Empresa> Empresas { get; private set; } = [];
    public Empresa? Empresa { get; private set; }
    public PermissaoConversor? Permissao { get; private set; }
    public bool Liberado => Usuario is not null && Empresa is not null && Permissao?.Permitido == true;

    /// <summary>A permissão mudou numa verificação periódica (ex.: o DEV revogou).</summary>
    public event Action<PermissaoConversor>? PermissaoMudou;

    /// <summary>A sessão acabou fora do controle do usuário (refresh expirado, usuário inativado). Traz o motivo.</summary>
    public event Action<string>? SessaoEncerrada;

    public static string UltimoLogin
    {
        get => Preferences.Default.Get(UltimoLoginPreference, "");
        private set => Preferences.Default.Set(UltimoLoginPreference, value);
    }

    public async Task<EstadoEntrada> EntrarAsync(string login, string senha, CancellationToken ct = default)
    {
        var tokens = await Api.PostAnonimoAsync<TokenResposta>("/auth/login", new LoginPedido(login.Trim(), senha), ct);
        await GuardarTokensAsync(tokens);
        UltimoLogin = login.Trim();
        try
        {
            return await CarregarAsync(ct);
        }
        catch (ApiException)
        {
            // Senha certa, mas sem como confirmar o acesso (ex.: API sem o Conversor): não deixa sessão aberta.
            await SairAsync();
            throw;
        }
    }

    /// <summary>Volta a sessão salva sem pedir a senha. null: não havia sessão (ou expirou): mostrar o login.</summary>
    public async Task<EstadoEntrada?> RestaurarAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(await LerRefreshAsync()))
            return null;
        if (!await RenovarAsync())
            return Api.AccessToken is null && string.IsNullOrEmpty(await LerRefreshAsync())
                ? null
                : throw new ApiException(0, "Não foi possível conectar à API Central. Verifique a internet.");
        return await CarregarAsync(ct);
    }

    private async Task<EstadoEntrada> CarregarAsync(CancellationToken ct)
    {
        Usuario = await Api.GetAsync<Usuario>("/auth/me", ct);
        Empresas = await Api.GetAsync<List<Empresa>>("/empresas", ct);
        if (Empresas.Count == 0)
            return EstadoEntrada.SemEmpresa;
        var salva = Preferences.Default.Get(EmpresaPreference, 0);
        var escolhida = Empresas.FirstOrDefault(e => e.Id == salva) ?? (Empresas.Count == 1 ? Empresas[0] : null);
        if (escolhida is null)
            return EstadoEntrada.EscolherEmpresa;
        return await EscolherEmpresaAsync(escolhida, ct);
    }

    public async Task<EstadoEntrada> EscolherEmpresaAsync(Empresa empresa, CancellationToken ct = default)
    {
        Empresa = empresa;
        Preferences.Default.Set(EmpresaPreference, empresa.Id);
        Permissao = await Api.GetAsync<PermissaoConversor>($"/empresas/{empresa.Id}/conversor/permissao", ct);
        if (!Permissao.Permitido)
            return EstadoEntrada.SemPermissao;
        IniciarVerificacao();
        return EstadoEntrada.Liberado;
    }

    public async Task<PermissaoConversor> AtualizarPermissaoAsync(CancellationToken ct = default)
    {
        var empresa = Empresa ?? throw new InvalidOperationException("Nenhuma empresa escolhida.");
        Permissao = await Api.GetAsync<PermissaoConversor>($"/empresas/{empresa.Id}/conversor/permissao", ct);
        return Permissao;
    }

    public async Task<SolicitacaoAcesso> SolicitarAcessoAsync(string? motivo, CancellationToken ct = default)
    {
        var empresa = Empresa ?? throw new InvalidOperationException("Nenhuma empresa escolhida.");
        var pedido = await Api.PostAsync<SolicitacaoAcesso>($"/empresas/{empresa.Id}/conversor/solicitacoes",
            new PedidoAcesso(string.IsNullOrWhiteSpace(motivo) ? null : motivo.Trim()), ct);
        await AtualizarPermissaoAsync(ct);
        return pedido;
    }

    /// <summary>Encerra a sessão na API (se der) e apaga o que ficou no computador.</summary>
    public async Task SairAsync()
    {
        PararVerificacao();
        if (Api.AccessToken is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await Api.PostAsync<Mensagem>("/auth/logout", null, cts.Token);
            }
            catch (Exception e) when (e is ApiException or OperationCanceledException)
            {
                // Sem rede: a sessão expira sozinha no servidor; aqui ela some de qualquer forma.
            }
        }
        Limpar();
    }

    private void Limpar()
    {
        Api.AccessToken = null;
        Usuario = null;
        Empresa = null;
        Empresas = [];
        Permissao = null;
        try
        {
            SecureStorage.Default.Remove(RefreshKey);
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Troca o refresh token por um par novo. Um de cada vez: duas telas com 401 não gastam o mesmo token.</summary>
    private async Task<bool> RenovarAsync()
    {
        var tokenUsado = Api.AccessToken;
        await _renovando.WaitAsync();
        try
        {
            if (Api.AccessToken is not null && Api.AccessToken != tokenUsado)
                return true;     // outra chamada já renovou enquanto esta esperava
            var refresh = await LerRefreshAsync();
            if (string.IsNullOrEmpty(refresh))
                return false;
            try
            {
                await GuardarTokensAsync(await Api.PostAnonimoAsync<TokenResposta>("/auth/refresh", new RefreshPedido(refresh)));
                return true;
            }
            catch (ApiException e) when (!e.SemConexao && e.Status is 400 or 401 or 403 or 422)
            {
                var tinhaSessao = Usuario is not null;
                PararVerificacao();
                Limpar();
                if (tinhaSessao)
                    SessaoEncerrada?.Invoke("Sua sessão expirou ou foi encerrada. Entre novamente.");
                return false;
            }
            catch (ApiException)
            {
                return false;    // sem conexão: mantém o refresh para tentar de novo
            }
        }
        finally
        {
            _renovando.Release();
        }
    }

    private async Task GuardarTokensAsync(TokenResposta tokens)
    {
        Api.AccessToken = tokens.AccessToken;
        await SecureStorage.Default.SetAsync(RefreshKey, tokens.RefreshToken);
    }

    private static async Task<string?> LerRefreshAsync()
    {
        try
        {
            return await SecureStorage.Default.GetAsync(RefreshKey);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void IniciarVerificacao()
    {
        PararVerificacao();
        var cts = _verificacao = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(IntervaloVerificacao);
            try
            {
                while (await timer.WaitForNextTickAsync(cts.Token))
                {
                    try
                    {
                        var antes = Permissao;
                        var agora = await AtualizarPermissaoAsync(cts.Token);
                        if (antes is null || antes.Permitido != agora.Permitido || antes.Nivel != agora.Nivel)
                            MainThread.BeginInvokeOnMainThread(() => PermissaoMudou?.Invoke(agora));
                    }
                    catch (ApiException e) when (e.Status is 403 or 404)
                    {
                        // Vínculo com a empresa suspenso/removido: equivale a perder o acesso.
                        var bloqueio = new PermissaoConversor(false, null, "nenhuma", [], null);
                        Permissao = bloqueio;
                        MainThread.BeginInvokeOnMainThread(() => PermissaoMudou?.Invoke(bloqueio));
                    }
                    catch (ApiException)
                    {
                        // Sem rede ou API fora: mantém a última permissão e confere na próxima volta.
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void PararVerificacao()
    {
        _verificacao?.Cancel();
        _verificacao = null;
    }
}
