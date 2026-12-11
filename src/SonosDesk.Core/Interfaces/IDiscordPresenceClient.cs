namespace SonosDesk.Core.Interfaces;

// One "Listening to ..." status. Texts are already trimmed to what Discord accepts.
public sealed record DiscordActivity(
    string Details,
    string? State,
    string? LargeText,
    Uri? ImageUrl,
    DateTimeOffset? Start,
    DateTimeOffset? End)
{
    // Opened by a click on the large picture.
    public Uri? LargeUrl { get; init; }

    public Uri? SmallImageUrl { get; init; }

    public string? SmallText { get; init; }

    // Replaces the application's name ("Listening to SonosDesk"); null keeps it.
    public string? Name { get; init; }
}

// Talks to the Discord desktop app on this computer (local IPC, no internet).
public interface IDiscordPresenceClient : IDisposable
{
    // Sets (or with null clears) the status. False when Discord is not running or refused it.
    Task<bool> SetActivityAsync(string applicationId, DiscordActivity? activity, CancellationToken cancellationToken = default);
}
