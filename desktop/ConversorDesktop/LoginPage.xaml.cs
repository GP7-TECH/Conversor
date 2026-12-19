using ConversorDesktop.Services;

namespace ConversorDesktop;

/// <summary>
/// Entrada no app. Só passa para a tela principal quando a API Central confirma login, empresa e permissão
/// do Conversor; a decisão é do servidor, esta tela apenas mostra o resultado.
/// </summary>
public partial class LoginPage : ContentPage
{
    private static string? _avisoPendente;
    private bool _tentouRestaurar;
    private bool _ocupado;
    // Espera pela API Central fora do ar (restaurar sessão, entrar): cancelada se o usuário trocar o endereço.
    private CancellationTokenSource _espera = new();

    public LoginPage()
    {
        InitializeComponent();
        VersionLabel.Text = $"versão {Versao.Atual}";
    }

    private static Sessao Sessao => Sessao.Atual;

    /// <summary>Volta para o login (saída, sessão expirada ou acesso revogado), com o motivo na tela.</summary>
    public static async Task VoltarAsync(string? aviso)
    {
        _avisoPendente = aviso;
        await Shell.Current.GoToAsync("//login");
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        LoginEntry.Text = string.IsNullOrEmpty(LoginEntry.Text) ? Sessao.UltimoLogin : LoginEntry.Text;
        ApiCentralEntry.Text = Sessao.Api.BaseUrl;
        ServicoEntry.Text = ServicoConversor.BaseUrl;

        if (_avisoPendente is { } aviso)
        {
            _avisoPendente = null;
            CancelarEspera();
            if (Sessao.Usuario is not null && Sessao.Permissao is { Permitido: false } perm)
                MostrarBloqueio(perm, aviso);
            else
                MostrarLogin(aviso);
            return;
        }

        if (_tentouRestaurar)
            return;
        _tentouRestaurar = true;
        await RestaurarAsync();
    }

    private async Task RestaurarAsync()
    {
        Mostrar(LoadingPanel);
        LoadingLabel.Text = "Conectando à API Central...";
        try
        {
            // API Central fora do ar (ex.: o Windows acabou de ligar, sem rede): não cai na tela de login.
            // Fica aguardando e reconecta sozinho com a sessão salva assim que a API voltar.
            var estado = await Reenvio.AteConseguirAsync(() => Sessao.RestaurarAsync(),
                atraso => LoadingLabel.Text = "API Central indisponível — aguardando para reconectar. "
                                              + $"Nova tentativa em {Segundos(atraso)} s.",
                _espera.Token);
            if (estado is null)
            {
                MostrarLogin(null);
                PedirAtencaoSeEscondido("Entre com seu usuário para o Conversor voltar a monitorar as pastas.");
                return;
            }
            await TratarAsync(estado.Value);
        }
        catch (ApiException e)
        {
            MostrarLogin(e.SemConexao
                ? "Sem conexão com a API Central. Verifique a internet e entre novamente."
                : e.Message);
            PedirAtencaoSeEscondido("O Conversor não conseguiu confirmar seu acesso. Abra o app para entrar.");
        }
        catch (OperationCanceledException)
        {
            // Espera cancelada (troca de endereço da API ou volta ao login): quem cancelou já mudou a tela.
        }
    }

    private async Task TratarAsync(EstadoEntrada estado)
    {
        switch (estado)
        {
            case EstadoEntrada.Liberado:
                await Shell.Current.GoToAsync("//main");
                break;
            case EstadoEntrada.EscolherEmpresa:
                CompanyPicker.ItemsSource = Sessao.Empresas.ToList();
                CompanyPicker.SelectedIndex = 0;
                Mostrar(CompanyPanel);
                MostrarUsuario();
                break;
            case EstadoEntrada.SemEmpresa:
                MostrarBloqueio(null, null);
                break;
            case EstadoEntrada.SemPermissao:
                MostrarBloqueio(Sessao.Permissao, null);
                PedirAtencaoSeEscondido("Seu acesso ao Conversor não está liberado.");
                break;
        }
    }

    private void OnLoginCompleted(object? sender, EventArgs e) => PasswordEntry.Focus();

    private async void OnEnterClicked(object? sender, EventArgs e)
    {
        var login = LoginEntry.Text?.Trim() ?? "";
        var senha = PasswordEntry.Text ?? "";
        if (login.Length == 0 || senha.Length == 0)
        {
            MostrarErro("Informe usuário e senha.");
            return;
        }

        await Ocupado(EnterButton, "Entrando...", async () =>
        {
            try
            {
                // Sem conexão ou API fora (502/503/504): avisa e tenta de novo sozinho, em vez de parar num erro.
                var estado = await Reenvio.AteConseguirAsync(() => Sessao.EntrarAsync(login, senha),
                    atraso => MostrarErro("API Central indisponível — aguardando para entrar. "
                                          + $"Nova tentativa em {Segundos(atraso)} s."),
                    _espera.Token);
                PasswordEntry.Text = "";
                LoginErrorLabel.IsVisible = false;
                await TratarAsync(estado);
            }
            catch (ApiException ex)
            {
                MostrarErro(ex.Status == 401 ? "Usuário ou senha incorretos." : ex.Message);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private async void OnCompanyChosen(object? sender, EventArgs e)
    {
        if (CompanyPicker.SelectedItem is not Empresa empresa)
            return;
        Mostrar(LoadingPanel);
        LoadingLabel.Text = "Conferindo seu acesso ao Conversor...";
        try
        {
            await TratarAsync(await Reenvio.AteConseguirAsync(() => Sessao.EscolherEmpresaAsync(empresa),
                atraso => LoadingLabel.Text = "API Central indisponível — aguardando para conferir seu acesso. "
                                              + $"Nova tentativa em {Segundos(atraso)} s.",
                _espera.Token));
        }
        catch (ApiException ex)
        {
            MostrarLogin(ex.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async void OnRequestAccessClicked(object? sender, EventArgs e)
    {
        await Ocupado(RequestButton, "Enviando...", async () =>
        {
            try
            {
                await Sessao.SolicitarAcessoAsync(ReasonEditor.Text);
                ReasonEditor.Text = "";
                MostrarBloqueio(Sessao.Permissao, null);
            }
            catch (ApiException ex) when (ex.Status == 409)
            {
                await TratarAsync(await Sessao.EscolherEmpresaAsync(Sessao.Empresa!));   // já liberado
            }
            catch (ApiException ex)
            {
                BlockedText.Text = ex.Message;
            }
        });
    }

    private async void OnRecheckClicked(object? sender, EventArgs e)
    {
        await Ocupado(RecheckButton, "Verificando...", async () =>
        {
            try
            {
                if (Sessao.Empresa is null)
                {
                    var estado = await Sessao.RestaurarAsync();
                    if (estado is null)
                        MostrarLogin("Sua sessão expirou. Entre novamente.");
                    else
                        await TratarAsync(estado.Value);
                    return;
                }
                await TratarAsync(await Sessao.EscolherEmpresaAsync(Sessao.Empresa));
            }
            catch (ApiException ex)
            {
                BlockedText.Text = ex.Message;
            }
        });
    }

    private async void OnLogoutClicked(object? sender, EventArgs e)
    {
        await Sessao.SairAsync();
        MostrarLogin(null);
    }

    private void OnAdvancedTapped(object? sender, TappedEventArgs e) => AdvancedPanel.IsVisible = !AdvancedPanel.IsVisible;

    private async void OnSaveApiClicked(object? sender, EventArgs e)
    {
        if (!ApiCentral.UrlValida(ApiCentralEntry.Text, out var erro))
        {
            ApiStatusLabel.Text = erro;
            return;
        }
        if (!ApiCentral.UrlValida(ServicoEntry.Text, out erro))
        {
            ApiStatusLabel.Text = erro.Replace("api.gp7distribuidora.io", "conversor.gp7distribuidora.io");
            return;
        }
        ServicoConversor.BaseUrl = ServicoEntry.Text!;
        await TrocarApiAsync(ApiCentralEntry.Text!);
    }

    private async void OnResetApiClicked(object? sender, EventArgs e)
    {
        ServicoConversor.BaseUrl = ServicoConversor.UrlPadrao;
        await TrocarApiAsync(ApiCentral.UrlPadrao);
    }

    private async Task TrocarApiAsync(string url)
    {
        CancelarEspera();
        if (!string.Equals(url.TrimEnd('/'), Sessao.Api.BaseUrl, StringComparison.OrdinalIgnoreCase) && Sessao.Usuario is not null)
            await Sessao.SairAsync();     // o token de uma API não vale na outra
        Sessao.Api.BaseUrl = url;
        ApiCentralEntry.Text = Sessao.Api.BaseUrl;
        ServicoEntry.Text = ServicoConversor.BaseUrl;
        ApiStatusLabel.Text = "Testando...";
        var api = await Sessao.Api.SaudavelAsync();
        var servico = await ServicoConversor.SaudavelAsync();
        ApiStatusLabel.Text = (api ? "API Central respondeu. " : "A API Central não respondeu nesse endereço. ")
            + (servico ? "Serviço de gravação respondeu." : "O serviço de gravação não respondeu nesse endereço.");
        if (!LoginPanel.IsVisible)
            MostrarLogin(null);
    }

    private void CancelarEspera()
    {
        _espera.Cancel();
        _espera = new CancellationTokenSource();
    }

    private static string Segundos(TimeSpan atraso) => Math.Ceiling(atraso.TotalSeconds).ToString("0");

    // ------------------------------------------------------------------ painéis

    private void Mostrar(View painel)
    {
        foreach (var p in new View[] { LoadingPanel, LoginPanel, CompanyPanel, BlockedPanel })
            p.IsVisible = p == painel;
    }

    private void MostrarLogin(string? erro)
    {
        TitleLabel.Text = "Entrar";
        SubtitleLabel.Text = "Use o mesmo usuário e senha do sistema GP7.";
        UserLabel.IsVisible = false;
        Mostrar(LoginPanel);
        if (erro is null)
            LoginErrorLabel.IsVisible = false;
        else
            MostrarErro(erro);
    }

    private void MostrarErro(string mensagem)
    {
        LoginErrorLabel.Text = mensagem;
        LoginErrorLabel.IsVisible = true;
    }

    private void MostrarUsuario()
    {
        if (Sessao.Usuario is not { } u)
            return;
        UserLabel.Text = Sessao.Empresa is { } emp ? $"Conectado como {u.Nome} ({u.Email}) · {emp.Exibicao}"
                                                   : $"Conectado como {u.Nome} ({u.Email})";
        UserLabel.IsVisible = true;
    }

    private void MostrarBloqueio(PermissaoConversor? perm, string? aviso)
    {
        Mostrar(BlockedPanel);
        MostrarUsuario();
        TitleLabel.Text = "Acesso pendente";
        SubtitleLabel.Text = "O Conversor só funciona para usuários liberados pelo DEV.";

        if (perm is null)
        {
            BlockedTitle.Text = "Cadastro sem empresa";
            BlockedText.Text = "Seu usuário ainda não está vinculado a uma empresa do GP7. "
                               + "Aguarde a aprovação do cadastro no sistema e clique em Verificar novamente.";
            RequestForm.IsVisible = false;
            return;
        }

        BlockedTitle.Text = "Acesso ao Conversor não liberado";
        var pedido = perm.Solicitacao;
        var texto = pedido?.Status switch
        {
            "pendente" => $"Seu pedido de {pedido.CriadoEm?.LocalDateTime:dd/MM/yyyy HH:mm} está aguardando o DEV.",
            "negada" => "Seu último pedido foi negado"
                        + (string.IsNullOrWhiteSpace(pedido.Observacao) ? "." : $": {pedido.Observacao}")
                        + " Você pode pedir de novo.",
            _ when perm.Fonte == "usuario" => "O DEV bloqueou o seu acesso ao Conversor. Você pode pedir a liberação.",
            _ => "Peça a liberação ao DEV. Você será avisado aqui assim que for aprovado.",
        };
        BlockedText.Text = aviso is null ? texto : $"{aviso} {texto}";
        RequestForm.IsVisible = pedido?.Status != "pendente";
    }

    private async Task Ocupado(Button botao, string texto, Func<Task> acao)
    {
        if (_ocupado)
            return;
        _ocupado = true;
        var original = botao.Text;
        botao.Text = texto;
        botao.IsEnabled = false;
        try
        {
            await acao();
        }
        finally
        {
            botao.Text = original;
            botao.IsEnabled = true;
            _ocupado = false;
        }
    }

    private static void PedirAtencaoSeEscondido(string mensagem)
    {
#if WINDOWS
        WinUI.TrayIcon.MostrarComAviso(mensagem);
#endif
    }
}
