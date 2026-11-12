import { defineConfig } from 'vite';
import react from '@vitejs/plugin-react';
import { createHash } from 'node:crypto';
import { readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
const output = fileURLToPath(new URL('../backend/wwwroot/', import.meta.url));
export default defineConfig({ plugins: [react(), {
  name: 'orbit-pwa-version', apply: 'build',
  closeBundle() {
    const hash = createHash('sha256');
    for (const file of readdirSync(output, { recursive: true }).map(String).filter(name => !name.endsWith('sw.js')).sort()) {
      if (!/\.[a-z0-9]+$/i.test(file)) continue;
      hash.update(file); hash.update(readFileSync(output + file));
    }
    const path = output + 'sw.js';
    writeFileSync(path, readFileSync(path, 'utf8').replace('__ORBIT_PWA_VERSION__', hash.digest('hex').slice(0, 20)));
  }
}], server: { proxy: { '/api': 'http://localhost:5080', '/capture-demo': 'http://localhost:5080' } }, build: { outDir: '../backend/wwwroot', emptyOutDir: true, rollupOptions: { output: { manualChunks: { flow: ['@xyflow/react'], markdown: ['react-markdown'] } } } } });
