/* PaperTodo Mobile — Self-Contained ISO/IEC 18004 QR Code Encoder (Versions 1–10, EC Level L)
 * Mirrors PC PaperTodo's QrCodeRenderer.cs so paired phones can display scannable pairing QR codes
 * offline with zero external dependencies. */
(function (global) {
  'use strict';

  const SPECS_L = [
    { v: 1, total: 26, ec: 7, g1b: 1, g1d: 19, g2b: 0, g2d: 0, align: [] },
    { v: 2, total: 44, ec: 10, g1b: 1, g1d: 34, g2b: 0, g2d: 0, align: [6, 18] },
    { v: 3, total: 70, ec: 15, g1b: 1, g1d: 55, g2b: 0, g2d: 0, align: [6, 22] },
    { v: 4, total: 100, ec: 20, g1b: 1, g1d: 80, g2b: 0, g2d: 0, align: [6, 26] },
    { v: 5, total: 134, ec: 26, g1b: 1, g1d: 108, g2b: 0, g2d: 0, align: [6, 30] },
    { v: 6, total: 172, ec: 18, g1b: 2, g1d: 68, g2b: 0, g2d: 0, align: [6, 34] },
    { v: 7, total: 196, ec: 20, g1b: 2, g1d: 78, g2b: 0, g2d: 0, align: [6, 22, 38] },
    { v: 8, total: 242, ec: 24, g1b: 2, g1d: 97, g2b: 0, g2d: 0, align: [6, 24, 42] },
    { v: 9, total: 292, ec: 30, g1b: 2, g1d: 116, g2b: 0, g2d: 0, align: [6, 26, 46] },
    { v: 10, total: 346, ec: 18, g1b: 2, g1d: 68, g2b: 2, g2d: 69, align: [6, 28, 50] }
  ];

  const VERSION_INFO_BITS = [0, 0, 0, 0, 0, 0, 0, 0x07C94, 0x085BC, 0x09A99, 0x0A4D3];
  const FORMAT_INFO_L = [0x77C4, 0x72F3, 0x7DAA, 0x789D, 0x662F, 0x6318, 0x6C41, 0x6976];

  const GF_EXP = new Uint8Array(512);
  const GF_LOG = new Uint8Array(256);
  (function initGalois() {
    let x = 1;
    for (let i = 0; i < 255; i++) {
      GF_EXP[i] = x;
      GF_LOG[x] = i;
      x <<= 1;
      if (x & 0x100) x ^= 0x11D;
    }
    for (let i = 255; i < 512; i++) GF_EXP[i] = GF_EXP[i - 255];
  })();

  function gfMul(a, b) {
    return (a === 0 || b === 0) ? 0 : GF_EXP[GF_LOG[a] + GF_LOG[b]];
  }

  function buildRsGenerator(degree) {
    let poly = new Uint8Array([1]);
    for (let i = 0; i < degree; i++) {
      const next = new Uint8Array(poly.length + 1);
      const factor = GF_EXP[i];
      for (let j = 0; j < poly.length; j++) {
        next[j] ^= poly[j];
        next[j + 1] ^= gfMul(poly[j], factor);
      }
      poly = next;
    }
    return poly;
  }

  function computeRsRemainder(data, gen) {
    const ecLen = gen.length - 1;
    const rem = new Uint8Array(ecLen);
    for (let i = 0; i < data.length; i++) {
      const factor = data[i] ^ rem[0];
      rem.copyWithin(0, 1);
      rem[ecLen - 1] = 0;
      if (factor !== 0) {
        for (let j = 0; j < ecLen; j++) {
          rem[j] ^= gfMul(gen[j + 1], factor);
        }
      }
    }
    return rem;
  }

  function buildInterleavedCodewords(dataBytes, spec) {
    const totalData = spec.g1b * spec.g1d + spec.g2b * spec.g2d;
    const bits = [];
    const appendBits = (val, count) => {
      for (let i = count - 1; i >= 0; i--) bits.push(((val >> i) & 1) !== 0 ? 1 : 0);
    };

    appendBits(0b0100, 4);
    appendBits(dataBytes.length, spec.v <= 9 ? 8 : 16);
    for (let i = 0; i < dataBytes.length; i++) appendBits(dataBytes[i], 8);

    const remaining = totalData * 8 - bits.length;
    appendBits(0, Math.min(4, remaining));
    while (bits.length % 8 !== 0) bits.push(0);

    const padded = [];
    for (let i = 0; i < bits.length; i += 8) {
      let val = 0;
      for (let b = 0; b < 8; b++) val = (val << 1) | bits[i + b];
      padded.push(val);
    }
    let toggle = true;
    while (padded.length < totalData) {
      padded.push(toggle ? 0xEC : 0x11);
      toggle = !toggle;
    }

    const gen = buildRsGenerator(spec.ec);
    const dataBlocks = [];
    const ecBlocks = [];
    let cur = 0;
    for (let i = 0; i < spec.g1b; i++) {
      const blk = new Uint8Array(padded.slice(cur, cur + spec.g1d));
      cur += spec.g1d;
      dataBlocks.push(blk);
      ecBlocks.push(computeRsRemainder(blk, gen));
    }
    for (let i = 0; i < spec.g2b; i++) {
      const blk = new Uint8Array(padded.slice(cur, cur + spec.g2d));
      cur += spec.g2d;
      dataBlocks.push(blk);
      ecBlocks.push(computeRsRemainder(blk, gen));
    }

    const out = new Uint8Array(spec.total);
    let pos = 0;
    const maxLen = Math.max(spec.g1d, spec.g2d);
    for (let i = 0; i < maxLen; i++) {
      for (const blk of dataBlocks) {
        if (i < blk.length) out[pos++] = blk[i];
      }
    }
    for (let i = 0; i < spec.ec; i++) {
      for (const ec of ecBlocks) {
        out[pos++] = ec[i];
      }
    }
    return out;
  }

  function makeGrid(n) {
    return new Uint8Array(n * n);
  }

  function drawFunctionPatterns(m, fn, n, spec) {
    const setFn = (x, y, dark) => {
      if (x < 0 || y < 0 || x >= n || y >= n) return;
      m[y * n + x] = dark ? 1 : 0;
      fn[y * n + x] = 1;
    };
    const drawFinder = (ox, oy) => {
      for (let dy = -1; dy <= 7; dy++) {
        for (let dx = -1; dx <= 7; dx++) {
          const x = ox + dx;
          const y = oy + dy;
          if (x < 0 || y < 0 || x >= n || y >= n) continue;
          const inOuter = dx >= 0 && dx <= 6 && dy >= 0 && dy <= 6;
          const onBorder = dx === 0 || dx === 6 || dy === 0 || dy === 6;
          const inCore = dx >= 2 && dx <= 4 && dy >= 2 && dy <= 4;
          setFn(x, y, inOuter && (onBorder || inCore));
        }
      }
    };

    drawFinder(0, 0);
    drawFinder(n - 7, 0);
    drawFinder(0, n - 7);

    for (let i = 8; i < n - 8; i++) {
      const dark = i % 2 === 0;
      setFn(i, 6, dark);
      setFn(6, i, dark);
    }

    const c = spec.align;
    for (let i = 0; i < c.length; i++) {
      for (let j = 0; j < c.length; j++) {
        if ((i === 0 && j === 0) || (i === 0 && j === c.length - 1) || (i === c.length - 1 && j === 0)) continue;
        const cx = c[i];
        const cy = c[j];
        for (let dy = -2; dy <= 2; dy++) {
          for (let dx = -2; dx <= 2; dx++) {
            setFn(cx + dx, cy + dy, Math.max(Math.abs(dx), Math.abs(dy)) !== 1);
          }
        }
      }
    }

    setFn(8, n - 8, true);

    for (let i = 0; i <= 8; i++) {
      if (i !== 6) {
        fn[8 * n + i] = 1;
        fn[i * n + 8] = 1;
      }
    }
    for (let i = n - 8; i < n; i++) {
      fn[8 * n + i] = 1;
      fn[i * n + 8] = 1;
    }

    if (spec.v >= 7) {
      for (let i = 0; i < 6; i++) {
        for (let j = 0; j < 3; j++) {
          fn[i * n + (n - 11 + j)] = 1;
          fn[(n - 11 + j) * n + i] = 1;
        }
      }
    }
  }

  function placeDataBits(m, fn, n, codewords) {
    let bitIdx = 0;
    const totalBits = codewords.length * 8;
    let upward = true;
    for (let right = n - 1; right >= 1; right -= 2) {
      if (right === 6) right = 5;
      for (let step = 0; step < n; step++) {
        const y = upward ? (n - 1 - step) : step;
        for (let off = 0; off < 2; off++) {
          const x = right - off;
          if (fn[y * n + x]) continue;
          let dark = 0;
          if (bitIdx < totalBits) {
            dark = ((codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1);
            bitIdx++;
          }
          m[y * n + x] = dark;
        }
      }
      upward = !upward;
    }
  }

  function applyMask(m, fn, n, mask) {
    for (let y = 0; y < n; y++) {
      for (let x = 0; x < n; x++) {
        if (fn[y * n + x]) continue;
        let flip = false;
        switch (mask) {
          case 0: flip = ((x + y) % 2) === 0; break;
          case 1: flip = (y % 2) === 0; break;
          case 2: flip = (x % 3) === 0; break;
          case 3: flip = ((x + y) % 3) === 0; break;
          case 4: flip = ((Math.floor(y / 2) + Math.floor(x / 3)) % 2) === 0; break;
          case 5: flip = (((x * y) % 2) + ((x * y) % 3)) === 0; break;
          case 6: flip = ((((x * y) % 2) + ((x * y) % 3)) % 2) === 0; break;
          default: flip = ((((x + y) % 2) + ((x * y) % 3)) % 2) === 0; break;
        }
        if (flip) m[y * n + x] ^= 1;
      }
    }
  }

  function drawFormatInfo(m, n, bits) {
    const bit = (idx) => ((bits >> idx) & 1);
    for (let i = 0; i <= 5; i++) m[8 * n + i] = bit(14 - i);
    m[8 * n + 7] = bit(8);
    m[8 * n + 8] = bit(7);
    m[7 * n + 8] = bit(6);
    for (let i = 0; i <= 5; i++) m[(5 - i) * n + 8] = bit(5 - i);

    for (let i = 0; i <= 6; i++) m[(n - 1 - i) * n + 8] = bit(14 - i);
    for (let i = 0; i <= 7; i++) m[8 * n + (n - 8 + i)] = bit(7 - i);
  }

  function drawVersionInfo(m, n, bits) {
    for (let i = 0; i < 18; i++) {
      const dark = (bits >> i) & 1;
      const r = Math.floor(i / 3);
      const c = n - 11 + (i % 3);
      m[r * n + c] = dark;
      m[c * n + r] = dark;
    }
  }

  function computePenalty(m, n) {
    let penalty = 0;
    for (let y = 0; y < n; y++) {
      let run = 1;
      for (let x = 1; x < n; x++) {
        if (m[y * n + x] === m[y * n + x - 1]) run++;
        else { if (run >= 5) penalty += 3 + (run - 5); run = 1; }
      }
      if (run >= 5) penalty += 3 + (run - 5);
    }
    for (let x = 0; x < n; x++) {
      let run = 1;
      for (let y = 1; y < n; y++) {
        if (m[y * n + x] === m[(y - 1) * n + x]) run++;
        else { if (run >= 5) penalty += 3 + (run - 5); run = 1; }
      }
      if (run >= 5) penalty += 3 + (run - 5);
    }
    for (let y = 0; y < n - 1; y++) {
      for (let x = 0; x < n - 1; x++) {
        const c = m[y * n + x];
        if (m[y * n + x + 1] === c && m[(y + 1) * n + x] === c && m[(y + 1) * n + x + 1] === c) penalty += 3;
      }
    }
    let darkCount = 0;
    for (let i = 0; i < m.length; i++) if (m[i]) darkCount++;
    const percent = Math.floor((darkCount * 100) / (n * n));
    penalty += Math.floor(Math.abs(percent - 50) / 5) * 10;
    return penalty;
  }

  function encode(text) {
    const data = new TextEncoder().encode(String(text || ''));
    let chosen = null;
    for (const spec of SPECS_L) {
      const cap = spec.g1b * spec.g1d + spec.g2b * spec.g2d;
      const countBits = spec.v <= 9 ? 8 : 16;
      if (4 + countBits + data.length * 8 <= cap * 8) {
        chosen = spec;
        break;
      }
    }
    if (!chosen) throw new Error('QR payload exceeds Version 10-L capacity (271 bytes).');

    const codewords = buildInterleavedCodewords(data, chosen);
    const n = chosen.v * 4 + 17;
    const base = makeGrid(n);
    const fn = makeGrid(n);
    drawFunctionPatterns(base, fn, n, chosen);
    placeDataBits(base, fn, n, codewords);

    let bestPenalty = Infinity;
    let best = null;
    for (let mask = 0; mask < 8; mask++) {
      const cand = base.slice();
      applyMask(cand, fn, n, mask);
      drawFormatInfo(cand, n, FORMAT_INFO_L[mask]);
      if (chosen.v >= 7) drawVersionInfo(cand, n, VERSION_INFO_BITS[chosen.v]);
      const p = computePenalty(cand, n);
      if (p < bestPenalty) {
        bestPenalty = p;
        best = cand;
      }
    }
    return { size: n, version: chosen.v, modules: best };
  }

  function renderToCanvas(canvas, text, opts) {
    const options = Object.assign({ dark: '#2E251E', light: '#FFFBF2', quietZone: 3, targetPx: 260 }, opts || {});
    const { size, modules } = encode(text);
    const totalMods = size + options.quietZone * 2;
    const scale = Math.max(4, Math.floor((options.targetPx * (global.devicePixelRatio || 1)) / totalMods));
    const dim = totalMods * scale;
    canvas.width = dim;
    canvas.height = dim;
    const ctx = canvas.getContext('2d');
    ctx.fillStyle = options.light;
    ctx.fillRect(0, 0, dim, dim);
    ctx.fillStyle = options.dark;
    for (let y = 0; y < size; y++) {
      for (let x = 0; x < size; x++) {
        if (modules[y * size + x]) {
          ctx.fillRect((x + options.quietZone) * scale, (y + options.quietZone) * scale, scale, scale);
        }
      }
    }
    return { size, dim };
  }

  global.PaperTodoQrEncode = { encode, renderToCanvas };
})(typeof window !== 'undefined' ? window : globalThis);
