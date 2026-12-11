using Microsoft.Extensions.Primitives;

namespace SysLense.Agent.Configuration;

/// <summary>
/// The Agent's settings in effect while it runs. agent.json can change under a running service: the App saves custom
/// log sources there (Settings), and <c>api-key</c> replaces the key. Every change is bound and validated with
/// <see cref="AgentOptionsValidator"/>; only a valid one replaces the current settings. An invalid change is logged and
/// reported (see <see cref="RejectedChange"/>), and the previous settings stay in effect, so a bad edit never stops
/// collection or locks the App out.
/// </summary>
internal sealed partial class LiveAgentOptions : IDisposable
{
    private readonly IConfiguration? _section;
    private readonly ILogger<LiveAgentOptions>? _logger;
    private readonly IDisposable? _registration;
    private volatile AgentOptions _current;
    private volatile string? _rejected;

    /// <summary>Follows <paramref name="section"/> (the <c>SysLense</c> section), starting from <paramref name="initial"/> (already validated).</summary>
    public LiveAgentOptions(IConfiguration section, AgentOptions initial, ILogger<LiveAgentOptions> logger)
    {
        _section = section;
        _logger = logger;
        _current = initial;
        _registration = ChangeToken.OnChange(section.GetReloadToken, Reload);
    }

    private LiveAgentOptions(AgentOptions fixedOptions) => _current = fixedOptions;

    /// <summary>Settings that never change (tests, and hosts without a machine configuration file).</summary>
    public static LiveAgentOptions Fixed(AgentOptions options) => new(options);

    /// <summary>The settings in effect.</summary>
    public AgentOptions Current => _current;

    /// <summary>Why the most recent change of agent.json was rejected, or null if it was accepted (or there was none).</summary>
    public string? RejectedChange => _rejected;

    /// <summary>Binds and validates the configuration again; called on every change of the configuration files.</summary>
    internal void Reload()
    {
        if (_section is null)
        {
            return;
        }

        AgentOptions candidate;
        List<string> errors;
        try
        {
            candidate = _section.Get<AgentOptions>() ?? new AgentOptions();
            errors = AgentOptionsValidator.Validate(candidate);
        }
        catch (InvalidOperationException ex)
        {
            // Binding fails on values of the wrong type (e.g. "Port": "abc").
            candidate = _current;
            errors = [ex.Message];
        }

        if (errors.Count > 0)
        {
            _rejected = string.Join(" ", errors);
            LogRejected(_logger!, _rejected);
            return;
        }

        _current = candidate;
        if (_rejected is not null)
        {
            _rejected = null;
            LogAccepted(_logger!);
        }
    }

    public void Dispose() => _registration?.Dispose();

    [LoggerMessage(Level = LogLevel.Error,
        Message = "A change to the configuration (agent.json) was rejected; the previous settings stay in effect. {Errors}")]
    private static partial void LogRejected(ILogger logger, string errors);

    [LoggerMessage(Level = LogLevel.Information, Message = "The configuration (agent.json) is valid again and in effect.")]
    private static partial void LogAccepted(ILogger logger);
}
