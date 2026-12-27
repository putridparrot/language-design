using System.ComponentModel;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Piper.Runtime;

namespace Piper.Web;

/// <summary>
/// What an <c>endpoints</c> block says of one of its endpoints, kept with it for what describes them as the app runs (a
/// server's <c>mcp</c>): its group, its name (<c>get Lot "/lots/{id:int}"</c>) and its <c>///</c> comment.
/// </summary>
public sealed class PiperEndpointSource(string group, string? name, string? description, Type? api)
{
    public string Group { get; } = group;

    public string? Name { get; } = name;

    public string? Description { get; } = description;

    /// <summary>
    /// Its name and description, with those it doesn't have taken from the <c>api</c>'s call that it answers, which is the one
    /// with its method and route.
    /// </summary>
    internal (string? Name, string? Description) Described(string method, string route)
    {
        if (api is null || Name is not null && Description is not null)
            return (Name, Description);
        var call = api.GetMethods().FirstOrDefault(m => m.GetCustomAttribute<ApiCallAttribute>() is { } sent && sent.Method == method && Shape(sent.Route) == Shape(route));
        return (Name ?? call?.Name, Description ?? call?.GetCustomAttribute<DescriptionAttribute>()?.Description);
    }

    /// <summary>A route without its values' names and constraints: those with the same shape match the same requests.</summary>
    private static string Shape(string route) =>
        Regex.Replace("/" + route.Replace("//", "/").Trim('/'), @"\{[^}]*\}", "{}").ToLowerInvariant();
}

/// <summary>What the web plugin's <c>endpoints</c> calls to say what each one is.</summary>
public static class PiperEndpoints
{
    public static TBuilder From<TBuilder>(TBuilder endpoint, string group, string? name, string? description) where TBuilder : IEndpointConventionBuilder =>
        endpoint.WithMetadata(new PiperEndpointSource(group, name, description, null));

    /// <summary>An endpoint of a group that answers an api, <c>endpoints Api: TrackerApi</c>.</summary>
    public static TBuilder From<TBuilder>(TBuilder endpoint, string group, string? name, string? description, Type api) where TBuilder : IEndpointConventionBuilder =>
        endpoint.WithMetadata(new PiperEndpointSource(group, name, description, api));
}
