using System.Reflection;

namespace NexoraAI;

/// <summary>Versión de la app (definida una sola vez en NexoraAI.csproj → &lt;Version&gt;).</summary>
public static class AppInfo
{
    public static string Version { get; } =
        (typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0];

    public static string DisplayVersion => "v" + Version;
}
