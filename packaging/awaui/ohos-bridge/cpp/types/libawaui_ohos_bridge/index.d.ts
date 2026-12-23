export function init(pixelWidth: number, pixelHeight: number, density: number): boolean;
export function setLifecycle(state: number): void;
export function backPressed(): boolean;
export function openUri(uri: string): void;
export function notifyNetworkChanged(): void;
export function shutdown(): void;

const awauiBridge: {
  init: typeof init;
  setLifecycle: typeof setLifecycle;
  backPressed: typeof backPressed;
  openUri: typeof openUri;
  notifyNetworkChanged: typeof notifyNetworkChanged;
  shutdown: typeof shutdown;
};

export default awauiBridge;
