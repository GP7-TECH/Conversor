using Microsoft.Extensions.Logging;
using Microsoft.Maui.LifecycleEvents;

namespace ConversorDesktop;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				// Sora: a mesma fonte do site GP7.
				fonts.AddFont("Sora-Regular.ttf", "SoraRegular");
				fonts.AddFont("Sora-SemiBold.ttf", "SoraSemiBold");
				fonts.AddFont("Sora-Bold.ttf", "SoraBold");
			});

#if WINDOWS
		// Bandeja do Windows: fechar a janela só esconde; "--segundo-plano" (início com o Windows) abre escondido.
		builder.ConfigureLifecycleEvents(events => events.AddWindows(windows => windows.OnWindowCreated(window =>
			ConversorDesktop.WinUI.TrayIcon.Attach(window,
				Environment.GetCommandLineArgs().Contains("--segundo-plano", StringComparer.OrdinalIgnoreCase)))));
#endif

#if DEBUG
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}
}
