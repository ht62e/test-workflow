// Rasterize the application's existing two-ellipse brand mark; no external image tools required.
import { mkdirSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { deflateSync } from 'node:zlib';
const destination = fileURLToPath(new URL('../public/icons/', import.meta.url));
mkdirSync(destination, { recursive: true });
function crc32(bytes) {
  let value = 0xffffffff;
  for (const byte of bytes) { value ^= byte; for (let bit = 0; bit < 8; bit++) value = (value >>> 1) ^ ((value & 1) ? 0xedb88320 : 0); }
  return (value ^ 0xffffffff) >>> 0;
}
function chunk(type, bytes) {
  const name = Buffer.from(type); const length = Buffer.alloc(4); length.writeUInt32BE(bytes.length);
  const checksum = Buffer.alloc(4); checksum.writeUInt32BE(crc32(Buffer.concat([name, bytes])));
  return Buffer.concat([length, name, bytes, checksum]);
}
function icon(size, maskable) {
  const samples = 3; const background = [23, 79, 69]; const foreground = [232, 242, 223];
  const cos = Math.cos(35 * Math.PI / 180); const sin = Math.sin(35 * Math.PI / 180);
  const rows = [];
  for (let y = 0; y < size; y++) {
    const row = Buffer.alloc(1 + size * 4);
    for (let x = 0; x < size; x++) {
      let visible = 0; let ink = 0;
      for (let sy = 0; sy < samples; sy++) for (let sx = 0; sx < samples; sx++) {
        const px = (x + (sx + .5) / samples) / size; const py = (y + (sy + .5) / samples) / size;
        const cornerX = Math.max(.18 - px, 0, px - .82); const cornerY = Math.max(.18 - py, 0, py - .82);
        if (!maskable && cornerX * cornerX + cornerY * cornerY > .18 * .18) continue;
        visible++;
        const dx = px - .5; const dy = py - .5; const u = dx * cos + dy * sin; const v = -dx * sin + dy * cos;
        const ring = (rx, ry) => Math.abs(Math.sqrt((u / rx) ** 2 + (v / ry) ** 2) - 1) / Math.sqrt((u / (rx * rx)) ** 2 + (v / (ry * ry)) ** 2 || 1) < .0137;
        if (ring(.2, .27) || ring(.1, .21)) ink++;
      }
      const index = 1 + x * 4;
      for (let c = 0; c < 3; c++) row[index + c] = Math.round(background[c] + (foreground[c] - background[c]) * ink / (visible || 1));
      row[index + 3] = Math.round(255 * visible / (samples * samples));
    }
    rows.push(row);
  }
  const header = Buffer.alloc(13); header.writeUInt32BE(size); header.writeUInt32BE(size, 4); header[8] = 8; header[9] = 6;
  return Buffer.concat([Buffer.from([137,80,78,71,13,10,26,10]), chunk('IHDR', header), chunk('IDAT', deflateSync(Buffer.concat(rows))), chunk('IEND', Buffer.alloc(0))]);
}
for (const [name, size, maskable] of [['icon-192.png',192,false],['icon-512.png',512,false],['maskable-512.png',512,true],['apple-touch-icon.png',180,false]]) writeFileSync(destination + name, icon(size, maskable));
