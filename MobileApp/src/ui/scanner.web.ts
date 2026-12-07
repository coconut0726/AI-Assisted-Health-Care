/** Safari has no built-in QR scanner. Load it from our own site (hosting/deploy.sh copies the file) instead of a CDN. */
export async function prepareScanner(): Promise<void> {
  if (__DEV__) return;
  const { prepareZXingModule } = await import('barcode-detector');
  prepareZXingModule({ overrides: { locateFile: (path: string, prefix: string) => (path.endsWith('.wasm') ? `/${path}` : prefix + path) } });
}
