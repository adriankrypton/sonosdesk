using SonosDesk.Core.Interfaces;
using SonosDesk.Core.Models;
using SonosDesk.Core.Services;

namespace SonosDesk.Server;

public sealed record PcAudioStartRequest(string? DeviceId, string GroupId, PcAudioFormat? Format);

/// <summary>Capture "system": the server records (Windows); "window": the Electron window records and sends the audio (macOS).</summary>
public sealed record PcAudioDto(bool Supported, string Capture, IReadOnlyList<AudioInputDevice> Devices, PcAudioState State);

// PC audio on a Sonos room. State changes arrive as "pcAudio" events; with window capture,
// "pcAudioCapture" events ask the window to start or stop recording.
public static class PcAudioEndpoints
{
    public static void MapPcAudioEndpoints(this WebApplication app)
    {
        app.MapGet("/api/pc-audio", (PcAudioService pcAudio, IAudioCaptureProvider capture) =>
            new PcAudioDto(pcAudio.IsSupported, capture is RendererCaptureProvider ? "window" : "system", pcAudio.GetDevices(), pcAudio.State));

        app.MapPost("/api/pc-audio/start", async (PcAudioStartRequest body, PcAudioService pcAudio, CancellationToken ct) =>
        {
            await pcAudio.StartAsync(body.DeviceId, body.GroupId, body.Format, ct);
            return pcAudio.State;
        });

        app.MapPost("/api/pc-audio/stop", async (PcAudioService pcAudio, CancellationToken ct) =>
        {
            await pcAudio.StopAsync(ct);
            return Results.NoContent();
        });

        // Window capture: the inputs the window found, and the audio it records.
        app.MapPost("/api/pc-audio/inputs", (RendererInputsRequest body, IAudioCaptureProvider capture) =>
        {
            if (capture is not RendererCaptureProvider window)
            {
                return Results.NotFound();
            }

            window.SetDevices(body.Devices ?? []);
            return Results.Ok(window.GetDevices());
        });

        app.Map("/api/pc-audio/push", async (HttpContext context, IAudioCaptureProvider capture) =>
        {
            if (!context.WebSockets.IsWebSocketRequest || capture is not RendererCaptureProvider window
                || context.Request.Query["session"].ToString() is not { Length: 32 } session)
            {
                return Results.BadRequest();
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await window.AcceptAsync(session, socket, context.RequestAborted);
            return Results.Empty;
        });
    }
}
