import { api, enc } from '../api.js';
import { state, invalidate, selectedGroup } from '../state.js';
import { notify, showError } from '../ui.js';
import { t } from '../i18n.js';

// PC audio: an input of this computer played on the selected room. On Windows the server records it
// ("system" capture: what the PC plays, microphones, line-in, virtual cables). On the Mac the server
// cannot, so this window records the input (a microphone, line-in or a virtual device such as
// BlackHole) and sends it to the server ("window" capture). "pcAudio" events report the state.

export async function loadPcAudio({ askPermission = false } = {}) {
  try {
    const info = await api.get('/api/pc-audio');
    const pc = state.pcAudio;
    pc.supported = Boolean(info?.supported);
    pc.capture = info?.capture === 'window' ? 'window' : 'system';
    pc.devices = Array.isArray(info?.devices) ? info.devices : [];
    pc.session = info?.state ?? null;
    pc.loaded = true;
    if (pc.capture === 'window') {
      pc.devices = await reportWindowInputs(askPermission);
    }

    if (pc.deviceId === undefined) {
      pc.deviceId = state.settings?.pcAudioDeviceId ?? null;
    }

    if (pc.capture === 'window' && !pc.devices.some((d) => d.id === pc.deviceId)) {
      pc.deviceId = pc.devices[0]?.id ?? null;
    }

    if (!pc.format) {
      pc.format = state.settings?.pcAudioFormat === 'flac' ? 'flac' : 'wav';
    }
  } catch {
    // Older servers have no PC audio; the card stays hidden.
  }

  invalidate();
}

export function applyPcAudioState(session) {
  state.pcAudio.session = session ?? null;
  invalidate();
}

export function setPcAudioDevice(id) {
  state.pcAudio.deviceId = id || null;
  invalidate();
}

export function setPcAudioFormat(format) {
  state.pcAudio.format = format === 'flac' ? 'flac' : 'wav';
  invalidate();
}

export async function startPcAudio() {
  const group = selectedGroup();
  if (!group) {
    notify(t('main.select_room_first'), 'warning');
    return;
  }

  const pc = state.pcAudio;
  pc.busy = true;
  invalidate();
  try {
    pc.session = await api.post('/api/pc-audio/start', { deviceId: pc.deviceId, groupId: group.id, format: pc.format });
  } catch (error) {
    showError(error);
  } finally {
    pc.busy = false;
    invalidate();
  }
}

export async function stopPcAudio() {
  const pc = state.pcAudio;
  pc.busy = true;
  invalidate();
  try {
    await api.post('/api/pc-audio/stop');
  } catch (error) {
    showError(error);
  } finally {
    pc.busy = false;
    invalidate();
  }
}

// ---- Window capture (macOS) ----

let recording = null;

// Input names need the microphone permission; without it the list has numbered inputs.
async function reportWindowInputs(askPermission) {
  if (!navigator.mediaDevices?.enumerateDevices) {
    return [];
  }

  let inputs = (await navigator.mediaDevices.enumerateDevices()).filter((d) => d.kind === 'audioinput');
  if (askPermission && inputs.some((d) => !d.label)) {
    try {
      await window.sonosdesk.askMicrophone();
      const probe = await navigator.mediaDevices.getUserMedia({ audio: true });
      probe.getTracks().forEach((track) => track.stop());
      inputs = (await navigator.mediaDevices.enumerateDevices()).filter((d) => d.kind === 'audioinput');
    } catch {
      notify(t('pcaudio.permission_denied'), 'warning');
    }
  }

  const devices = inputs
    .filter((d) => d.deviceId && d.deviceId !== 'default' && d.deviceId !== 'communications')
    .map((d, i) => ({ id: d.deviceId, name: d.label || t('pcaudio.input_number', i + 1), kind: 'capture' }));
  try {
    await api.post('/api/pc-audio/inputs', { devices: devices.map(({ id, name }) => ({ id, name })) });
  } catch {
    // The server keeps the previous list.
  }

  return devices;
}

// The session that should be recording. Opening the input takes a while (the first time macOS asks for
// permission); when the session ends meanwhile, the input must not stay open.
let wantedSession = null;

export async function onCaptureRequest(request) {
  if (request?.action === 'stop') {
    if (!request.session || request.session === wantedSession) {
      wantedSession = null;
    }

    stopRecording(request.session);
    return;
  }

  if (request?.action !== 'start' || typeof request.session !== 'string') {
    return;
  }

  stopRecording();
  wantedSession = request.session;
  const ended = () => wantedSession !== request.session;
  const server = state.server;
  let stream = null;
  let context = null;
  try {
    await window.sonosdesk.askMicrophone();
    if (ended()) {
      return;
    }

    stream = await navigator.mediaDevices.getUserMedia({
      audio: {
        deviceId: { exact: request.deviceId },
        echoCancellation: false,
        noiseSuppression: false,
        autoGainControl: false,
        channelCount: { ideal: 2 },
      },
    });
    if (ended()) {
      release(stream, context);
      return;
    }

    context = new AudioContext({ sampleRate: request.sampleRate || 48000, latencyHint: 'playback' });
    await context.audioWorklet.addModule('js/pcm-worklet.js');
    if (ended()) {
      release(stream, context);
      return;
    }

    const source = context.createMediaStreamSource(stream);
    const recorder = new AudioWorkletNode(context, 'pcm-capture', { channelCount: 2, channelCountMode: 'explicit', outputChannelCount: [1] });
    // The graph only runs when it reaches the output; the gain keeps it silent.
    const mute = context.createGain();
    mute.gain.value = 0;
    source.connect(recorder);
    recorder.connect(mute);
    mute.connect(context.destination);

    const url = `${server.baseUrl.replace(/^http:/, 'ws:')}/api/pc-audio/push?token=${enc(server.token)}&session=${enc(request.session)}`;
    const socket = new WebSocket(url);
    socket.binaryType = 'arraybuffer';
    recorder.port.onmessage = (event) => {
      // A stalled connection drops audio instead of piling it up.
      if (socket.readyState === WebSocket.OPEN && socket.bufferedAmount < 1_000_000) {
        socket.send(event.data);
      }
    };
    socket.onclose = () => stopRecording(request.session);
    recording = { session: request.session, stream, context, socket };
    await context.resume();
  } catch {
    release(stream, context);
    if (ended()) {
      return;
    }

    notify(t('pcaudio.permission_denied'), 'error');
  }
}

function release(stream, context) {
  stream?.getTracks().forEach((track) => track.stop());
  if (context && context.state !== 'closed') {
    context.close();
  }
}

function stopRecording(session) {
  if (!recording || (session && recording.session !== session)) {
    return;
  }

  const { stream, context, socket } = recording;
  recording = null;
  release(stream, context);
  socket.close();
}
