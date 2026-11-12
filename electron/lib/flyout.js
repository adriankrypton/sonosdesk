'use strict';

const { BrowserWindow, screen } = require('electron');

const WIDTH = 340;
const MIN_HEIGHT = 120;
const GAP = 6;
// Clicking the icon of an open flyout blurs (and hides) it first; that same click must not reopen it.
const REOPEN_GUARD_MS = 300;

function clamp(value, min, max) {
  return Math.min(Math.max(value, min), Math.max(min, max));
}

// Where the flyout goes next to the menu bar / notification area icon: under it on the Mac menu bar
// (and a taskbar at the top), above it on a bottom taskbar, beside it on a side taskbar.
function flyoutBounds(anchor, area, height) {
  const h = clamp(Math.round(height), MIN_HEIGHT, area.height - GAP * 2);
  const centerX = anchor.x + anchor.width / 2;
  const centerY = anchor.y + anchor.height / 2;
  let x = Math.round(centerX - WIDTH / 2);
  let y;
  if (centerY < area.y) {
    y = area.y + GAP;
  } else if (centerY > area.y + area.height) {
    y = area.y + area.height - h - GAP;
  } else {
    x = centerX < area.x ? area.x + GAP : area.x + area.width - WIDTH - GAP;
    y = Math.round(anchor.y + anchor.height - h);
  }

  return {
    x: clamp(x, area.x + GAP, area.x + area.width - WIDTH - GAP),
    y: clamp(y, area.y + GAP, area.y + area.height - h - GAP),
    width: WIDTH,
    height: h,
  };
}

// Compact quick controls that open from the menu bar (macOS) or notification area (Windows) icon,
// like the WPF TrayFlyoutWindow. The page keeps no state of its own: it shows what the main window's
// page pushes (through tray:state) and sends every action back as a command.
class FlyoutController {
  constructor({ isMac, preload, url, devTools, getAnchor, backgroundColor }) {
    this.isMac = isMac;
    this.backgroundColor = backgroundColor;
    this.preload = preload;
    this.url = url;
    this.devTools = devTools;
    this.getAnchor = getAnchor;
    this.window = null;
    this.state = null;
    this.height = 420;
    this.anchor = null;
    this.hiddenAt = 0;
  }

  create() {
    if (this.window && !this.window.isDestroyed()) {
      return this.window;
    }

    const win = new BrowserWindow({
      width: WIDTH,
      height: this.height,
      show: false,
      frame: false,
      resizable: false,
      movable: false,
      minimizable: false,
      maximizable: false,
      fullscreenable: false,
      skipTaskbar: true,
      alwaysOnTop: true,
      hasShadow: true,
      title: 'SonosDesk',
      // A non-activating panel: it opens over full-screen apps without bringing the main window along.
      ...(this.isMac
        ? { type: 'panel', vibrancy: 'popover', visualEffectState: 'active', backgroundColor: '#00000000' }
        : { backgroundColor: this.backgroundColor() }),
      webPreferences: {
        preload: this.preload,
        contextIsolation: true,
        nodeIntegration: false,
        sandbox: true,
        spellcheck: false,
        devTools: this.devTools,
      },
    });

    if (this.isMac) {
      win.setVisibleOnAllWorkspaces(true, { visibleOnFullScreen: true, skipTransformProcessType: true });
    }

    win.on('blur', () => this.hide());
    win.on('closed', () => {
      this.window = null;
    });
    win.webContents.on('will-navigate', (event) => event.preventDefault());
    win.webContents.setWindowOpenHandler(() => ({ action: 'deny' }));
    win.loadURL(this.url);
    this.window = win;
    return win;
  }

  isSender(event) {
    return Boolean(this.window)
      && !this.window.isDestroyed()
      && event.sender === this.window.webContents
      && typeof event.senderFrame?.url === 'string'
      && event.senderFrame.url.startsWith(this.url);
  }

  isVisible() {
    return Boolean(this.window && !this.window.isDestroyed() && this.window.isVisible());
  }

  toggle(anchor) {
    if (this.isVisible()) {
      this.hide();
      return;
    }

    if (Date.now() - this.hiddenAt < REOPEN_GUARD_MS) {
      return;
    }

    this.show(anchor);
  }

  show(anchor) {
    const win = this.create();
    this.anchor = anchor && anchor.width > 0 ? anchor : this.currentAnchor();
    this.place();
    win.webContents.send('flyout:shown');
    win.show();
    win.focus();
  }

  hide() {
    if (this.isVisible()) {
      this.window.hide();
      this.hiddenAt = Date.now();
    }
  }

  currentAnchor() {
    const bounds = this.getAnchor?.();
    if (bounds && bounds.width > 0 && bounds.height > 0) {
      return bounds;
    }

    // Some systems do not report the icon position; open next to the pointer instead.
    const point = screen.getCursorScreenPoint();
    return { x: point.x, y: point.y, width: 1, height: 1 };
  }

  place() {
    if (!this.window || this.window.isDestroyed()) {
      return;
    }

    const anchor = this.anchor ?? this.currentAnchor();
    const area = screen.getDisplayMatching(anchor).workArea;
    this.window.setBounds(flyoutBounds(anchor, area, this.height));
  }

  // The page reports its content height; the window follows it, anchored at the icon.
  resize(height) {
    if (!Number.isFinite(height) || height <= 0) {
      return;
    }

    const next = Math.ceil(height);
    if (next === this.height) {
      return;
    }

    this.height = next;
    if (this.isVisible()) {
      this.place();
    }
  }

  update(state) {
    this.state = state;
    this.sendState();
  }

  themeChanged() {
    if (!this.isMac && this.window && !this.window.isDestroyed()) {
      this.window.setBackgroundColor(this.backgroundColor());
    }
  }

  sendState() {
    if (this.window && !this.window.isDestroyed()) {
      this.window.webContents.send('flyout:state', this.state);
    }
  }

  destroy() {
    if (this.window && !this.window.isDestroyed()) {
      this.window.destroy();
    }

    this.window = null;
  }
}

module.exports = { FlyoutController, flyoutBounds };
