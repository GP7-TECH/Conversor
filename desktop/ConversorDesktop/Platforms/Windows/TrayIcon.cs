using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;

namespace ConversorDesktop.WinUI;

/// <summary>
/// Ícone na área de notificação do Windows. Fechar a janela só a esconde: o monitoramento continua
/// em segundo plano até o usuário escolher "Sair" no menu do ícone. Usa Shell_NotifyIcon direto
/// (sem pacote extra) e recebe as mensagens do ícone pela própria janela principal (subclass).
/// </summary>
internal static class TrayIcon
{
    private const string Title = "Conversor GP7";
    private const int IconId = 1;
    private const uint WmTray = 0x8000 + 1; // WM_APP + 1
    private const uint WmLButtonUp = 0x0202, WmLButtonDblClk = 0x0203, WmRButtonUp = 0x0205;
    private const int CmdOpen = 1, CmdExit = 2;

    private static readonly uint WmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    public static readonly uint WmShowRequest = RegisterWindowMessageW("ConversorGP7.Mostrar");

    private static IntPtr _hwnd;
    private static IntPtr _icon;
    private static AppWindow? _appWindow;
    private static SubclassProc? _proc; // referência mantida: o Windows chama esse delegate
    private static string _tooltip = Title;
    private static bool _hintShown;
    private static bool _keepVisible; // o login pediu atenção: não esconder na partida em segundo plano

    /// <summary>True depois de "Sair": a janela pode fechar de verdade.</summary>
    public static bool Exiting { get; private set; }

    public static void Attach(Microsoft.UI.Xaml.Window window, bool startHidden)
    {
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var appWindow = _appWindow = window.AppWindow;
        _icon = LoadAppIcon();
        _proc = WndProc;
        SetWindowSubclass(_hwnd, _proc, 1, 0);
        AddIcon();

        appWindow.Closing += (sender, args) =>
        {
            if (Exiting)
                return;
            args.Cancel = true;
            sender.Hide();
            if (!_hintShown)
            {
                _hintShown = true;
                ShowBalloon("O Conversor continua monitorando as pastas em segundo plano. "
                            + "Para encerrar, clique com o botão direito neste ícone e escolha Sair.");
            }
        };

        if (startHidden)
        {
            // Esconde na primeira ativação: a página já carregou e o monitoramento já começou.
            void HideOnce(object sender, Microsoft.UI.Xaml.WindowActivatedEventArgs e)
            {
                window.Activated -= HideOnce;
                if (!_keepVisible)
                    appWindow.Hide();
            }
            window.Activated += HideOnce;
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => RemoveIcon();
    }

    /// <summary>Mostra a janela (se estava escondida na bandeja) com um aviso: o usuário precisa entrar ou pedir acesso.</summary>
    public static void MostrarComAviso(string texto)
    {
        _keepVisible = true;
        if (_appWindow is null || _appWindow.IsVisible)
            return;
        ShowBalloon(texto);
        ShowWindow();
    }

    public static void SetTooltip(string status)
    {
        _tooltip = $"{Title} — {status}";
        if (_hwnd == IntPtr.Zero)
            return;
        var data = NewData(NifTip | NifShowTip);
        Shell_NotifyIconW(NimModify, ref data);
    }

    private static void ShowWindow()
    {
        if (_appWindow is null)
            return;
        _appWindow.Show();
        if (_appWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        SetForegroundWindow(_hwnd);
    }

    private static void Exit()
    {
        Exiting = true;
        RemoveIcon();
        Microsoft.Maui.Controls.Application.Current?.Quit();
    }

    private static IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data)
    {
        if (msg == WmTray)
        {
            switch ((uint)lParam.ToInt64() & 0xFFFF)
            {
                case WmLButtonUp:
                case WmLButtonDblClk:
                    ShowWindow();
                    break;
                case WmRButtonUp:
                    ShowMenu();
                    break;
            }
            return IntPtr.Zero;
        }
        if (msg == WmShowRequest)
        {
            ShowWindow();
            return IntPtr.Zero;
        }
        if (msg == WmTaskbarCreated)
            AddIcon(); // o Explorer reiniciou e perdeu os ícones
        return DefSubclassProc(hWnd, msg, wParam, lParam);
    }

    private static void ShowMenu()
    {
        var menu = CreatePopupMenu();
        AppendMenuW(menu, 0, CmdOpen, "Abrir o Conversor GP7");
        AppendMenuW(menu, 0x800, 0, null); // separador
        AppendMenuW(menu, 0, CmdExit, "Sair (parar o monitoramento)");
        GetCursorPos(out var pt);
        SetForegroundWindow(_hwnd); // sem isso o menu não fecha ao clicar fora
        var cmd = TrackPopupMenu(menu, 0x0100 | 0x0002, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
        DestroyMenu(menu);
        if (cmd == CmdOpen)
            ShowWindow();
        else if (cmd == CmdExit)
            Exit();
    }

    private static void AddIcon()
    {
        var data = NewData(NifMessage | NifIcon | NifTip | NifShowTip);
        Shell_NotifyIconW(NimAdd, ref data);
    }

    private static void RemoveIcon()
    {
        if (_hwnd == IntPtr.Zero)
            return;
        var data = NewData(0);
        Shell_NotifyIconW(NimDelete, ref data);
    }

    private static void ShowBalloon(string text)
    {
        var data = NewData(NifInfo);
        data.szInfo = text;
        data.szInfoTitle = Title;
        data.dwInfoFlags = 0x1; // NIIF_INFO
        Shell_NotifyIconW(NimModify, ref data);
    }

    private static NotifyIconData NewData(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwnd,
        uID = IconId,
        uFlags = flags,
        uCallbackMessage = (int)WmTray,
        hIcon = _icon,
        szTip = _tooltip.Length > 127 ? _tooltip[..127] : _tooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private static IntPtr LoadAppIcon()
    {
        var exe = Environment.ProcessPath;
        if (exe is not null)
        {
            var icon = ExtractIconW(GetModuleHandleW(null), exe, 0);
            if (icon.ToInt64() > 1)
                return icon;
        }
        return LoadIconW(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION
    }

    private const int NimAdd = 0, NimModify = 1, NimDelete = 2;
    private const int NifMessage = 0x1, NifIcon = 0x2, NifTip = 0x4, NifInfo = 0x10, NifShowTip = 0x80;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, UIntPtr data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(int message, ref NotifyIconData data);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string exeFileName, uint iconIndex);
    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);
    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, uint flags, int x, int y, int reserved, IntPtr hWnd, IntPtr rect);
    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr name);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);
}

/// <summary>Uma instância só: a segunda pede para a primeira mostrar a janela e sai.</summary>
internal static class SingleInstance
{
    private static Mutex? _mutex;

    public static bool TryAcquire()
    {
        _mutex = new Mutex(true, @"Local\ConversorGP7.Instancia", out var created);
        return created;
    }

    public static void SignalFirst() =>
        PostMessageW((IntPtr)0xFFFF, TrayIcon.WmShowRequest, IntPtr.Zero, IntPtr.Zero); // HWND_BROADCAST

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
