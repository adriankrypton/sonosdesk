import { html, nothing, render } from '../vendor/lit-html/lit-html.js';
import { loadLanguage, t } from './i18n.js';
import { art, iconButton, playPauseButton, slider, spinner } from './views/common.js';
import { icons, severityIcon } from './views/icons.js';

// Quick controls from the menu bar / notification area icon (WPF TrayFlyoutWindow). The flyout keeps
// no state of its own: the main window's page sends a compact copy through the main process
// (lib/flyout.js) and every button goes back there as a command.

const bridge = window.sonosdeskFlyout;
const root = document.getElementById('flyout');
const VOLUME_HOLD_MS = 1500;

let current = null;
let languageReady = false;
let wantedLanguage = null;
let languageQueue = Promise.resolve();
let observed = null;
let volumeHold = { value: 0, until: 0 };
let holdTimer = null;
let scheduled = false;

const send = (command) => bridge.command(command);

function invalidate() {
  if (scheduled) {
    return;
  }

  scheduled = true;
  requestAnimationFrame(() => {
    scheduled = false;
    renderNow();
  });
}

// The window takes the height of its content (up to the screen height; then it scrolls).
const sizeObserver = new ResizeObserver(() => {
  if (observed) {
    bridge.resize(observed.getBoundingClientRect().height);
  }
});

function renderNow() {
  render(flyoutView(), root);
  const content = root.firstElementChild;
  if (content !== observed) {
    sizeObserver.disconnect();
    observed = content;
    if (content) {
      sizeObserver.observe(content);
    }
  }
}

// Loads run one after another, so a slow earlier load cannot override the language set later.
function useLanguage(code) {
  wantedLanguage = code;
  languageQueue = languageQueue
    .then(() => loadLanguage(code))
    .then(() => {
      languageReady = true;
      invalidate();
    });
}

// The slider keeps the dragged value until the room reports it back.
function volumeValue(s) {
  return Date.now() < volumeHold.until ? volumeHold.value : s.volume;
}

function setVolume(value) {
  volumeHold = { value, until: Date.now() + VOLUME_HOLD_MS };
  send({ type: 'setVolume', value });
  clearTimeout(holdTimer);
  holdTimer = setTimeout(invalidate, VOLUME_HOLD_MS + 50);
  invalidate();
}

// Vertical wheels scroll the tile rows sideways.
function wheelSideways(event) {
  const row = event.currentTarget;
  if (Math.abs(event.deltaY) > Math.abs(event.deltaX) && row.scrollWidth > row.clientWidth) {
    row.scrollLeft += event.deltaY;
    event.preventDefault();
  }
}

function headerView() {
  return html`<header class="fly-head">
    <span class="fly-brand"><img src="icon.png" width="18" height="18" alt="">SonosDesk</span>
    <span class="fly-actions">
      ${iconButton({ icon: icons.refresh, label: t('flyout.rescan'), className: 'small', disabled: !current, onClick: () => send({ type: 'rescan' }) })}
      ${iconButton({ icon: icons.settings, label: t('flyout.settings'), className: 'small', onClick: () => send({ type: 'open', page: 'settings' }) })}
      ${iconButton({ icon: icons.window, label: t('flyout.open_main'), title: t('flyout.open'), className: 'small', onClick: () => send({ type: 'open' }) })}
    </span>
  </header>`;
}

function noticeView(s) {
  if (!s.connected) {
    return html`<div class="info-bar warning fly-notice" role="status">
      <span class="info-icon">${icons.warning}</span><span class="info-text">${t('electron.connection.lost')}</span>
    </div>`;
  }

  const notice = s.notice;
  if (!notice?.message) {
    return nothing;
  }

  return html`<div class="info-bar ${notice.severity} fly-notice" role=${notice.severity === 'error' ? 'alert' : 'status'}>
    <span class="info-icon">${severityIcon(notice.severity)}</span>
    <span class="info-text">${notice.message}</span>
    ${iconButton({ icon: icons.close, label: t('flyout.dismiss'), className: 'small', onClick: () => send({ type: 'dismissNotice' }) })}
  </div>`;
}

function nowPlayingView(s) {
  const target = s.target;
  const track = s.track ?? {};
  const isReceiver = target.kind === 'receiver';
  const volume = volumeValue(s);
  return html`<section class="fly-card" aria-label=${target.name}>
    <div class="fly-track">
      ${art(track.artUrl, { size: 64, seed: target.name, placeholder: isReceiver ? icons.receiver : icons.music, className: isReceiver ? 'contain' : '' })}
      <div class="fly-meta">
        <span class="fly-target">${target.name}</span>
        <span class="fly-title" title=${track.title || nothing}>${track.title || t('flyout.nothing_playing')}</span>
        ${track.artist ? html`<span class="fly-artist" title=${track.artist}>${track.artist}</span>` : nothing}
        ${track.source ? html`<span class="fly-source">${track.source}</span>` : nothing}
        ${track.error ? html`<span class="fly-error">${track.error}</span>` : nothing}
      </div>
    </div>
    <div class="fly-transport">
      ${iconButton({ icon: icons.previous, label: t('flyout.previous'), disabled: !s.canPrevious, onClick: () => send({ type: 'previous' }) })}
      ${playPauseButton({
        playing: s.playing,
        buffering: s.buffering,
        label: s.playing ? t('tray.pause') : t('tray.play'),
        title: s.playing ? t('tray.pause') : t('tray.play'),
        onClick: () => send({ type: 'toggle' }),
      })}
      ${iconButton({ icon: icons.next, label: t('flyout.next'), disabled: !s.canNext, onClick: () => send({ type: 'next' }) })}
    </div>
    <div class="volume-row fly-volume">
      ${iconButton({ icon: s.muted ? icons.mute : icons.volume, label: t('flyout.mute'), className: 'small', active: s.muted, onClick: () => send({ type: 'mute' }) })}
      ${slider({ value: volume, label: t('flyout.volume'), disabled: s.volumeFixed, onInput: setVolume })}
      <span class="volume-value">${volume}</span>
    </div>
  </section>`;
}

function roomIcon(room) {
  if (room.kind === 'receiver') {
    return icons.receiver;
  }

  return room.grouped ? icons.speakers : icons.speaker;
}

function roomsView(s) {
  return html`<section class="fly-section">
    <h2 class="fly-label">${t('flyout.active_room')}</h2>
    <div class="fly-rooms" role="listbox" aria-label=${t('flyout.active_room')}>
      ${s.rooms.map((room) => html`<button type="button" class="fly-room ${room.active ? 'active' : ''}" role="option"
        aria-selected=${room.active ? 'true' : 'false'} title=${room.name}
        @click=${() => send({ type: 'select', kind: room.kind, id: room.id })}>
        <span class="fly-room-icon">${roomIcon(room)}</span>
        <span class="fly-room-name">${room.name}</span>
        ${room.playing ? html`<span class="fly-eq" aria-hidden="true"><i></i><i></i><i></i></span>` : nothing}
        <span class="fly-room-check">${room.active ? icons.check : nothing}</span>
      </button>`)}
    </div>
  </section>`;
}

function tilesView({ label, items, disabled, onPlay }) {
  if (items.length === 0) {
    return nothing;
  }

  return html`<section class="fly-section">
    <h2 class="fly-label">${label}</h2>
    <div class="fly-tiles" role="list" @wheel=${wheelSideways}>
      ${items.map((item) => html`<button type="button" class="fly-tile" role="listitem" title=${item.name}
        aria-label=${item.name} ?disabled=${disabled} @click=${() => onPlay(item)}>
        ${art(item.artUrl, { size: 56, seed: item.name, className: item.contain ? 'contain' : '' })}
        <span class="fly-tile-label">${item.name}</span>
      </button>`)}
    </div>
  </section>`;
}

function emptyView(s) {
  return html`<section class="fly-empty">
    ${s.searching ? spinner('small') : html`<span class="fly-empty-icon">${icons.speaker}</span>`}
    <p class="secondary">${s.emptyText}</p>
  </section>`;
}

function footerView(s) {
  return html`<footer class="fly-foot">
    <span class="fly-discovery" title=${s?.discovery || nothing}>${s?.discovery ?? ''}</span>
    <button type="button" class="btn compact" title=${t('flyout.exit_tooltip')} @click=${() => send({ type: 'quit' })}>
      ${icons.power}<span>${t('flyout.exit')}</span>
    </button>
  </footer>`;
}

function flyoutView() {
  const s = current;
  if (!s || !languageReady) {
    return html`<div class="fly">
      ${languageReady ? headerView() : nothing}
      <div class="fly-loading">${spinner('small')}</div>
    </div>`;
  }

  const hasRooms = s.rooms.length > 0;
  return html`<div class="fly" aria-label=${t('flyout.title')}>
    ${headerView()}
    ${noticeView(s)}
    ${s.target ? nowPlayingView(s) : nothing}
    ${hasRooms ? roomsView(s) : emptyView(s)}
    ${tilesView({
      label: t('flyout.favorites'),
      items: s.favorites.map((f) => ({ id: f.id, name: f.title, artUrl: f.artUrl })),
      disabled: !s.canPlayFavorites,
      onPlay: (item) => send({ type: 'playFavorite', id: item.id }),
    })}
    ${tilesView({
      label: t('tray.my_stations'),
      items: s.stations.map((station) => ({ id: station.id, name: station.name, artUrl: station.logoUrl, contain: true })),
      disabled: !s.target || !s.canPlayStations,
      onPlay: (item) => send({ type: 'playStation', id: item.id }),
    })}
    ${footerView(s)}
  </div>`;
}

function onState(state) {
  current = state;
  if (state?.language && state.language !== wantedLanguage) {
    useLanguage(state.language);
  }

  invalidate();
}

function onKeyDown(event) {
  if (event.key === 'Escape') {
    send({ type: 'hide' });
    return;
  }

  // The same shortcuts as in the main window.
  const mod = event.ctrlKey || (bridge.platform === 'darwin' && event.metaKey);
  if (!mod || event.altKey || !current?.target) {
    return;
  }

  const step = current.volumeStep ?? 5;
  const commands = {
    ' ': { type: 'toggle' },
    ArrowRight: { type: 'next' },
    ArrowLeft: { type: 'previous' },
    ArrowUp: { type: 'setVolume', value: Math.min(100, volumeValue(current) + step) },
    ArrowDown: { type: 'setVolume', value: Math.max(0, volumeValue(current) - step) },
  };
  const command = commands[event.key];
  if (command) {
    event.preventDefault();
    if (command.type === 'setVolume') {
      setVolume(command.value);
    } else {
      send(command);
    }
  }
}

document.body.classList.add(`platform-${bridge.platform}`);
document.addEventListener('keydown', onKeyDown);
bridge.onState(onState);
bridge.onShown(() => {
  root.scrollTop = 0;
  invalidate();
});

// The system language until the first state names the app language.
languageQueue = loadLanguage(null).then(() => {
  languageReady = true;
  invalidate();
});
renderNow();
bridge.ready();
