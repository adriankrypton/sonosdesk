using Microsoft.Extensions.Logging;
using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Settings;

namespace SonosDesk.Core.Services;

public sealed class AutomationScheduler : IAsyncDisposable
{
    internal static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(20);

    internal static readonly TimeSpan MaxCatchUp = TimeSpan.FromMinutes(5);

    private readonly ISonosConfigurationService _configuration;
    private readonly IQuickActionExecutor _executor;
    private readonly ISonosStateService _state;
    private readonly TimeProvider _time;
    private readonly ILogger<AutomationScheduler> _logger;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private DateTimeOffset _lastCheck;

    public AutomationScheduler(
        ISonosConfigurationService configuration,
        IQuickActionExecutor executor,
        ISonosStateService state,
        TimeProvider time,
        ILogger<AutomationScheduler> logger)
    {
        _configuration = configuration;
        _executor = executor;
        _state = state;
        _time = time;
        _logger = logger;
    }

    public event EventHandler<QuickActionResult>? RuleExecuted;

    public void Start()
    {
        if (_loop is not null)
        {
            return;
        }

        _lastCheck = _time.GetUtcNow();
        var cts = new CancellationTokenSource();
        var token = cts.Token; // taken now: a dispose right after Start clears _cts before the task runs
        _cts = cts;
        _loop = Task.Run(() => RunAsync(token));
    }

    // Safe to call twice: the app stops the scheduler on exit and the service container disposes it again.
    // A second CancelAsync on the disposed source used to throw and abort the shutdown.
    public async ValueTask DisposeAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        var loop = _loop;
        if (cts is null || loop is null)
        {
            return;
        }

        await cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }

        cts.Dispose();
    }

    public static bool IsDue(AutomationRule rule, DateTime previous, DateTime now) =>
        IsDue(rule, new DateTimeOffset(previous, TimeSpan.Zero), new DateTimeOffset(now, TimeSpan.Zero), TimeZoneInfo.Utc);

    // Compares moments, not clock readings: when the clocks change, the local time jumps or repeats.
    public static bool IsDue(AutomationRule rule, DateTimeOffset previous, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(zone);
        if (!rule.Enabled || now <= previous)
        {
            return false;
        }

        if (now - previous > MaxCatchUp)
        {
            previous = now - MaxCatchUp;
        }

        var last = TimeZoneInfo.ConvertTime(now, zone).Date;
        for (var date = TimeZoneInfo.ConvertTime(previous, zone).Date; date <= last; date = date.AddDays(1))
        {
            var occurrence = Occurrence(date + rule.Time.ToTimeSpan(), zone);
            if (occurrence > previous && occurrence <= now && (rule.Days.Count == 0 || rule.Days.Contains(date.DayOfWeek)))
            {
                return true;
            }
        }

        return false;
    }

    // A time that is skipped in spring (02:30) runs an hour later on the clock; one that comes twice in autumn runs the first time.
    private static DateTimeOffset Occurrence(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max()
            : zone.IsInvalidTime(local) ? zone.GetUtcOffset(local.AddHours(-3))
            : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        if (ReferenceEquals(_time, TimeProvider.System))
        {
            TimeZoneInfo.ClearCachedData(); // .NET keeps the zone from the start, even after travelling
        }

        var now = _time.GetUtcNow();
        var previous = _lastCheck;
        _lastCheck = now;
        var zone = _time.LocalTimeZone;

        var settings = _configuration.Current;
        foreach (var rule in settings.Automations.Where(r => IsDue(r, previous, now, zone)))
        {
            var action = settings.QuickActions.FirstOrDefault(a => a.Id == rule.QuickActionId);
            if (action is null)
            {
                _logger.LogWarning("Automation {Rule} references a missing quick action", rule.Name);
                continue;
            }

            _logger.LogInformation("Running automation {Rule}", rule.Name);
            var result = await _executor.ExecuteAsync(action, _state.ActiveRoom, ct).ConfigureAwait(false);
            RuleExecuted?.Invoke(this, result);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(CheckInterval, _time);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await CheckAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Automation check failed");
            }
        }
    }
}
