using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ConversorDesktop;

/// <summary>
/// As cinco abas: Início (painel, MainPage.Inicio.cs), Conversão (pastas monitoradas), Tabelas (GET /tabelas),
/// Logs (histórico local em arquivo, com filtro) e Configurações.
/// </summary>
public partial class MainPage
{
    private const int MaxLogEntries = 1000;
    private static readonly Color TabActiveBg = Color.FromArgb("#DBEAFE");
    private static readonly Color TabActiveText = Color.FromArgb("#1D4ED8");
    private static readonly Color TabIdleText = Color.FromArgb("#64748B");
    private static readonly Color WarnColor = Color.FromArgb("#B45309");
    private static readonly Color CleanColor = Color.FromArgb("#0E7490");
    private static readonly string LogsDirectory = Path.Combine(FileSystem.AppDataDirectory, "logs");
    private readonly object _logFileLock = new();
    private readonly List<LogEntry> _logEntries = [];   // do mais antigo para o mais novo; só na thread da tela
    private LogLevel? _logFilter;
    private string? _lastLogMessage;
    private bool _loadingTables;

    private enum Tab { Home, Conversion, Tables, Logs, Config }

    private enum LogLevel { Info, Success, Warning, Error, Clean }

    private sealed record LogEntry(DateTime When, LogLevel Level, string Message);

    // ---------- Abas ----------

    private (Button Button, View Content, Tab Tab)[] Tabs =>
    [
        (TabHomeButton, HomeTab, Tab.Home),
        (TabConversionButton, ConversionTab, Tab.Conversion),
        (TabTablesButton, TablesTab, Tab.Tables),
        (TabLogsButton, LogsTab, Tab.Logs),
        (TabConfigButton, ConfigTab, Tab.Config),
    ];

    private void OnTabClicked(object? sender, EventArgs e)
    {
        var clicked = Tabs.FirstOrDefault(t => t.Button == sender);
        if (clicked.Button is not null)
            SelectTab(clicked.Tab);
    }

    private void SelectTab(Tab tab)
    {
        foreach (var (button, content, which) in Tabs)
        {
            content.IsVisible = which == tab;
            button.BackgroundColor = which == tab ? TabActiveBg : Colors.Transparent;
            button.TextColor = which == tab ? TabActiveText : TabIdleText;
        }

        if (tab == Tab.Home)
            RenderHome();
        else if (tab == Tab.Tables)
            _ = LoadTablesAsync();
        else if (tab == Tab.Logs && _logFilter is null && LogFilterAll.BackgroundColor != TabActiveBg)
            HighlightLogFilter(LogFilterAll);
    }

    // ---------- Tabelas geradas ----------

    private void OnRefreshTablesClicked(object? sender, EventArgs e) => _ = LoadTablesAsync();

    private async Task LoadTablesAsync()
    {
        if (_loadingTables)
            return;
        if (!TryGetEndpoint(out var endpoint, out var error))
        {
            TablesStatusLabel.Text = "Configure a URL e a chave na aba Configurações para ver as tabelas.";
            return;
        }
        var apiKey = ApiKeyEntry.Text?.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            TablesStatusLabel.Text = "Informe a chave de acesso na aba Configurações para ver as tabelas.";
            return;
        }

        _loadingTables = true;
        RefreshTablesButton.IsEnabled = false;
        TablesStatusLabel.Text = "Consultando o serviço...";
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrlFromEndpoint(endpoint)}/tabelas");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                TablesStatusLabel.Text = (int)response.StatusCode switch
                {
                    401 => "O serviço recusou a chave (inválida ou revogada).",
                    404 => "Este serviço ainda não oferece a lista de tabelas. Atualize o Conversor no servidor.",
                    _ => $"O serviço respondeu {(int)response.StatusCode}: {ReadApiError(body)}"
                };
                return;
            }

            using var document = JsonDocument.Parse(body);
            var tables = document.RootElement.GetProperty("tabelas");
            RenderTables(tables);
            var count = tables.GetArrayLength();
            TablesStatusLabel.Text = count == 0
                ? "Nenhuma tabela gerada ainda."
                : $"{count} tabela(s) · atualizado às {DateTime.Now:HH:mm:ss}. Clique numa tabela para ver os arquivos.";
        }
        catch (TaskCanceledException)
        {
            TablesStatusLabel.Text = "O serviço não respondeu a tempo.";
        }
        catch (HttpRequestException)
        {
            TablesStatusLabel.Text = "Não foi possível alcançar o serviço. Verifique a URL e a rede.";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            TablesStatusLabel.Text = "O serviço respondeu num formato inesperado.";
        }
        finally
        {
            _loadingTables = false;
            RefreshTablesButton.IsEnabled = true;
        }
    }

    private void RenderTables(JsonElement tables)
    {
        TablesLayout.Children.Clear();
        foreach (var t in tables.EnumerateArray())
        {
            var ok = t.GetProperty("ultimo_ok").GetBoolean();
            var errors = t.GetProperty("arquivos_erro").GetInt32();

            var header = new Grid { ColumnDefinitions = { new(GridLength.Star), new(GridLength.Auto) }, ColumnSpacing = 10 };
            header.Add(new VerticalStackLayout
            {
                Spacing = 2,
                Children =
                {
                    new Label { Text = t.GetProperty("tabela").GetString(), FontFamily = "SoraSemiBold", FontSize = 15, TextColor = InkColor },
                    new Label
                    {
                        Text = $"{t.GetProperty("arquivos").GetInt32()} arquivo(s) · {FormatNumber(t.GetProperty("linhas"))} linhas"
                               + $" · última carga {FormatDate(t.GetProperty("ultima_carga"))}",
                        FontFamily = "SoraRegular", FontSize = 12, TextColor = MutedColor
                    }
                }
            });
            var chip = new Border
            {
                Padding = new Thickness(10, 3), StrokeThickness = 0, StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 999 },
                BackgroundColor = ok ? Color.FromArgb("#DCFCE7") : Color.FromArgb("#FEE2E2"), VerticalOptions = LayoutOptions.Center,
                Content = new Label
                {
                    Text = ok ? (errors > 0 ? $"OK · {errors} com erro" : "OK") : "Erro na última carga",
                    FontFamily = "SoraSemiBold", FontSize = 11, TextColor = ok ? SuccessColor : ErrorColor
                }
            };
            header.Add(chip, 1);

            var files = new VerticalStackLayout { Spacing = 6, IsVisible = false, Margin = new Thickness(0, 8, 0, 0) };
            foreach (var f in t.GetProperty("lista").EnumerateArray())
            {
                var fileOk = f.GetProperty("ok").GetBoolean();
                var line = new VerticalStackLayout { Spacing = 1 };
                line.Add(new Label
                {
                    Text = $"{(fileOk ? "✓" : "✗")}  {f.GetProperty("nome_arquivo").GetString()}",
                    FontFamily = "SoraSemiBold", FontSize = 12, TextColor = fileOk ? InkColor : ErrorColor
                });
                line.Add(new Label
                {
                    Text = $"      {FormatNumber(f.GetProperty("linhas"))} linhas · {FormatDate(f.GetProperty("data"))}",
                    FontFamily = "SoraRegular", FontSize = 11, TextColor = MutedColor
                });
                if (f.TryGetProperty("erro", out var err) && err.ValueKind == JsonValueKind.String && !fileOk)
                    line.Add(new Label { Text = $"      {err.GetString()}", FontFamily = "SoraRegular", FontSize = 11, TextColor = ErrorColor, LineBreakMode = LineBreakMode.WordWrap });
                files.Add(line);
            }

            var card = new Border
            {
                Padding = new Thickness(14, 12), Stroke = Color.FromArgb("#E2E8F0"), StrokeThickness = 1,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 12 },
                BackgroundColor = Color.FromArgb("#F8FAFC"),
                Content = new VerticalStackLayout { Children = { header, files } }
            };
            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) => files.IsVisible = !files.IsVisible;
            card.GestureRecognizers.Add(tap);
            TablesLayout.Add(card);
        }
    }

    private static string FormatNumber(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number ? value.GetInt64().ToString("N0", CultureInfo.GetCultureInfo("pt-BR")) : "0";

    private static string FormatDate(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && DateTime.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("dd/MM/yyyy HH:mm")
            : "—";

    // ---------- Logs ----------

    private void AddLog(string message)
    {
        // Mensagens de progresso ("Enviando x...") não vão para o log: o resultado vem logo depois.
        if (string.IsNullOrWhiteSpace(message) || message == _lastLogMessage || message.EndsWith("...", StringComparison.Ordinal))
            return;
        _lastLogMessage = message;
        var level = ClassifyLog(message);
        var now = DateTime.Now;
        WriteLogFile(now, level, message);
        MainThread.BeginInvokeOnMainThread(() => InsertLogRow(now, level, message));
    }

    private static LogLevel ClassifyLog(string message)
    {
        string[] errorStarts = ["ERRO:", "Falha", "Não foi possível", "O serviço não", "O serviço recusou", "O serviço respondeu",
                                "A API respondeu", "O Windows não permitiu", "Sem permissão", "Pasta indisponível", "O envio de"];
        if (errorStarts.Any(s => message.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
            return LogLevel.Error;
        string[] cleanStarts = ["LIMPA:", "Limpeza", "JSON temporário apagado", "Arquivo original apagado"];
        if (cleanStarts.Any(s => message.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
            return LogLevel.Clean;
        string[] warningStarts = ["AVISO:", "Monitoramento pausado", "Pasta removida", "Sessão encerrada", "Nível no Conversor",
                                  "Essa pasta já", "Adicione pelo menos", "Informe", "Salve a conexão"];
        if (warningStarts.Any(s => message.StartsWith(s, StringComparison.OrdinalIgnoreCase)))
            return LogLevel.Warning;
        if (message.Contains("linhas gravadas", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith("Modelo extraído", StringComparison.OrdinalIgnoreCase)
            || message.StartsWith("Conexão", StringComparison.OrdinalIgnoreCase))
            return LogLevel.Success;
        return LogLevel.Info;
    }

    private void WriteLogFile(DateTime when, LogLevel level, string message)
    {
        try
        {
            lock (_logFileLock)
            {
                Directory.CreateDirectory(LogsDirectory);
                File.AppendAllText(Path.Combine(LogsDirectory, $"conversor-{when:yyyy-MM-dd}.log"),
                    $"{when:yyyy-MM-dd HH:mm:ss} [{LevelName(level)}] {message}{Environment.NewLine}");
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Mostra na aba o fim dos arquivos de log mais recentes (histórico de antes de abrir o app).</summary>
    private void LoadLogHistory()
    {
        try
        {
            if (!Directory.Exists(LogsDirectory))
                return;
            var lines = new List<string>();
            foreach (var file in Directory.GetFiles(LogsDirectory, "conversor-*.log").OrderByDescending(f => f))
            {
                lines.InsertRange(0, File.ReadAllLines(file));
                if (lines.Count >= MaxLogEntries)
                    break;
            }
            foreach (var line in lines.TakeLast(MaxLogEntries))
            {
                // "aaaa-mm-dd hh:mm:ss [NIVEL] mensagem"
                if (line.Length < 22 || !DateTime.TryParse(line[..19], CultureInfo.InvariantCulture, DateTimeStyles.None, out var when))
                    continue;
                var close = line.IndexOf(']', 20);
                if (close < 0)
                    continue;
                var level = line[21..close] switch
                {
                    "ERRO" => LogLevel.Error, "OK" => LogLevel.Success, "AVISO" => LogLevel.Warning,
                    "LIMPA" => LogLevel.Clean, _ => LogLevel.Info
                };
                _logEntries.Add(new LogEntry(when, level, line[(close + 1)..].Trim()));
            }
            RenderLogs();
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void InsertLogRow(DateTime when, LogLevel level, string message)
    {
        var entry = new LogEntry(when, level, message);
        _logEntries.Add(entry);
        if (_logEntries.Count > MaxLogEntries)
            _logEntries.RemoveRange(0, _logEntries.Count - MaxLogEntries);
        if (MatchesLogFilter(entry))
        {
            LogsLayout.Children.Insert(0, BuildLogRow(entry));
            while (LogsLayout.Children.Count > MaxLogEntries)
                LogsLayout.Children.RemoveAt(LogsLayout.Children.Count - 1);
        }
        UpdateLogCount();
    }

    private bool MatchesLogFilter(LogEntry entry)
    {
        if (_logFilter is { } level && entry.Level != level)
            return false;
        var search = LogSearchEntry.Text?.Trim();
        return string.IsNullOrEmpty(search) || entry.Message.Contains(search, StringComparison.OrdinalIgnoreCase);
    }

    private void RenderLogs()
    {
        LogsLayout.Children.Clear();
        for (var i = _logEntries.Count - 1; i >= 0; i--)
            if (MatchesLogFilter(_logEntries[i]))
                LogsLayout.Children.Add(BuildLogRow(_logEntries[i]));
        UpdateLogCount();
    }

    private void UpdateLogCount()
    {
        var filtered = _logFilter is not null || !string.IsNullOrWhiteSpace(LogSearchEntry.Text);
        LogCountLabel.Text = filtered
            ? $"{LogsLayout.Children.Count} de {_logEntries.Count} registro(s)"
            : $"{_logEntries.Count} registro(s)";
    }

    private static Grid BuildLogRow(LogEntry entry)
    {
        var (color, tag) = entry.Level switch
        {
            LogLevel.Error => (ErrorColor, "ERRO"),
            LogLevel.Success => (SuccessColor, "OK"),
            LogLevel.Warning => (WarnColor, "AVISO"),
            LogLevel.Clean => (CleanColor, "LIMPA"),
            _ => (InkColor, "")
        };
        var row = new Grid
        {
            ColumnDefinitions = { new(new GridLength(118)), new(new GridLength(52)), new(GridLength.Star) },
            ColumnSpacing = 10,
            Padding = new Thickness(0, 7),
        };
        row.Add(new Label
        {
            Text = entry.When.Date == DateTime.Today ? entry.When.ToString("HH:mm:ss") : entry.When.ToString("dd/MM HH:mm:ss"),
            FontFamily = "SoraRegular", FontSize = 12, TextColor = MutedColor
        });
        row.Add(new Label { Text = tag, FontFamily = "SoraBold", FontSize = 11, TextColor = color, VerticalOptions = LayoutOptions.Center }, 1);
        row.Add(new Label { Text = entry.Message, FontFamily = "SoraRegular", FontSize = 12, TextColor = color, LineBreakMode = LineBreakMode.WordWrap }, 2);
        return row;
    }

    private static string LevelName(LogLevel level) => level switch
    {
        LogLevel.Error => "ERRO", LogLevel.Success => "OK", LogLevel.Warning => "AVISO", LogLevel.Clean => "LIMPA", _ => "INFO"
    };

    private void OnLogFilterClicked(object? sender, EventArgs e)
    {
        if (sender is not Button button)
            return;
        _logFilter = button == LogFilterError ? LogLevel.Error
            : button == LogFilterWarning ? LogLevel.Warning
            : button == LogFilterOk ? LogLevel.Success
            : button == LogFilterClean ? LogLevel.Clean
            : null;
        HighlightLogFilter(button);
        RenderLogs();
    }

    private void HighlightLogFilter(Button active)
    {
        foreach (var chip in new[] { LogFilterAll, LogFilterError, LogFilterWarning, LogFilterOk, LogFilterClean })
        {
            chip.BackgroundColor = chip == active ? TabActiveBg : Color.FromArgb("#F6F9FE");
            chip.TextColor = chip == active ? TabActiveText : TabIdleText;
        }
    }

    private void OnLogSearchChanged(object? sender, TextChangedEventArgs e) => RenderLogs();

    /// <summary>Limpa só a lista da tela; os arquivos de log do dia continuam na pasta de logs.</summary>
    private void OnClearLogsClicked(object? sender, EventArgs e)
    {
        _logEntries.Clear();
        LogsLayout.Children.Clear();
        _lastLogMessage = null;
        UpdateLogCount();
    }

    private void OnOpenLogsFolderClicked(object? sender, EventArgs e)
    {
        try
        {
            Directory.CreateDirectory(LogsDirectory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{LogsDirectory}\"") { UseShellExecute = true });
        }
        catch (Exception)
        {
            SetStatus("Não foi possível abrir a pasta de logs.");
        }
    }
}
