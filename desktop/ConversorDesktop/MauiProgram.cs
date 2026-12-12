using Microsoft.Extensions.Logging;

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

#if DEBUG
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}
}
