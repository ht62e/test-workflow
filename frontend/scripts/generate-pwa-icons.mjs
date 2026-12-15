// Generate the SVG and PNG icons from the same workflow mark.
import { mkdirSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { deflateSync } from 'node:zlib';
const destination = fileURLToPath(new URL('../public/icons/', import.meta.url));
mkdirSync(destination, { recursive: true });

const viewSize = 32;
const background = [23, 79, 69];
const foreground = [232, 242, 223];
const nodes = [
  { x: 7, y: 7, width: 6, height: 6, radius: 1 },
  { x: 19, y: 13, width: 6, height: 6, radius: 1 },
  { x: 7, y: 19, width: 6, height: 6, radius: 1 },
];
const arrows = [
  [[13, 9], [16.5, 9], [16.5, 15], [16.75, 15], [16.75, 13.75], [19, 16], [16.75, 18.25], [16.75, 17], [14.5, 17], [14.5, 11], [13, 11]],
  [[21, 19], [23, 19], [23, 23], [15.25, 23], [15.25, 24.25], [13, 22], [15.25, 19.75], [15.25, 21], [21, 21]],
];

function containsRoundedRect(x, y, rect) {
  if (x < rect.x || y < rect.y || x > rect.x + rect.width || y > rect.y + rect.height) return false;
  const dx = Math.max(rect.x + rect.radius - x, 0, x - (rect.x + rect.width - rect.radius));
  const dy = Math.max(rect.y + rect.radius - y, 0, y - (rect.y + rect.height - rect.radius));
  return dx * dx + dy * dy <= rect.radius * rect.radius;
}

function containsPolygon(x, y, points) {
  let inside = false;
  for (let current = 0, previous = points.length - 1; current < points.length; previous = current++) {
    const [ax, ay] = points[previous];
    const [bx, by] = points[current];
    if ((ay > y) !== (by > y) && x < ax + (bx - ax) * (y - ay) / (by - ay)) inside = !inside;
  }
  return inside;
}

function writeSvg() {
  const fill = color => `rgb(${color.join(',')})`;
  const shapes = [
    ...nodes.map(({ x, y, width, height, radius }) => `    <rect x="${x}" y="${y}" width="${width}" height="${height}" rx="${radius}"/>`),
    ...arrows.map(points => `    <polygon points="${points.map(point => point.join(',')).join(' ')}"/>`),
  ];
  const svg = [
    `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${viewSize} ${viewSize}">`,
    `  <rect width="${viewSize}" height="${viewSize}" rx="6" fill="${fill(background)}"/>`,
    `  <g fill="${fill(foreground)}">`,
    ...shapes,
    '  </g>',
    '</svg>',
    '',
  ];
  writeFileSync(destination + 'workflow.svg', svg.join('\n'));
}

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
  const samples = 3;
  const tile = { x: 0, y: 0, width: viewSize, height: viewSize, radius: 6 };
  const rows = [];
  for (let y = 0; y < size; y++) {
    const row = Buffer.alloc(1 + size * 4);
    for (let x = 0; x < size; x++) {
      let visible = 0; let ink = 0;
      for (let sy = 0; sy < samples; sy++) for (let sx = 0; sx < samples; sx++) {
        const px = (x + (sx + .5) / samples) * viewSize / size;
        const py = (y + (sy + .5) / samples) * viewSize / size;
        if (!maskable && !containsRoundedRect(px, py, tile)) continue;
        visible++;
        if (nodes.some(node => containsRoundedRect(px, py, node)) || arrows.some(points => containsPolygon(px, py, points))) ink++;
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
writeSvg();
for (const [name, size, maskable] of [['icon-192.png',192,false],['icon-512.png',512,false],['maskable-512.png',512,true],['apple-touch-icon.png',180,false]]) writeFileSync(destination + name, icon(size, maskable));
