'use strict';

const { contextBridge, ipcRenderer } = require('electron');

// The flyout shows the state it is sent and sends commands back; nothing else crosses this bridge.
contextBridge.exposeInMainWorld('sonosdeskFlyout', {
  platform: process.platform,
  ready: () => ipcRenderer.send('flyout:ready'),
  command: (command) => ipcRenderer.send('flyout:command', command),
  resize: (height) => ipcRenderer.send('flyout:size', Number(height)),
  onState: (callback) => {
    ipcRenderer.on('flyout:state', (_event, state) => callback(state));
  },
  onShown: (callback) => {
    ipcRenderer.on('flyout:shown', () => callback());
  },
});
