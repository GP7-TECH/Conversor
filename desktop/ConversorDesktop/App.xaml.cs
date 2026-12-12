using Microsoft.Extensions.DependencyInjection;

namespace ConversorDesktop;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();
		// A tela usa a paleta clara do site GP7; o tema escuro do Windows não a inverte.
		UserAppTheme = AppTheme.Light;
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		return new Window(new AppShell())
		{
			Title = "Conversor GP7",
			Width = 980,
			Height = 860,
			MinimumWidth = 560,
			MinimumHeight = 560
		};
	}
}