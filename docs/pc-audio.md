# PC audio on Sonos

SonosDesk can play an audio input of the computer on a Sonos room: what the PC plays, a microphone,
line-in or a virtual cable such as [VB-CABLE](https://vb-audio.com/Cable/) (Windows) or
[BlackHole](https://existential.audio/blackhole/) (Mac). The room fetches it from SonosDesk like an
internet radio station.

## Using it

1. Select a room.
2. On the start page, open the **PC audio** card and pick the input:
   - *What this PC plays (default device)* – everything Windows plays on the default output, and it
     follows a change of the default device.
   - *What plays on: …* – one specific playback device. To send only one app, set that app's output
     to a virtual cable ("CABLE Input") in *Windows Settings → System → Sound → Volume mixer* and pick
     *What plays on: CABLE Input* here (or *Input: CABLE Output*).
   - *Input: …* – a microphone, line-in, *Stereo Mix* or the output side of a virtual cable.
3. Choose the format and click **Play in <room>**. *Stop PC audio* (card or tray menu) ends it.

Sonos buffers a few seconds before it plays, so PC audio suits music and radio, not video or games.

## Formats

| Format | Data | Speakers | Notes |
| --- | --- | --- | --- |
| WAV (default) | ≈ 1.5 Mbit/s (48 kHz, 16-bit stereo) | every Sonos | the stream ends after about 2 GB (3 hours); SonosDesk starts it again right away |
| FLAC | ≈ 0.5–0.9 Mbit/s, silence almost nothing | current Sonos software | lossless; fewer dropouts over Wi-Fi |

## How it works

```text
input ──► capture ──► PcmBroadcaster ──► StreamRelayServer /live/<token>.wav|.flac ──► Sonos coordinator
          (48 kHz          (one reader per             (WAV header or FLAC encoder,
          16-bit stereo,    connection)                 only the coordinator's IP)
          silence when idle)
```

- **Capture on Windows** (`Infrastructure/Audio/WasapiCaptureProvider.cs`): WASAPI in shared mode, so
  other apps keep the device. Playback devices are captured in loopback mode. Windows converts every
  device to 48 kHz 16-bit stereo (`AUTOCONVERTPCM`); devices that refuse are converted by SonosDesk.
  When a playback device plays nothing, WASAPI delivers nothing and SonosDesk sends silence instead, so
  the speaker never stalls.
- **Capture on the Mac** (`Server/RendererCapture.cs`, `electron/renderer/js/actions/pcaudio.js`): the
  .NET server has no capture API there, so the Electron window records the input with `getUserMedia`
  and an AudioWorklet (`pcm-worklet.js`) and sends 20 ms blocks of 16-bit stereo over a WebSocket. macOS
  asks once for the microphone permission. What the Mac itself plays needs a virtual device
  (BlackHole) chosen as output.
- **Stream** (`Infrastructure/Receivers/StreamRelayServer.cs`): the same small HTTP server and port as
  the receiver radio relay. Each URL has a random 128-bit token and only the coordinator's address may
  fetch it. WAV gets a header that announces about 2 GB; FLAC is encoded per connection by
  `FlacEncoder.cs` (fixed predictors, Rice codes, stereo decorrelation; checked bit-exact against
  Chromium's decoder).
- **Playback** (`LocalSonosControlService.PlayLiveAudioAsync`): `SetAVTransportURI` with the plain
  `http://` URL and DIDL metadata (`audioBroadcast`, `protocolInfo` with the type), title
  "PC audio · via SonosDesk".
- **Session** (`Core/Services/PcAudioService.cs`): one stream at a time. It follows the stream when
  rooms are regrouped, ends when the room plays something else, ends with a message when the input
  disappears, and restarts a WAV stream that reached its size. Receiver coupling and the song-title
  lookup skip PC audio streams.

## Firewall

Windows asks once to allow SonosDesk on private networks (the same rule the receiver radio uses). If
the room shows "Waiting for … to connect", allow *SonosDesk* in *Windows Security → Firewall & network
protection → Allow an app through firewall*.

## API (Electron)

See [desktop-api.md](desktop-api.md#pc-audio): `GET /api/pc-audio`, `POST /api/pc-audio/start`,
`POST /api/pc-audio/stop`, the `pcAudio` event, and for window capture `POST /api/pc-audio/inputs`,
the `pcAudioCapture` event and the `/api/pc-audio/push` WebSocket.

## Not yet

- AAC/MP3 (would need an encoder library; WAV and FLAC are written in-house).
- Lower latency: Sonos decides how much it buffers.
- Sending PC audio to a Pioneer receiver.
