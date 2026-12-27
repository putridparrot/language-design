using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

namespace Piper.Web;

/// <summary>
/// Rate limits with a count for each caller, rather than one that everyone shares: <c>ratelimit "api" fixed 100 per minute
/// per user;</c>, or <c>per address</c>. .NET forgets a caller's count once it's full again, so there isn't one kept for everyone ever seen.
/// </summary>
public static class PiperRateLimits
{
    /// <summary><c>fixed 100 per minute per user</c>.</summary>
    /// <param name="perUser">Whether each signed-in user has their own (<see cref="User"/>), or each address (<see cref="Address"/>).</param>
    public static void Fixed(RateLimiterOptions options, string policy, bool perUser, int permits, TimeSpan window) =>
        options.AddPolicy(policy, context => RateLimitPartition.GetFixedWindowLimiter(Caller(context, perUser),
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window }));

    /// <summary><c>sliding 20 per 10 seconds segments 5 per user</c>.</summary>
    public static void Sliding(RateLimiterOptions options, string policy, bool perUser, int permits, TimeSpan window, int segments) =>
        options.AddPolicy(policy, context => RateLimitPartition.GetSlidingWindowLimiter(Caller(context, perUser),
            _ => new SlidingWindowRateLimiterOptions { PermitLimit = permits, Window = window, SegmentsPerWindow = segments }));

    /// <summary><c>bucket 50 refill 10 per second per user</c>.</summary>
    public static void Bucket(RateLimiterOptions options, string policy, bool perUser, int tokens, int refill, TimeSpan period) =>
        options.AddPolicy(policy, context => RateLimitPartition.GetTokenBucketLimiter(Caller(context, perUser),
            _ => new TokenBucketRateLimiterOptions { TokenLimit = tokens, TokensPerPeriod = refill, ReplenishmentPeriod = period }));

    /// <summary><c>concurrent 2 per user</c>.</summary>
    public static void Concurrent(RateLimiterOptions options, string policy, bool perUser, int permits) =>
        options.AddPolicy(policy, context => RateLimitPartition.GetConcurrencyLimiter(Caller(context, perUser),
            _ => new ConcurrencyLimiterOptions { PermitLimit = permits }));

    // Marked with which it is, so that nobody can be named as an address is.
    private static string Caller(HttpContext context, bool perUser) =>
        perUser && User(context.User) is { } user ? "user " + user : "address " + Address(context.Connection.RemoteIpAddress);

    /// <summary>
    /// Who's signed in: their id (.NET's name identifier, or a token's <c>sub</c>), or their name where they have none, as names
    /// needn't be unique. Null if nobody is, or nothing says who.
    /// </summary>
    private static string? User(ClaimsPrincipal user) =>
        user.Identity is not { IsAuthenticated: true } identity ? null
        : user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub") ?? identity.Name;

    /// <summary>
    /// The client's address; for IPv6 the /64 network it's in, as one client commonly has all of one, and could have a count
    /// for each address.
    /// </summary>
    private static string Address(IPAddress? address)
    {
        if (address is null)
            return "";
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}
