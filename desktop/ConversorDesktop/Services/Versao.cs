using System.Reflection;

namespace ConversorDesktop.Services;

/// <summary>Versão instalada, a do ApplicationDisplayVersion do .csproj (no app sem pacote o AppInfo devolve 1.0.0.1).</summary>
public static class Versao
{
    public static string Atual { get; } =
        (Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
         ?? AppInfo.Current.VersionString).Split('+')[0];
}
