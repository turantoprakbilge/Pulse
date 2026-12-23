/**
 * Generates crisp PNG (256, 128, 64, 48, 32, 24, 16) and multi-size ICO icons
 * for SysDeck (SignalDeck / SchnappDeck twin) using pure Node.js (zero deps).
 */
const fs = require('fs');
const path = require('path');
const zlib = require('zlib');

const OUT_DIRS = [
  path.join(__dirname),
  path.join(__dirname, '..', 'Pulse')
];

// CRC32 table for PNG chunks
const crcTable = new Uint32Array(256);
for (let n = 0; n < 256; n++) {
  let c = n;
  for (let k = 0; k < 8; k++) c = (c & 1) ? (0xedb88320 ^ (c >>> 1)) : (c >>> 1);
  crcTable[n] = c >>> 0;
}

function crc32(buf) {
  let c = 0xffffffff;
  for (let i = 0; i < buf.length; i++) c = crcTable[(c ^ buf[i]) & 0xff] ^ (c >>> 8);
  return (c ^ 0xffffffff) >>> 0;
}

function pngChunk(type, data) {
  const len = Buffer.alloc(4);
  len.writeUInt32BE(data.length, 0);
  const typeBuf = Buffer.from(type, 'ascii');
  const crcBuf = Buffer.alloc(4);
  crcBuf.writeUInt32BE(crc32(Buffer.concat([typeBuf, data])), 0);
  return Buffer.concat([len, typeBuf, data, crcBuf]);
}

function encodePNG(width, height, rgba) {
  const sig = Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]);
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(width, 0);
  ihdr.writeUInt32BE(height, 4);
  ihdr[8] = 8; // bit depth
  ihdr[9] = 6; // RGBA
  const stride = width * 4;
  const raw = Buffer.alloc((stride + 1) * height);
  for (let y = 0; y < height; y++) {
    raw[y * (stride + 1)] = 0;
    rgba.copy(raw, y * (stride + 1) + 1, y * stride, (y + 1) * stride);
  }
  return Buffer.concat([
    sig,
    pngChunk('IHDR', ihdr),
    pngChunk('IDAT', zlib.deflateSync(raw, { level: 9 })),
    pngChunk('IEND', Buffer.alloc(0))
  ]);
}

function clamp01(t) {
  return t < 0 ? 0 : t > 1 ? 1 : t;
}

function lerp(a, b, t) {
  return a + (b - a) * t;
}

function lerpColor(c1, c2, t) {
  return [lerp(c1[0], c2[0], t), lerp(c1[1], c2[1], t), lerp(c1[2], c2[2], t)];
}

function triGradient(c0, c1, c2, t, mid = 0.52) {
  t = clamp01(t);
  return t <= mid ? lerpColor(c0, c1, t / mid) : lerpColor(c1, c2, (t - mid) / (1 - mid));
}

function roundedRectSDF(x, y, cx, cy, halfW, halfH, r) {
  const dx = Math.abs(x - cx) - (halfW - r);
  const dy = Math.abs(y - cy) - (halfH - r);
  return Math.hypot(Math.max(dx, 0), Math.max(dy, 0)) + Math.min(Math.max(dx, dy), 0) - r;
}

function segDist(px, py, ax, ay, bx, by) {
  const vx = bx - ax;
  const vy = by - ay;
  const wx = px - ax;
  const wy = py - ay;
  const len2 = vx * vx + vy * vy;
  const t = len2 > 0 ? clamp01((wx * vx + wy * vy) / len2) : 0;
  return Math.hypot(px - (ax + vx * t), py - (ay + vy * t));
}

function smoothstep(e0, e1, x) {
  const t = clamp01((x - e0) / (e1 - e0));
  return t * t * (3 - 2 * t);
}

// Palette: cyan -> indigo -> emerald
const C_CYAN = [34, 211, 238];     // #22D3EE
const C_INDIGO = [129, 140, 248];  // #818CF8
const C_EMERALD = [52, 211, 153];  // #34D399
const C_CREAM = [244, 241, 234];   // #F4F1EA

// Normalized 256-space polyline for crisp pulse waveform
const WAVE_PTS = [
  [44, 138],
  [74, 138],
  [92, 110],
  [116, 178],
  [144, 82],
  [166, 154],
  [182, 138],
  [212, 138]
];

function compositeOver(dst, sr, sg, sb, sa) {
  const outA = sa + dst[3] * (1 - sa);
  if (outA <= 1e-6) return [0, 0, 0, 0];
  return [
    (sr * sa + dst[0] * dst[3] * (1 - sa)) / outA,
    (sg * sa + dst[1] * dst[3] * (1 - sa)) / outA,
    (sb * sa + dst[2] * dst[3] * (1 - sa)) / outA,
    outA
  ];
}

function sampleSysDeck256(u, v) {
  let px = [0, 0, 0, 0];

  // Outer rim rounded rect (6..250, rx=56)
  const dOuter = roundedRectSDF(u, v, 128, 128, 122, 122, 56);
  const aOuter = 1 - smoothstep(-0.7, 0.7, dOuter);
  if (aOuter <= 0.001) return px;

  // Diagonal gradient rim: #22D3EE -> #818CF8 -> #34D399
  const rimT = (u + v) / 512;
  const rimC = triGradient(C_CYAN, C_INDIGO, C_EMERALD, rimT, 0.52);
  px = compositeOver(px, rimC[0], rimC[1], rimC[2], aOuter);

  // Inner obsidian rounded rect (18..238, rx=45)
  const dInner = roundedRectSDF(u, v, 128, 128, 110, 110, 45);
  const aInner = 1 - smoothstep(-0.7, 0.7, dInner);
  if (aInner > 0.001) {
    // Radial obsidian bg matching SchnappDeck (#18222E -> #0E1217 -> #090B0E)
    const rBg = clamp01(Math.hypot(u - 84, v - 73) / 187);
    let bg = triGradient([24, 34, 46], [14, 18, 23], [9, 11, 14], rBg, 0.55);

    // Subtle top-left cyan glow
    const gA = Math.max(0, 1 - Math.hypot(u - 78, v - 88) / 115);
    bg = [bg[0] + C_CYAN[0] * gA * 0.16, bg[1] + C_CYAN[1] * gA * 0.16, bg[2] + C_CYAN[2] * gA * 0.16];

    // Subtle bottom-right emerald glow
    const gB = Math.max(0, 1 - Math.hypot(u - 180, v - 168) / 115);
    bg = [bg[0] + C_EMERALD[0] * gB * 0.18, bg[1] + C_EMERALD[1] * gB * 0.18, bg[2] + C_EMERALD[2] * gB * 0.18];

    px = compositeOver(px, Math.min(255, bg[0]), Math.min(255, bg[1]), Math.min(255, bg[2]), aInner);

    // Distance to pulse waveform
    let minD = 1e9;
    for (let i = 0; i < WAVE_PTS.length - 1; i++) {
      const d = segDist(u, v, WAVE_PTS[i][0], WAVE_PTS[i][1], WAVE_PTS[i + 1][0], WAVE_PTS[i + 1][1]);
      if (d < minD) minD = d;
    }

    const waveT = clamp01((u - 44) / 168);
    const waveC = triGradient(C_CYAN, C_INDIGO, C_EMERALD, waveT, 0.48);

    // Soft outer halo behind waveform for depth
    const aGlow = Math.max(0, 1 - minD / 28) * 0.22 * aInner;
    if (aGlow > 0.002) {
      px = compositeOver(px, waveC[0], waveC[1], waveC[2], aGlow * aGlow * 2.2);
    }

    // Crisp flat-vector main waveform stroke (radius 11 -> width 22, matches SchnappDeck pills)
    const aWave = (1 - smoothstep(10.2, 11.8, minD)) * aInner;
    if (aWave > 0.001) {
      px = compositeOver(px, waveC[0], waveC[1], waveC[2], aWave);
    }

    // Warm cream telemetry ping dot above primary peak (144, 52, r=14)
    const dDot = Math.hypot(u - 144, v - 52) - 14.0;
    const aDot = (1 - smoothstep(-0.8, 0.8, dDot)) * aInner;
    if (aDot > 0.001) {
      px = compositeOver(px, C_CREAM[0], C_CREAM[1], C_CREAM[2], aDot);
    }
  }

  return px;
}

function renderIcon(size) {
  const ss = size <= 48 ? 4 : size <= 128 ? 3 : 2;
  const buf = Buffer.alloc(size * size * 4);
  for (let y = 0; y < size; y++) {
    for (let x = 0; x < size; x++) {
      let r = 0, g = 0, b = 0, a = 0;
      for (let sy = 0; sy < ss; sy++) {
        const v = ((y + (sy + 0.5) / ss) / size) * 256;
        for (let sx = 0; sx < ss; sx++) {
          const u = ((x + (sx + 0.5) / ss) / size) * 256;
          const s = sampleSysDeck256(u, v);
          r += s[0] * s[3];
          g += s[1] * s[3];
          b += s[2] * s[3];
          a += s[3];
        }
      }
      const n = ss * ss;
      const outA = a / n;
      const idx = (y * size + x) * 4;
      if (outA > 1e-4) {
        buf[idx] = Math.round(Math.min(255, r / a));
        buf[idx + 1] = Math.round(Math.min(255, g / a));
        buf[idx + 2] = Math.round(Math.min(255, b / a));
        buf[idx + 3] = Math.round(Math.min(1, outA) * 255);
      }
    }
  }
  return encodePNG(size, size, buf);
}

function buildIcoFromPngs(entries) {
  const header = Buffer.alloc(6);
  header.writeUInt16LE(0, 0);
  header.writeUInt16LE(1, 2);
  header.writeUInt16LE(entries.length, 4);

  const dirEntries = [];
  let offset = 6 + entries.length * 16;
  for (const e of entries) {
    const dir = Buffer.alloc(16);
    dir[0] = e.size >= 256 ? 0 : e.size;
    dir[1] = e.size >= 256 ? 0 : e.size;
    dir.writeUInt16LE(1, 4);
    dir.writeUInt16LE(32, 6);
    dir.writeUInt32LE(e.png.length, 8);
    dir.writeUInt32LE(offset, 12);
    dirEntries.push(dir);
    offset += e.png.length;
  }
  return Buffer.concat([header, ...dirEntries, ...entries.map((e) => e.png)]);
}

const sizes = [16, 24, 32, 48, 64, 128, 256];
const rendered = sizes.map((sz) => ({ size: sz, png: renderIcon(sz) }));
const png256 = rendered.find((r) => r.size === 256).png;
const ico = buildIcoFromPngs(rendered);
const svgSrc = path.join(__dirname, 'sysdeck.svg');

for (const dir of OUT_DIRS) {
  if (!fs.existsSync(dir)) continue;
  fs.writeFileSync(path.join(dir, 'sysdeck-256.png'), png256);
  fs.writeFileSync(path.join(dir, 'sysdeck.ico'), ico);
  // Keep legacy filenames synced so any stale references also render SysDeck
  fs.writeFileSync(path.join(dir, 'pulse-256.png'), png256);
  fs.writeFileSync(path.join(dir, 'pulse.ico'), ico);
  if (path.resolve(dir) !== path.resolve(__dirname) && fs.existsSync(svgSrc)) {
    fs.copyFileSync(svgSrc, path.join(dir, 'sysdeck.svg'));
  }
  console.log('Wrote SysDeck icons to', dir, { png256: png256.length, ico: ico.length });
}
