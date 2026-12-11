const { contextBridge, ipcRenderer } = require('electron');

contextBridge.exposeInMainWorld('api', {
  state: () => ipcRenderer.invoke('state'),
  hardware: () => ipcRenderer.invoke('hardware'),
  apply: (id) => ipcRenderer.invoke('apply', id),
  save: (patch) => ipcRenderer.invoke('save', patch),
  autostart: (on) => ipcRenderer.invoke('autostart', on),
  capture: (on) => ipcRenderer.invoke('capture', on),
  sceneCommand: (name) => ipcRenderer.invoke('scene-command', name),
  copy: (text) => ipcRenderer.invoke('copy', text),
  testInput: (ref, value) => ipcRenderer.invoke('test-input', ref, value),
  probe: (ref, value, waitMs) => ipcRenderer.invoke('ddc-probe', ref, value, waitMs),
  saveInputProfile: (model, profile) => ipcRenderer.invoke('save-input-profile', model, profile),
  windowOnMonitor: (mon) => ipcRenderer.invoke('window-on-monitor', mon),
  windowTheme: (dark, pref) => ipcRenderer.invoke('window-theme', dark, pref),
  windowMoveAway: (mon) => ipcRenderer.invoke('window-move-away', mon),
  onState: (cb) => ipcRenderer.on('state', (_e, s) => cb(s)),
  onHardware: (cb) => ipcRenderer.on('hardware', (_e, h) => cb(h)),
});
