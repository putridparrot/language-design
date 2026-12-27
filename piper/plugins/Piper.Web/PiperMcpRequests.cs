using System.Diagnostics;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Piper.Web;

/// <summary>What a tool's request was answered with.</summary>
internal sealed record PiperMcpAnswer(int Status, IHeaderDictionary Headers, byte[] Body);

/// <summary>
/// Sends a tool call through the app as the HTTP request it stands for, without leaving the process: through the whole
/// pipeline, from its start, so whatever a request from outside meets (signing in, policies, constraints, idempotency),
/// this does too, and there's no second copy of the rules.
/// </summary>
internal sealed class PiperMcpRequests : IStartupFilter
{
    private RequestDelegate? _pipeline;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(rest => _pipeline = rest);
        next(app);
    };

    /// <summary>
    /// What isn't passed on: what's said of the MCP request itself, its body and the answer it wants. What a proxy says of the
    /// caller has been read by now, where it's believed, and is passed on as the request's scheme, host and address.
    /// </summary>
    private static readonly HashSet<string> Its = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept", "Accept-Encoding", "Connection", "Expect", "Forwarded", PiperIdempotency.Header, "Keep-Alive", "Last-Event-ID", "Origin", "Range", "TE",
        "Trailer", "Transfer-Encoding", "Upgrade",
    };

    private static readonly string[] ItsPrefixes = ["Content-", "If-", "Mcp-", "X-Forwarded-", "X-Original-"];

    public static bool IsPassedOn(string header) =>
        !header.StartsWith(':') && !Its.Contains(header) && !ItsPrefixes.Any(p => header.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Sends a request made for <paramref name="tool"/>, as the caller of <paramref name="outer"/>. It's stopped if it's routed
    /// to any endpoint but the tool's (<see cref="PiperMcp.Guard"/>).
    /// </summary>
    public async Task<PiperMcpAnswer> SendAsync(
        HttpContext outer, PiperEndpointSource tool, string method, string path, QueryString query, IReadOnlyList<(string Name, string Value)> headers, string? json)
    {
        var pipeline = _pipeline ?? throw new InvalidOperationException("The app hasn't started.");
        var body = json is null ? null : Encoding.UTF8.GetBytes(json);

        var request = new HttpRequestFeature
        {
            Method = method,
            Scheme = outer.Request.Scheme,
            Protocol = outer.Request.Protocol,
            Path = path,
            QueryString = query.Value ?? "",
            RawTarget = path + query.Value,
            Body = body is null ? Stream.Null : new MemoryStream(body),
        };
        foreach (var (name, values) in outer.Request.Headers)
        {
            if (IsPassedOn(name))
                request.Headers[name] = values;
        }
        foreach (var (name, value) in headers)
            request.Headers[name] = value;
        request.Headers.Accept = "application/json";
        if (body is not null)
        {
            request.Headers.ContentType = "application/json";
            request.Headers.ContentLength = body.Length;
        }

        var response = new Response();
        using var written = new MemoryStream();
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(request);
        features.Set<IHttpRequestBodyDetectionFeature>(new BodyDetection(body is not null));
        features.Set<IHttpResponseFeature>(response);
        features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(written));
        features.Set<IHttpRequestLifetimeFeature>(new HttpRequestLifetimeFeature { RequestAborted = outer.RequestAborted });
        features.Set<IHttpRequestIdentifierFeature>(new HttpRequestIdentifierFeature { TraceIdentifier = outer.TraceIdentifier });
        var connection = outer.Connection;
        features.Set<IHttpConnectionFeature>(new HttpConnectionFeature
        {
            ConnectionId = connection.Id,
            LocalIpAddress = connection.LocalIpAddress,
            LocalPort = connection.LocalPort,
            RemoteIpAddress = connection.RemoteIpAddress,
            RemotePort = connection.RemotePort,
        });
        // A client signed in by its certificate.
        if (outer.Features.Get<ITlsConnectionFeature>() is { } tls)
            features.Set(tls);
        features.Set(new ToolRequest(tool));

        // In a flow of its own, as a request from outside is: making a context takes the current one from
        // IHttpContextAccessor, for whatever shares its flow, and the MCP request isn't finished with it.
        var activity = Activity.Current;
        var factory = outer.RequestServices.GetRequiredService<IHttpContextFactory>();
        Task running;
        using (ExecutionContext.SuppressFlow())
            running = Task.Run(RunAsync, CancellationToken.None);
        await running;
        return new PiperMcpAnswer(response.StatusCode, response.Headers, written.ToArray());

        async Task RunAsync()
        {
            Activity.Current = activity;
            var context = factory.Create(features);
            try
            {
                await pipeline(context);
                await response.StartingAsync();
                await context.Response.BodyWriter.FlushAsync();
            }
            catch (BadHttpRequestException bad)
            {
                // As Kestrel answers it: the status the app meant to give.
                response.StatusCode = bad.StatusCode;
                response.Headers.Clear();
                written.SetLength(0);
            }
            finally
            {
                // The request's services are among what's disposed as it completes.
                await response.CompletedAsync();
                factory.Dispose(context);
            }
        }
    }

    /// <summary>On a tool's request, whose tool it's for.</summary>
    public sealed record ToolRequest(PiperEndpointSource Tool);

    private sealed class BodyDetection(bool canHaveBody) : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody { get; } = canHaveBody;
    }

    /// <summary>A response kept in memory, so never started, with the callbacks a server would run.</summary>
    private sealed class Response : HttpResponseFeature
    {
        private readonly Stack<(Func<object, Task> Callback, object State)> _starting = new();
        private readonly Stack<(Func<object, Task> Callback, object State)> _completed = new();

        public override void OnStarting(Func<object, Task> callback, object state) => _starting.Push((callback, state));

        public override void OnCompleted(Func<object, Task> callback, object state) => _completed.Push((callback, state));

        public Task StartingAsync() => RunAsync(_starting);

        public Task CompletedAsync() => RunAsync(_completed);

        private static async Task RunAsync(Stack<(Func<object, Task> Callback, object State)> callbacks)
        {
            while (callbacks.TryPop(out var next))
                await next.Callback(next.State);
        }
    }
}
