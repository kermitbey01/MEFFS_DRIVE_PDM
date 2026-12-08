using System.Reflection;

namespace PdmBridge.Core
{
    /// <summary>Kullanıcıya görünen uygulama sürümü (Directory.Build.props → AppDisplayVersion, ör. "Dec26").</summary>
    public static class AppVersion
    {
        public static string Display { get; } =
            typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(AppVersion).Assembly.GetName().Version?.ToString()
            ?? string.Empty;
    }
}
