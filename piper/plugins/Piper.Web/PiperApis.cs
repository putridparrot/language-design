using System.Reflection;
using Piper.Runtime;

namespace Piper.Web;

/// <summary>What the web plugin's <c>endpoints Name: Api</c> needs of the api they answer, as the app starts.</summary>
public static class PiperApis
{
    /// <summary>
    /// The OpenAPI tag of endpoints answering <typeparamref name="TApi"/>: its api and version (<c>TrackerApi v1</c>) when
    /// it's one version of an api (<see cref="ApiVersionAttribute"/>), so each version is a group of its own; otherwise
    /// <paramref name="otherwise"/>, the endpoints' own name.
    /// </summary>
    public static string Tag<TApi>(string otherwise) =>
        typeof(TApi).GetCustomAttribute<ApiVersionAttribute>() is { } version ? $"{version.Api} v{version.Version}" : otherwise;
}
