namespace SonosDesk.Core.Interfaces;

// One "Listening to ..." status. Texts are already trimmed to what Discord accepts.
public sealed record DiscordActivity(
    string Details,
    string? State,
    string? LargeText,
    Uri? ImageUrl,
    DateTimeOffset? Start,
    DateTimeOffset? End);

// Talks to the Discord desktop app on this computer (local IPC, no internet).
public interface IDiscordPresenceClient : IDisposable
{
    // Sets (or with null clears) the status. False when Discord is not running or refused it.
    Task<bool> SetActivityAsync(string applicationId, DiscordActivity? activity, CancellationToken cancellationToken = default);
}
