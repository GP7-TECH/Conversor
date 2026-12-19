using System.Diagnostics;
using System.Globalization;
using ConversorDesktop.Services;

namespace ConversorDesktop;

/// <summary>Aba Início: usuário, monitoramento, números do dia, última execução e conexão com a API Central.</summary>
public partial class MainPage
{
    private static readonly TimeSpan ApiCheckInterval = TimeSpan.FromMinutes(1);
    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");
    private IDispatcherTimer? _apiTimer;
    private bool _checkingApi;
    private bool? _apiOnline;
    private long _apiLatencyMs;
    private DateTime? _apiCheckedAt;

    /// <summary>Liga os números do painel e a checagem periódica da API (uma vez, no construtor da página).</summary>
    private void InitHome()
    {
        Estatisticas.Atual.Mudou += () => MainThread.BeginInvokeOnMainThread(RenderHome);
        _apiTimer = Dispatcher.CreateTimer();
        _apiTimer.Interval = ApiCheckInterval;
        _apiTimer.Tick += (_, _) => _ = CheckApiAsync();
        _apiTimer.Start();
        _ = CheckApiAsync();
    }

    private void RenderHome()
    {
        var sessao = Sessao.Atual;
        HomeUserLabel.Text = sessao.Usuario?.Nome ?? "—";
        HomeUserDetailLabel.Text = sessao.Usuario is { } u
            ? $"{u.Email} · {sessao.Empresa?.Exibicao ?? "sem empresa"} · nível {sessao.Permissao?.NivelExibicao ?? "—"}"
            : "Não conectado";
        AccountLabel.Text = sessao.Usuario is { } conta
            ? $"{conta.Nome} ({conta.Email}) · {sessao.Empresa?.Exibicao} · nível {sessao.Permissao?.NivelExibicao}"
            : "Não conectado.";
        AccountApiLabel.Text = $"API Central: {sessao.Api.BaseUrl} · envio: {ServicoConversor.BaseUrl}/ingest · versão do app {Versao.Atual}";

        var aguardando = _isMonitoring && _espera.Falhas > 0;
        HomeMonitorLabel.Text = aguardando ? "Aguardando a API Central para reenviar"
            : _isMonitoring ? $"Monitorando {_watchedFolders.Count} pasta(s)" : "Monitoramento pausado";
        HomeMonitorLabel.TextColor = _isMonitoring && !aguardando ? SuccessColor : WarnColor;
        HomeMonitorPill.BackgroundColor = Color.FromArgb(_isMonitoring && !aguardando ? "#DCFCE7" : "#FEF3C7");

        var stats = Estatisticas.Atual;
        var hoje = stats.Hojes;
        HomeProcessedLabel.Text = Numero(hoje.Processados);
        HomeConvertedLabel.Text = Numero(hoje.Conversoes);
        HomeSentLabel.Text = Numero(hoje.Enviados);
        HomeErrorsLabel.Text = Numero(hoje.Erros);
        HomeErrorsLabel.TextColor = hoje.Erros > 0 ? ErrorColor : InkColor;
        HomeProcessedTotalLabel.Text = $"{Numero(stats.Total.Processados)} no total";
        HomeConvertedTotalLabel.Text = $"{Numero(stats.Total.Conversoes)} no total";
        HomeSentTotalLabel.Text = $"{Numero(stats.Total.Enviados)} no total";
        HomeErrorsTotalLabel.Text = $"{Numero(stats.Total.Erros)} no total";

        if (stats.UltimaExecucao is { } quando)
        {
            HomeLastRunLabel.Text = (quando.Date == DateTime.Today ? "Hoje às " : quando.ToString("dd/MM/yyyy 'às' ")) + quando.ToString("HH:mm");
            HomeLastResultLabel.Text = (stats.UltimoOk ? "✓ " : "✗ ") + stats.UltimoResultado;
            HomeLastResultLabel.TextColor = stats.UltimoOk ? SuccessColor : ErrorColor;
        }
        else
        {
            HomeLastRunLabel.Text = "Nenhum arquivo processado ainda";
            HomeLastResultLabel.Text = "";
        }

        RenderApiStatus();
    }

    private void RenderApiStatus()
    {
        HomeApiLabel.Text = _apiOnline switch
        {
            true => "● Conectada",
            false => "● Sem conexão",
            null => "Verificando...",
        };
        HomeApiLabel.TextColor = _apiOnline switch { true => SuccessColor, false => ErrorColor, _ => MutedColor };
        HomeApiDetailLabel.Text = _apiCheckedAt is { } em
            ? (_apiOnline == true ? $"Respondeu em {_apiLatencyMs} ms · " : "Não respondeu · ") + $"verificado às {em:HH:mm:ss}"
            : Sessao.Atual.Api.BaseUrl;
    }

    private void OnCheckApiClicked(object? sender, EventArgs e) => _ = CheckApiAsync();

    private async Task CheckApiAsync()
    {
        if (_checkingApi)
            return;
        _checkingApi = true;
        HomeApiCheckButton.IsEnabled = false;
        try
        {
            var relogio = Stopwatch.StartNew();
            var online = await Sessao.Atual.Api.SaudavelAsync();
            _apiLatencyMs = relogio.ElapsedMilliseconds;
            if (online != _apiOnline && _apiOnline is not null)
                AddLog(online ? "Conexão com a API Central restabelecida." : "AVISO: a API Central não está respondendo.");
            _apiOnline = online;
            if (online)
                _espera.Acordar();    // a API voltou: os arquivos pendentes não esperam o fim da espera
            _apiCheckedAt = DateTime.Now;
        }
        finally
        {
            _checkingApi = false;
            HomeApiCheckButton.IsEnabled = true;
            RenderApiStatus();
        }
    }

    private static string Numero(int valor) => valor.ToString("N0", PtBr);
}
