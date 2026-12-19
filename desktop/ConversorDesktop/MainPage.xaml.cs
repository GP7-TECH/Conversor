using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ConversorDesktop.Services;

namespace ConversorDesktop;

public partial class MainPage : ContentPage
{
    private const long MaxFileSize = 50 * 1024 * 1024;
    // Da versão 1.3 (URL + chave do painel do serviço): só para apagar do computador.
    private const string LegacyApiUrlPreference = "conversor.api_url";
    private const string LegacyApiKeyStorage = "conversor.api_key";
    private const string FoldersPreference = "conversor.watched_folders";
    private const string ProcessedFilesPreference = "conversor.processed_files";
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(2);
    // Paleta do site GP7 (ver Resources/Styles/Colors.xaml).
    private static readonly Color InkColor = Color.FromArgb("#1E293B");
    private static readonly Color MutedColor = Color.FromArgb("#64748B");
    private static readonly Color SuccessColor = Color.FromArgb("#15803D");
    private static readonly Color ErrorColor = Color.FromArgb("#B91C1C");
    private static readonly Brush StopBrush = new SolidColorBrush(Color.FromArgb("#1E293B"));
    private readonly List<string> _watchedFolders = [];
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _pendingUploads =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _uploadingFiles =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _uploadGate = new(1, 1);
    // API Central ou serviço de conversão fora do ar: um relógio de espera único para todos os arquivos pendentes.
    private readonly EsperaEnvio _espera = new();
    private readonly Dictionary<string, string> _processedFiles = new(StringComparer.OrdinalIgnoreCase);
    // Falhas já contadas no painel (caminho|impressão do arquivo): a nova tentativa do mesmo arquivo não conta de novo.
    private readonly HashSet<string> _countedErrors = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _monitorCancellation;
    private bool _initialized;
    private bool _isMonitoring;

    public MainPage()
    {
        InitializeComponent();
        InitHome();
        Sessao.Atual.PermissaoMudou += OnPermissionChanged;
        Sessao.Atual.SessaoEncerrada += OnSessionEnded;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        RenderSession();
        if (_initialized)
        {
            // Voltou do login (outro usuário ou o mesmo): retoma o monitoramento que a saída parou.
            if (_watchedFolders.Count > 0 && CanSend() && !_isMonitoring)
                StartMonitoring();
            return;
        }

        _initialized = true;
        LoadLogHistory();
        AddLog("App iniciado.");
        LoadWatchedFolders();
        LoadProcessedFiles();
        ForgetLegacyKey();

        RenderWatchedFolders();
        if (_watchedFolders.Count > 0 && CanSend())
        {
            StartMonitoring();
            StatusLabel.Text = "Monitorando: arquivos novos ou alterados são enviados automaticamente.";
        }
        else
            UpdateMonitorStatus();
        // Já configurado: abre no painel Início; senão, nas Configurações.
        SelectTab(_watchedFolders.Count > 0 && CanSend() ? Tab.Home : Tab.Config);
    }

    private void RenderSession()
    {
        var sessao = Sessao.Atual;
        SessionUserLabel.Text = sessao.Usuario?.Nome ?? "";
        SessionRoleLabel.Text = sessao.Permissao?.NivelExibicao ?? "";
        RenderHome();
    }

    private async void OnLogoutClicked(object? sender, EventArgs e)
    {
        if (!await DisplayAlertAsync("Sair", "Ao sair, o Conversor para de monitorar as pastas até alguém entrar de novo.",
                "Sair", "Cancelar"))
            return;
        StopMonitoring();
        AddLog($"Sessão encerrada por {Sessao.Atual.Usuario?.Nome}.");
        await Sessao.Atual.SairAsync();
        await LoginPage.VoltarAsync(null);
    }

    /// <summary>Verificação periódica da API: revogado no Painel DEV, o app para na hora e volta ao login.</summary>
    private async void OnPermissionChanged(PermissaoConversor permissao)
    {
        RenderSession();
        if (permissao.Permitido)
        {
            AddLog($"Nível no Conversor alterado para {permissao.NivelExibicao}.");
            return;
        }
        StopMonitoring();
        AddLog("ERRO: o acesso ao Conversor foi revogado. Monitoramento parado.");
        await LoginPage.VoltarAsync("Seu acesso ao Conversor foi revogado.");
    }

    // Pode vir da thread de um envio (renovação do token falhou): a tela só é mexida na thread principal.
    private void OnSessionEnded(string motivo) => MainThread.BeginInvokeOnMainThread(async () =>
    {
        StopMonitoring();
        AddLog($"ERRO: {motivo} Monitoramento parado.");
        await LoginPage.VoltarAsync(motivo);
    });

    /// <summary>A chave da versão 1.3 não é mais usada (o envio usa o login): sai do cofre e das preferências.</summary>
    private static void ForgetLegacyKey()
    {
        Preferences.Default.Remove(LegacyApiUrlPreference);
        try
        {
            SecureStorage.Default.Remove(LegacyApiKeyStorage);
        }
        catch (Exception)
        {
        }
    }

    private async void OnAddFolderClicked(object? sender, EventArgs e)
    {
        try
        {
            var fullPath = await PickFolderAsync();
            if (fullPath is null)
                return;

            if (_watchedFolders.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
            {
                SetStatus("Essa pasta já está na lista de monitoramento.");
                return;
            }

            AddWatchedFolder(fullPath);
            SetStatus($"Pasta adicionada: {fullPath}");
        }
        catch (UnauthorizedAccessException)
        {
            SetStatus("O Windows não permitiu acessar essa pasta.");
        }
        catch (IOException)
        {
            SetStatus("Não foi possível acessar a pasta selecionada.");
        }
    }

    /// <summary>Seletor de pastas do Windows; null se cancelado ou indisponível.</summary>
    private async Task<string?> PickFolderAsync()
    {
#if WINDOWS
        var mauiWindow = Application.Current?.Windows.FirstOrDefault();
        if (mauiWindow?.Handler?.PlatformView is not Microsoft.UI.Xaml.Window nativeWindow)
        {
            SetStatus("Não foi possível abrir o seletor de pastas do Windows.");
            return null;
        }

        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(nativeWindow);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        var folder = await picker.PickSingleFolderAsync();
        return folder is null ? null : Path.GetFullPath(folder.Path);
#else
        await DisplayAlert("Indisponível", "A seleção de pastas está disponível na versão Windows.", "OK");
        return null;
#endif
    }

    private void AddWatchedFolder(string fullPath)
    {
        _watchedFolders.Add(fullPath);
        SaveWatchedFolders();
        RenderWatchedFolders();
        if (_isMonitoring)
            AddWatcher(fullPath);
        else if (CanSend())
            StartMonitoring();
        else
            UpdateMonitorStatus();
    }

    /// <summary>
    /// Baixa do serviço (GET /modelo-pastas) o zip com uma pasta por base do GP7, LEIA-ME e arquivo-modelo,
    /// e extrai na pasta escolhida. Os modelos começam com "." (IsSupported os ignora), então extrair numa
    /// pasta monitorada não envia nada. Arquivo que já existe não é sobrescrito, exceto os LEIA-ME e
    /// modelos, que são do próprio modelo e voltam atualizados.
    /// </summary>
    private async void OnDownloadTemplateClicked(object? sender, EventArgs e)
    {
        if (!CanSend())
        {
            SetStatus("Entre com um usuário que tenha o Conversor liberado para baixar o modelo de pastas.");
            return;
        }

        string? target;
        try
        {
            target = await PickFolderAsync();
        }
        catch (Exception)
        {
            SetStatus("Não foi possível abrir o seletor de pastas do Windows.");
            return;
        }

        if (target is null)
            return;

        DownloadTemplateButton.IsEnabled = false;
        SetBusy(true);
        SetStatus("Baixando o modelo de pastas...");
        try
        {
            using var response = await ServicoConversor.GetAsync("/modelo-pastas");
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                SetStatus((int)response.StatusCode switch
                {
                    404 => "Este serviço ainda não oferece o modelo de pastas. Atualize o Conversor no servidor.",
                    _ => $"O serviço respondeu {(int)response.StatusCode}: {ReadApiError(body)}"
                });
                return;
            }

            var zip = await response.Content.ReadAsByteArrayAsync();
            var (folders, created, kept) = ExtractTemplate(zip, target);
            SetStatus($"Modelo extraído em {target}: {folders} pastas novas, {created} arquivos-modelo"
                      + (kept > 0 ? $", {kept} arquivos existentes preservados." : "."));

            if (!_watchedFolders.Contains(target, StringComparer.OrdinalIgnoreCase)
                && !_watchedFolders.Any(w => target.StartsWith(w.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                && await DisplayAlertAsync("Modelo de pastas",
                    $"Adicionar {target} à lista de monitoramento? Os modelos não são enviados; só as planilhas que você salvar nas pastas.",
                    "Adicionar", "Agora não"))
            {
                AddWatchedFolder(target);
            }
        }
        catch (TaskCanceledException)
        {
            SetStatus("O serviço não respondeu a tempo ao baixar o modelo de pastas.");
        }
        catch (HttpRequestException)
        {
            SetStatus("Não foi possível alcançar o serviço. Verifique a internet.");
        }
        catch (InvalidDataException)
        {
            SetStatus("O modelo recebido do serviço está corrompido. Tente novamente.");
        }
        catch (UnauthorizedAccessException)
        {
            SetStatus("O Windows não permitiu gravar na pasta escolhida.");
        }
        catch (IOException)
        {
            SetStatus("Não foi possível gravar o modelo na pasta escolhida.");
        }
        finally
        {
            DownloadTemplateButton.IsEnabled = true;
            SetBusy(false);
        }
    }

    private static (int Folders, int Written, int Kept) ExtractTemplate(byte[] zipBytes, string target)
    {
        var root = Path.GetFullPath(target).TrimEnd('\\') + "\\";
        int folders = 0, written = 0, kept = 0;
        using var archive = new ZipArchive(new MemoryStream(zipBytes));
        foreach (var entry in archive.Entries)
        {
            var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
            // Nada fora da pasta escolhida (entrada com "..", caminho absoluto).
            if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                continue;

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destination);
                continue;
            }

            var directory = Path.GetDirectoryName(destination)!;
            if (!Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
                folders++;
            }

            var ours = entry.Name.Equals("LEIA-ME.txt", StringComparison.OrdinalIgnoreCase)
                       || entry.Name.StartsWith(".MODELO - ", StringComparison.Ordinal);
            if (File.Exists(destination) && !ours)
            {
                kept++;
                continue;
            }

            entry.ExtractToFile(destination, overwrite: true);
            if (entry.Name.StartsWith(".MODELO - ", StringComparison.Ordinal))
                written++;
        }

        return (folders, written, kept);
    }

    private void OnMonitorToggleClicked(object? sender, EventArgs e)
    {
        if (_isMonitoring)
        {
            StopMonitoring();
            SetStatus("Monitoramento pausado.");
            return;
        }

        if (_watchedFolders.Count == 0)
        {
            SetStatus("Adicione pelo menos uma pasta para monitorar.");
            return;
        }

        if (!CanSend())
        {
            SetStatus("Entre com um usuário que tenha o Conversor liberado para monitorar.");
            return;
        }

        StartMonitoring();
    }

    private void OnRemoveWatchedFolderClicked(object? sender, EventArgs e)
    {
        if (sender is not Button { CommandParameter: string folder })
            return;

        _watchedFolders.RemoveAll(path => string.Equals(path, folder, StringComparison.OrdinalIgnoreCase));
        SaveWatchedFolders();
        StopMonitoring();
        RenderWatchedFolders();
        if (_watchedFolders.Count > 0 && CanSend())
            StartMonitoring();
        else
            UpdateMonitorStatus();

        SetStatus("Pasta removida da lista de monitoramento.");
    }

    private void StartMonitoring()
    {
        if (_isMonitoring)
            return;
        if (!CanSend())
        {
            UpdateMonitorStatus();
            return;
        }

        _isMonitoring = true;
        _monitorCancellation = new CancellationTokenSource();
        foreach (var folder in _watchedFolders.ToArray())
            AddWatcher(folder);

        UpdateMonitorStatus();
        _ = ScanFoldersAsync(_monitorCancellation.Token);
        _ = RunPeriodicScanAsync(_monitorCancellation.Token);
    }

    private void StopMonitoring()
    {
        if (!_isMonitoring)
            return;

        _isMonitoring = false;
        _monitorCancellation?.Cancel();
        _monitorCancellation?.Dispose();
        _monitorCancellation = null;
        foreach (var watcher in _watchers)
            watcher.Dispose();
        _watchers.Clear();
        foreach (var pending in _pendingUploads.Values)
            pending.Cancel();

        UpdateMonitorStatus();
    }

    private void AddWatcher(string folder)
    {
        if (!Directory.Exists(folder))
        {
            SetMonitorStatus($"Pasta indisponível: {folder}");
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Created += OnFileChanged;
            watcher.Changed += OnFileChanged;
            watcher.Renamed += OnFileRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            _watchers.Add(watcher);
            QueueFilesInFolder(folder);
        }
        catch (IOException)
        {
            SetMonitorStatus($"Não foi possível iniciar o monitoramento de: {folder}");
        }
        catch (UnauthorizedAccessException)
        {
            SetMonitorStatus($"Sem permissão para monitorar: {folder}");
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e) => QueueUpload(e.FullPath);

    private void OnFileRenamed(object sender, RenamedEventArgs e) => QueueUpload(e.FullPath);

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        SetStatus("O monitor de arquivos foi reiniciado; a verificação periódica tentará recuperar alterações.");
    }

    private async Task RunPeriodicScanAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
                await ScanFoldersAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ScanFoldersAsync(CancellationToken cancellationToken)
    {
        foreach (var folder in _watchedFolders.ToArray())
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            QueueFilesInFolder(folder);
            await Task.Yield();
        }
    }

    private void QueueFilesInFolder(string folder)
    {
        if (!Directory.Exists(folder))
            return;

        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                QueueUpload(file);
        }
        catch (IOException)
        {
            SetStatus($"Não foi possível verificar todos os arquivos em: {folder}");
        }
        catch (UnauthorizedAccessException)
        {
            SetStatus($"Sem permissão para ler todos os arquivos em: {folder}");
        }
    }

    private void QueueUpload(string path)
    {
        if (!_isMonitoring || !IsSupported(path) || !File.Exists(path))
            return;

        var cancellation = new CancellationTokenSource();
        _pendingUploads.AddOrUpdate(
            path,
            cancellation,
            (_, previous) =>
            {
                previous.Cancel();
                return cancellation;
            });
        _ = ProcessAfterQuietPeriodAsync(path, cancellation);
    }

    private async Task ProcessAfterQuietPeriodAsync(string path, CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(QuietPeriod, cancellation.Token);
            if (_pendingUploads.TryGetValue(path, out var current)
                && ReferenceEquals(current, cancellation)
                && _uploadingFiles.TryAdd(path, 0))
            {
                try
                {
                    // Fora do ar (API Central ou serviço): o arquivo fica pendente e é reenviado depois de uma
                    // espera crescente (2 s, 4 s... até 60 s), sem desistir, até gravar, mudar ou o monitoramento
                    // parar. Nada se perde se o app fechar: o que não foi gravado não entra em _processedFiles e a
                    // varredura da abertura o envia de novo.
                    while (await UploadIfChangedAsync(path, cancellation.Token))
                        await _espera.AguardarAsync(cancellation.Token);
                }
                finally
                {
                    _uploadingFiles.TryRemove(path, out _);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (_pendingUploads.TryGetValue(path, out var current)
                && ReferenceEquals(current, cancellation))
            {
                _pendingUploads.TryRemove(path, out _);
            }
            cancellation.Dispose();
        }
    }

    /// <summary>
    /// Envia o arquivo se ele mudou. Devolve true quando o envio ficou PENDENTE porque a API Central ou o serviço
    /// estão fora do ar (sem conexão, tempo esgotado, 5xx, ocupado): quem chamou espera e tenta de novo.
    /// </summary>
    private async Task<bool> UploadIfChangedAsync(string path, CancellationToken cancellationToken)
    {
        await _uploadGate.WaitAsync(cancellationToken);
        string? fingerprint = null;
        try
        {
            if (!Sessao.Atual.Liberado)
                return false;

            var fileInfo = new FileInfo(path);
            if (!fileInfo.Exists || fileInfo.Length == 0 || fileInfo.Length > MaxFileSize)
                return false;

            fingerprint = $"{fileInfo.Length}:{fileInfo.LastWriteTimeUtc.Ticks}";
            if (_processedFiles.TryGetValue(path, out var previousFingerprint)
                && previousFingerprint == fingerprint)
            {
                return false;
            }

            // Outro arquivo acabou de encontrar a API fora: espera a mesma vez, sem gastar um pedido.
            if (_espera.EmEspera)
                return true;

            SetStatus($"Enviando {fileInfo.Name}...");
            SetBusy(true);
            await using var fileStream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var memoryStream = new MemoryStream();
            await fileStream.CopyToAsync(memoryStream, cancellationToken);
            if (memoryStream.Length == 0 || memoryStream.Length > MaxFileSize)
                return false;

            var destinationGroup = Path.GetFileName(Path.GetDirectoryName(path));
            if (string.IsNullOrWhiteSpace(destinationGroup))
                destinationGroup = Path.GetFileNameWithoutExtension(path);

            var payload = new IngestRequest(
                fileInfo.Name,
                destinationGroup,
                Convert.ToBase64String(memoryStream.ToArray()));
            using var response = await ServicoConversor.EnviarArquivoAsync(() => JsonContent.Create(payload), cancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var reason = ReadApiError(responseBody);
                // 5xx, 408, 409 (outro arquivo gravando) e 429: passageiro. O arquivo fica pendente e volta
                // sozinho com espera crescente (respeitando o Retry-After do serviço).
                if (statusCode is 408 or 409 or 429 or >= 500)
                {
                    var unavailable = statusCode is 502 or 503 or 504;
                    CountError(path, fingerprint, unavailable ? "API Central indisponível" : $"serviço ocupado ({statusCode})");
                    WaitForApi(fileInfo.Name, unavailable
                            ? "API Central indisponível — aguardando para reenviar"
                            : $"O serviço respondeu {statusCode} ({reason}) — aguardando para reenviar",
                        response.Headers.RetryAfter?.Delta);
                    return true;
                }

                // 413/422: o problema é o próprio arquivo (corrompido, formato inválido, grande demais).
                // Reenviar o mesmo conteúdo a cada minuto não adianta: só tenta de novo quando ele mudar.
                // 401, 403 e 404 são do login/permissão e são tentados de novo na varredura seguinte (1 minuto).
                var permanent = statusCode is 413 or 422;
                if (permanent)
                {
                    _processedFiles[path] = fingerprint;
                    SaveProcessedFiles();
                }

                SetStatus($"Falha ao gravar {fileInfo.Name} ({statusCode}): {reason}"
                    + (permanent ? " Será enviado de novo quando o arquivo for alterado." : " Nova tentativa em instantes."));
                CountError(path, fingerprint, $"recusado pelo serviço ({statusCode})");
                return false;
            }

            using var document = JsonDocument.Parse(responseBody);
            var root = document.RootElement;
            var table = root.GetProperty("tabela_destino").GetString() ?? "(não informada)";
            var rowCount = root.GetProperty("linhas_processadas").ToString();
            _processedFiles[path] = fingerprint;
            SaveProcessedFiles();
            _countedErrors.RemoveWhere(k => k.StartsWith(path + "|", StringComparison.OrdinalIgnoreCase));
            if (_espera.RegistrarSucesso())
            {
                AddLog("Conexão restabelecida: enviando os arquivos que estavam pendentes.");
                MainThread.BeginInvokeOnMainThread(UpdateMonitorStatus);
            }
            Estatisticas.Atual.RegistrarGravado(fileInfo.Name, table, rowCount);
            SetStatus($"{fileInfo.Name}: {rowCount} linhas gravadas em {table}.");
            MainThread.BeginInvokeOnMainThread(() =>
            {
                if (TablesTab.IsVisible)
                    _ = LoadTablesAsync();
            });
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            CountError(path, fingerprint, "tempo limite do envio");
            WaitForApi(Path.GetFileName(path), "O serviço não respondeu a tempo — aguardando para reenviar", null);
            return true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (HttpRequestException)
        {
            CountError(path, fingerprint, "sem conexão com o serviço");
            WaitForApi(Path.GetFileName(path), "Sem conexão com o serviço de conversão — aguardando para reenviar", null);
            return true;
        }
        catch (IOException)
        {
            SetStatus($"Não foi possível ler {Path.GetFileName(path)}; será tentado novamente.");
            CountError(path, fingerprint, "arquivo não pôde ser lido");
        }
        catch (JsonException)
        {
            SetStatus("A API respondeu em um formato inesperado. Consulte os logs do serviço.");
            CountError(path, fingerprint, "resposta inesperada do serviço");
        }
        catch (InvalidOperationException)
        {
            SetStatus("A API respondeu em um formato inesperado. Consulte os logs do serviço.");
            CountError(path, fingerprint, "resposta inesperada do serviço");
        }
        finally
        {
            SetBusy(false);
            _uploadGate.Release();
        }
        return false;
    }

    /// <summary>Registra a falha passageira, agenda a próxima tentativa e mostra na tela que está aguardando.</summary>
    private void WaitForApi(string fileName, string message, TimeSpan? retryAfter)
    {
        var first = _espera.Falhas == 0;
        var delay = _espera.RegistrarFalha(retryAfter);
        var pending = Math.Max(1, _uploadingFiles.Count);
        SetStatus($"{message}: {fileName}" + (pending > 1 ? $" e mais {pending - 1} arquivo(s)" : "")
                  + $". Nova tentativa em {Math.Ceiling(delay.TotalSeconds):0} s.");
        if (first)
            MainThread.BeginInvokeOnMainThread(UpdateMonitorStatus);
    }

    /// <summary>Conta a falha no painel Início uma vez por versão do arquivo (as novas tentativas não somam).</summary>
    private void CountError(string path, string? fingerprint, string reason)
    {
        if (_countedErrors.Add($"{path}|{fingerprint}"))
            Estatisticas.Atual.RegistrarErro(Path.GetFileName(path), reason);
    }

    private void LoadWatchedFolders()
    {
        var json = Preferences.Default.Get(FoldersPreference, "[]");
        try
        {
            _watchedFolders.AddRange(
                JsonSerializer.Deserialize<List<string>>(json)?
                    .Where(Directory.Exists)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                ?? []);
        }
        catch (JsonException)
        {
            SetStatus("A lista de pastas salva não pôde ser lida. Adicione as pastas novamente.");
        }
    }

    private void SaveWatchedFolders() =>
        Preferences.Default.Set(FoldersPreference, JsonSerializer.Serialize(_watchedFolders));

    private void LoadProcessedFiles()
    {
        var json = Preferences.Default.Get(ProcessedFilesPreference, "{}");
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (saved is not null)
            {
                foreach (var entry in saved)
                    _processedFiles[entry.Key] = entry.Value;
            }
        }
        catch (JsonException)
        {
            SetStatus("O histórico local de arquivos não pôde ser lido; os arquivos poderão ser enviados novamente.");
        }
    }

    private void SaveProcessedFiles() =>
        Preferences.Default.Set(ProcessedFilesPreference, JsonSerializer.Serialize(_processedFiles));

    private void RenderWatchedFolders()
    {
        WatchedFoldersLayout.Children.Clear();
        if (_watchedFolders.Count == 0)
        {
            WatchedFoldersLayout.Children.Add(new Label
            {
                Text = "Nenhuma pasta selecionada.",
                FontFamily = "SoraRegular",
                FontSize = 13,
                TextColor = MutedColor
            });
            return;
        }

        foreach (var folder in _watchedFolders)
        {
            var row = new Grid
            {
                Padding = new Thickness(14, 8),
                BackgroundColor = Color.FromArgb("#F6F9FE"),
                ColumnDefinitions =
                {
                    new ColumnDefinition(GridLength.Star),
                    new ColumnDefinition(GridLength.Auto)
                },
                ColumnSpacing = 10
            };
            row.Add(new Label
            {
                Text = folder,
                FontFamily = "SoraRegular",
                FontSize = 12,
                TextColor = InkColor,
                VerticalTextAlignment = TextAlignment.Center,
                LineBreakMode = LineBreakMode.MiddleTruncation
            });

            var removeButton = new Button
            {
                Text = "Remover",
                CommandParameter = folder,
                Padding = new Thickness(12, 6),
                FontSize = 12,
                FontFamily = "SoraSemiBold",
                BackgroundColor = Color.FromArgb("#FEF2F2"),
                TextColor = ErrorColor,
                CornerRadius = 8
            };
            removeButton.Clicked += OnRemoveWatchedFolderClicked;
            row.Add(removeButton, 1);
            WatchedFoldersLayout.Children.Add(new Border
            {
                Content = row,
                Padding = 0,
                Stroke = Color.FromArgb("#E2E8F0"),
                StrokeThickness = 1,
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 10 }
            });
        }
    }

    // Sem login com o Conversor liberado pela API Central, nada é monitorado nem enviado.
    private static bool CanSend() => Sessao.Atual.Liberado;

    private void UpdateMonitorStatus()
    {
        if (_isMonitoring && _espera.Falhas > 0)
        {
            MonitorToggleButton.Text = "Parar monitoramento";
            MonitorToggleButton.Background = StopBrush;
            HeaderStatusLabel.Text = "Aguardando API";
            HeaderStatusPill.BackgroundColor = Color.FromArgb("#F59E0B");
            SetMonitorStatus("API Central indisponível — aguardando para reenviar. Os arquivos ficam pendentes e "
                             + "são enviados assim que a conexão voltar.");
        }
        else if (_isMonitoring)
        {
            MonitorToggleButton.Text = "Parar monitoramento";
            MonitorToggleButton.Background = StopBrush;
            HeaderStatusLabel.Text = "Monitorando";
            HeaderStatusPill.BackgroundColor = Color.FromArgb("#22C55E");
            SetMonitorStatus($"Monitorando {_watchedFolders.Count} pasta(s), incluindo subpastas.");
        }
        else
        {
            MonitorToggleButton.Text = "Iniciar monitoramento";
            if (Application.Current?.Resources.TryGetValue("GradBtn", out var gradient) == true && gradient is Brush brush)
                MonitorToggleButton.Background = brush;
            HeaderStatusLabel.Text = "Pausado";
            HeaderStatusPill.BackgroundColor = Color.FromArgb("#26FFFFFF");
            SetMonitorStatus("Monitoramento pausado.");
        }
#if WINDOWS
        WinUI.TrayIcon.SetTooltip(!_isMonitoring ? "pausado"
            : _espera.Falhas > 0 ? "aguardando a API Central"
            : $"monitorando {_watchedFolders.Count} pasta(s)");
#endif
        RenderHome();
    }

    private void SetMonitorStatus(string message)
    {
        AddLog(message);
        MainThread.BeginInvokeOnMainThread(() => MonitorStatusLabel.Text = message);
    }

    private void SetStatus(string message)
    {
        AddLog(message);
        MainThread.BeginInvokeOnMainThread(() => StatusLabel.Text = message);
    }

    private void SetBusy(bool busy) =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            BusyIndicator.IsVisible = busy;
            BusyIndicator.IsRunning = busy;
        });

    private static bool IsSupported(string path)
    {
        var name = Path.GetFileName(path);
        // "~$planilha.xlsx" é o arquivo de bloqueio que o Excel cria enquanto a planilha está aberta;
        // ".~lock" é o do LibreOffice. Não são dados e o servidor sempre os recusaria.
        if (name.StartsWith("~$", StringComparison.Ordinal)
            || name.StartsWith(".", StringComparison.Ordinal))
            return false;

        return new[] { ".csv", ".xlsx", ".xls", ".xlsm", ".xlsb" }
            .Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase);
    }

    private static string ReadApiError(string responseBody)
    {
        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.TryGetProperty("detail", out var detail)
                && detail.ValueKind == JsonValueKind.String)
            {
                return detail.GetString() ?? "Falha informada pela API.";
            }
        }
        catch (JsonException)
        {
            return "Falha informada pela API.";
        }

        return "Falha informada pela API.";
    }

    private sealed record IngestRequest(
        [property: JsonPropertyName("nome_arquivo")] string FileName,
        [property: JsonPropertyName("pasta_destino")] string DestinationGroup,
        [property: JsonPropertyName("conteudo_base64")] string ContentBase64);
}
