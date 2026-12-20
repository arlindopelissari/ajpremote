using System.Reflection;

namespace Ajp.Remote.Client;

/// <summary>Version shown to the user, e.g. "versão 0.13.0 (1a2b3c4)": the number plus the short Git commit.</summary>
internal static class AppVersion
{
    public static string Display { get; } = Format(
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static string Format(string? informational)
    {
        if (string.IsNullOrWhiteSpace(informational))
        {
            return "versão desconhecida";
        }

        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        if (plus < 0)
        {
            return $"versão {informational}";
        }

        var commit = informational[(plus + 1)..];
        return $"versão {informational[..plus]} ({commit[..Math.Min(7, commit.Length)]})";
    }
}
