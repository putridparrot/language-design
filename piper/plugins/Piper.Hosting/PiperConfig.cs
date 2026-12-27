using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Piper.Runtime;

namespace Piper.Hosting;

/// <summary>What a <c>config Smtp;</c> clause registers for settings that change while the program runs.</summary>
public static class PiperConfig
{
    /// <summary>
    /// Registers <c>IOptionsMonitor&lt;Smtp&gt;</c>, the settings as they are now, and <c>IOptionsSnapshot&lt;Smtp&gt;</c>, those of a
    /// scope (a request), the same all through it. Both read the configuration again when a source says it has changed, as
    /// appsettings.json does when it's saved.
    /// </summary>
    /// <param name="started">The settings it started with.</param>
    /// <param name="read">Reads them, throwing with every problem: <c>SmtpFrom</c>.</param>
    public static void Reload<T>(IHostApplicationBuilder builder, T started, Func<IConfiguration, T> read) where T : class
    {
        builder.Services.AddSingleton<IOptionsMonitor<T>>(services =>
            new ConfigMonitor<T>(services.GetRequiredService<IConfiguration>(), started, read, services.GetService<ILoggerFactory>()?.CreateLogger("Piper.Configuration")));
        builder.Services.AddScoped<IOptionsSnapshot<T>>(services => new ConfigSnapshot<T>(services.GetRequiredService<IOptionsMonitor<T>>().CurrentValue));
    }

    /// <summary>
    /// Whether two configs hold the same settings. A record's own equality takes two lists, or two secrets, as different
    /// whatever they hold, and a file is often saved, or reported changed twice, with the same settings in it.
    /// </summary>
    internal static bool AreSame(object? left, object? right)
    {
        if (Equals(left, right))
            return true;
        if (left is null || right is null || left.GetType() != right.GetType())
            return false;
        var type = left.GetType();
        object? Get(string property, object of) => type.GetProperty(property)!.GetValue(of);
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Secret<>))
        {
            var reveal = type.GetMethod(nameof(Secret<int>.Reveal))!;
            return AreSame(reveal.Invoke(left, null), reveal.Invoke(right, null));
        }
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Option<>))
            return Get("IsSome", left) is true && Get("IsSome", right) is true && AreSame(Get("Value", left), Get("Value", right));
        if (left is IList first && right is IList second)
            return first.Count == second.Count && first.Cast<object?>().Zip(second.Cast<object?>()).All(p => AreSame(p.First, p.Second));
        // A config: a scalar that isn't equal is different.
        if (type.IsPrimitive || type.Namespace == "System")
            return false;
        var fields = type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0).ToList();
        return fields.Count > 0 && fields.All(p => AreSame(p.GetValue(left), p.GetValue(right)));
    }

    private sealed class ConfigSnapshot<T>(T value) : IOptionsSnapshot<T> where T : class
    {
        public T Value => value;
        public T Get(string? name) => value;
    }

    private sealed class ConfigMonitor<T> : IOptionsMonitor<T>, IDisposable where T : class
    {
        private readonly IConfiguration _configuration;
        private readonly Func<IConfiguration, T> _read;
        private readonly ILogger? _logger;
        private readonly IDisposable _changes;

        // Held while it's read and listeners are told, so that they're told of two changes in the order made.
        private readonly Lock _reloading = new();
        private ImmutableList<Action<T, string?>> _listeners = [];
        private volatile T _current;
        private string? _problem;

        public ConfigMonitor(IConfiguration configuration, T started, Func<IConfiguration, T> read, ILogger? logger)
        {
            (_configuration, _current, _read, _logger) = (configuration, started, read, logger);
            _changes = ChangeToken.OnChange(configuration.GetReloadToken, Reload);
            // It's made when it's first asked for, which may be after a change.
            Reload();
        }

        public T CurrentValue => _current;

        /// <summary>A <c>config</c> has one value, whatever name it's asked for by.</summary>
        public T Get(string? name) => _current;

        public IDisposable? OnChange(Action<T, string?> listener)
        {
            // One of its own, so that the same function given twice is told twice, and stopped once.
            Action<T, string?> own = (value, name) => listener(value, name);
            ImmutableInterlocked.Update(ref _listeners, l => l.Add(own));
            return new Listening(() => ImmutableInterlocked.Update(ref _listeners, l => l.Remove(own)));
        }

        /// <summary>Settings with a problem are logged, and those there were are kept: a mistake in a file doesn't stop what's running.</summary>
        private void Reload()
        {
            lock (_reloading)
            {
                T value;
                try
                {
                    value = _read(_configuration);
                }
                catch (Exception e)
                {
                    // A save is often reported more than once.
                    if (_problem != e.Message)
                        _logger?.LogError("{Config} was changed, but not to what it can be, so it's still what it was. {Problem}", typeof(T).Name, e.Message);
                    _problem = e.Message;
                    return;
                }
                _problem = null;
                if (AreSame(_current, value))
                    return;
                _current = value;
                _logger?.LogInformation("{Config} was changed, and read again.", typeof(T).Name);
                foreach (var listener in _listeners)
                {
                    try
                    {
                        listener(value, Options.DefaultName);
                    }
                    catch (Exception e)
                    {
                        _logger?.LogError(e, "What's run when {Config} changes failed.", typeof(T).Name);
                    }
                }
            }
        }

        public void Dispose() => _changes.Dispose();
    }

    private sealed class Listening(Action stop) : IDisposable
    {
        public void Dispose() => stop();
    }
}
