// Self-contained QR Code (Model 2) encoder: byte mode, error correction levels L and M,
// versions 1-40 with automatic version choice and penalty-based mask selection.
// The extension is bundled without runtime node_modules, so this has no dependencies.

export type QrErrorCorrection = "L" | "M";

export type QrOptions = {
  ecc?: QrErrorCorrection;
  /** Smallest version to consider (1-40). */
  minVersion?: number;
  /** Force a mask pattern (0-7) instead of choosing the lowest penalty. */
  mask?: number;
};

export type QrCode = {
  version: number;
  size: number;
  ecc: QrErrorCorrection;
  mask: number;
  /** modules[y][x], true is a dark module. */
  modules: boolean[][];
};

// Index is the version (1-40); index 0 is unused.
const ECC_CODEWORDS_PER_BLOCK: Record<QrErrorCorrection, number[]> = {
  L: [-1, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22, 24, 28, 30, 28, 28, 28, 28, 30, 30, 26, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
  M: [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26, 26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28],
};
const ECC_BLOCK_COUNT: Record<QrErrorCorrection, number[]> = {
  L: [-1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 4, 6, 6, 6, 6, 7, 8, 8, 9, 9, 10, 12, 12, 12, 13, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 24, 25],
  M: [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16, 17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49],
};
const ECC_FORMAT_BITS: Record<QrErrorCorrection, number> = { L: 1, M: 0 };
const PAD_BYTES = [0xec, 0x11];

export function getQrBlockLayout(
  version: number,
  ecc: QrErrorCorrection
): { blocks: number; eccPerBlock: number; rawCodewords: number; dataCodewords: number } {
  const blocks = ECC_BLOCK_COUNT[ecc][version];
  const eccPerBlock = ECC_CODEWORDS_PER_BLOCK[ecc][version];
  const rawCodewords = Math.floor(getRawDataModules(version) / 8);
  return { blocks, eccPerBlock, rawCodewords, dataCodewords: rawCodewords - blocks * eccPerBlock };
}

/** Maximum number of bytes that fit in byte mode at the given version and level. */
export function getQrByteCapacity(version: number, ecc: QrErrorCorrection): number {
  const countBits = version < 10 ? 8 : 16;
  const dataBits = getQrBlockLayout(version, ecc).dataCodewords * 8;
  return Math.max(0, Math.floor((dataBits - 4 - countBits) / 8));
}

export function encodeQr(text: string, options: QrOptions = {}): QrCode {
  const ecc = options.ecc ?? "M";
  const bytes = Array.from(Buffer.from(text, "utf8"));
  let version = Math.max(1, Math.min(40, Math.floor(options.minVersion ?? 1)));
  while (getQrByteCapacity(version, ecc) < bytes.length) {
    version += 1;
    if (version > 40) {
      throw new RangeError("Text is too long for a QR code");
    }
  }
  const data = buildDataCodewords(bytes, version, ecc);
  const codewords = addEccAndInterleave(data, version, ecc);
  return buildQr(codewords, version, ecc, options.mask);
}

export function renderQrSvg(
  qr: QrCode,
  options: { border?: number; dark?: string; light?: string } = {}
): string {
  const border = options.border ?? 4;
  const dark = options.dark ?? "#000000";
  const light = options.light ?? "#ffffff";
  const dim = qr.size + border * 2;
  const parts: string[] = [];
  for (let y = 0; y < qr.size; y++) {
    for (let x = 0; x < qr.size; x++) {
      if (qr.modules[y][x]) {
        parts.push(`M${x + border},${y + border}h1v1h-1z`);
      }
    }
  }
  return (
    `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${dim} ${dim}" shape-rendering="crispEdges" role="img" aria-label="QR code">` +
    `<rect width="${dim}" height="${dim}" fill="${light}"/>` +
    `<path d="${parts.join("")}" fill="${dark}"/></svg>`
  );
}

function buildDataCodewords(bytes: number[], version: number, ecc: QrErrorCorrection): number[] {
  const bits: number[] = [];
  const append = (value: number, length: number) => {
    for (let i = length - 1; i >= 0; i--) {
      bits.push((value >>> i) & 1);
    }
  };
  append(0b0100, 4);
  append(bytes.length, version < 10 ? 8 : 16);
  for (const byte of bytes) {
    append(byte, 8);
  }
  const capacityBits = getQrBlockLayout(version, ecc).dataCodewords * 8;
  append(0, Math.min(4, capacityBits - bits.length));
  append(0, (8 - (bits.length % 8)) % 8);
  const data: number[] = [];
  for (let i = 0; i < bits.length; i += 8) {
    let value = 0;
    for (let j = 0; j < 8; j++) {
      value = (value << 1) | bits[i + j];
    }
    data.push(value);
  }
  for (let pad = 0; data.length < capacityBits / 8; pad ^= 1) {
    data.push(PAD_BYTES[pad]);
  }
  return data;
}

function addEccAndInterleave(data: number[], version: number, ecc: QrErrorCorrection): number[] {
  const { blocks: blockCount, eccPerBlock, rawCodewords } = getQrBlockLayout(version, ecc);
  const shortBlocks = blockCount - (rawCodewords % blockCount);
  const shortBlockLength = Math.floor(rawCodewords / blockCount);
  const divisor = reedSolomonDivisor(eccPerBlock);
  const blocks: number[][] = [];
  let offset = 0;
  for (let i = 0; i < blockCount; i++) {
    const length = shortBlockLength - eccPerBlock + (i < shortBlocks ? 0 : 1);
    const block = data.slice(offset, offset + length);
    offset += length;
    const check = reedSolomonRemainder(block, divisor);
    if (i < shortBlocks) {
      block.push(0); // placeholder so all blocks have equal length; skipped below
    }
    blocks.push(block.concat(check));
  }
  const result: number[] = [];
  for (let i = 0; i < blocks[0].length; i++) {
    blocks.forEach((block, j) => {
      if (i !== shortBlockLength - eccPerBlock || j >= shortBlocks) {
        result.push(block[i]);
      }
    });
  }
  return result;
}

function gfMultiply(x: number, y: number): number {
  let z = 0;
  for (let i = 7; i >= 0; i--) {
    z = (z << 1) ^ ((z >>> 7) * 0x11d);
    z ^= ((y >>> i) & 1) * x;
  }
  return z;
}

function reedSolomonDivisor(degree: number): number[] {
  const result = new Array<number>(degree).fill(0);
  result[degree - 1] = 1;
  let root = 1;
  for (let i = 0; i < degree; i++) {
    for (let j = 0; j < degree; j++) {
      result[j] = gfMultiply(result[j], root);
      if (j + 1 < degree) {
        result[j] ^= result[j + 1];
      }
    }
    root = gfMultiply(root, 0x02);
  }
  return result;
}

function reedSolomonRemainder(data: number[], divisor: number[]): number[] {
  const result = new Array<number>(divisor.length).fill(0);
  for (const byte of data) {
    const factor = byte ^ (result.shift() as number);
    result.push(0);
    divisor.forEach((coefficient, i) => {
      result[i] ^= gfMultiply(coefficient, factor);
    });
  }
  return result;
}

function getRawDataModules(version: number): number {
  let result = (16 * version + 128) * version + 64;
  if (version >= 2) {
    const alignCount = Math.floor(version / 7) + 2;
    result -= (25 * alignCount - 10) * alignCount - 55;
    if (version >= 7) {
      result -= 36;
    }
  }
  return result;
}

function getAlignmentPositions(version: number): number[] {
  if (version === 1) {
    return [];
  }
  const count = Math.floor(version / 7) + 2;
  const size = version * 4 + 17;
  const step =
    version === 32 ? 26 : Math.ceil((version * 4 + 4) / (count * 2 - 2)) * 2;
  const positions = [6];
  for (let pos = size - 7; positions.length < count; pos -= step) {
    positions.splice(1, 0, pos);
  }
  return positions;
}

function buildQr(
  codewords: number[],
  version: number,
  ecc: QrErrorCorrection,
  forcedMask: number | undefined
): QrCode {
  const size = version * 4 + 17;
  const modules: boolean[][] = Array.from({ length: size }, () => new Array<boolean>(size).fill(false));
  const isFunction: boolean[][] = Array.from({ length: size }, () => new Array<boolean>(size).fill(false));
  const setFunction = (x: number, y: number, dark: boolean) => {
    modules[y][x] = dark;
    isFunction[y][x] = true;
  };

  const drawFinder = (cx: number, cy: number) => {
    for (let dy = -4; dy <= 4; dy++) {
      for (let dx = -4; dx <= 4; dx++) {
        const x = cx + dx;
        const y = cy + dy;
        if (x >= 0 && x < size && y >= 0 && y < size) {
          const distance = Math.max(Math.abs(dx), Math.abs(dy));
          setFunction(x, y, distance !== 2 && distance !== 4);
        }
      }
    }
  };
  const drawAlignment = (cx: number, cy: number) => {
    for (let dy = -2; dy <= 2; dy++) {
      for (let dx = -2; dx <= 2; dx++) {
        setFunction(cx + dx, cy + dy, Math.max(Math.abs(dx), Math.abs(dy)) !== 1);
      }
    }
  };
  const drawFormat = (mask: number) => {
    const formatData = (ECC_FORMAT_BITS[ecc] << 3) | mask;
    let remainder = formatData;
    for (let i = 0; i < 10; i++) {
      remainder = (remainder << 1) ^ ((remainder >>> 9) * 0x537);
    }
    const bits = ((formatData << 10) | remainder) ^ 0x5412;
    const bit = (i: number) => ((bits >>> i) & 1) !== 0;
    for (let i = 0; i <= 5; i++) {
      setFunction(8, i, bit(i));
    }
    setFunction(8, 7, bit(6));
    setFunction(8, 8, bit(7));
    setFunction(7, 8, bit(8));
    for (let i = 9; i < 15; i++) {
      setFunction(14 - i, 8, bit(i));
    }
    for (let i = 0; i < 8; i++) {
      setFunction(size - 1 - i, 8, bit(i));
    }
    for (let i = 8; i < 15; i++) {
      setFunction(8, size - 15 + i, bit(i));
    }
    setFunction(8, size - 8, true);
  };

  for (let i = 0; i < size; i++) {
    setFunction(6, i, i % 2 === 0);
    setFunction(i, 6, i % 2 === 0);
  }
  drawFinder(3, 3);
  drawFinder(size - 4, 3);
  drawFinder(3, size - 4);
  const alignment = getAlignmentPositions(version);
  const last = alignment.length - 1;
  alignment.forEach((cx, i) => {
    alignment.forEach((cy, j) => {
      if (!((i === 0 && j === 0) || (i === 0 && j === last) || (i === last && j === 0))) {
        drawAlignment(cx, cy);
      }
    });
  });
  drawFormat(0); // reserves the format area; redrawn with the real mask below
  if (version >= 7) {
    let remainder = version;
    for (let i = 0; i < 12; i++) {
      remainder = (remainder << 1) ^ ((remainder >>> 11) * 0x1f25);
    }
    const bits = (version << 12) | remainder;
    for (let i = 0; i < 18; i++) {
      const dark = ((bits >>> i) & 1) !== 0;
      const a = size - 11 + (i % 3);
      const b = Math.floor(i / 3);
      setFunction(a, b, dark);
      setFunction(b, a, dark);
    }
  }

  // Zigzag placement of data and ECC codewords.
  let bitIndex = 0;
  for (let right = size - 1; right >= 1; right -= 2) {
    if (right === 6) {
      right = 5;
    }
    for (let vert = 0; vert < size; vert++) {
      for (let j = 0; j < 2; j++) {
        const x = right - j;
        const upward = ((right + 1) & 2) === 0;
        const y = upward ? size - 1 - vert : vert;
        if (!isFunction[y][x] && bitIndex < codewords.length * 8) {
          modules[y][x] = ((codewords[bitIndex >>> 3] >>> (7 - (bitIndex & 7))) & 1) !== 0;
          bitIndex++;
        }
      }
    }
  }

  const applyMask = (mask: number) => {
    for (let y = 0; y < size; y++) {
      for (let x = 0; x < size; x++) {
        if (!isFunction[y][x] && maskApplies(mask, x, y)) {
          modules[y][x] = !modules[y][x];
        }
      }
    }
  };

  let chosen = forcedMask;
  if (chosen === undefined) {
    let bestPenalty = Infinity;
    chosen = 0;
    for (let mask = 0; mask < 8; mask++) {
      applyMask(mask);
      drawFormat(mask);
      const penalty = getPenaltyScore(modules);
      if (penalty < bestPenalty) {
        bestPenalty = penalty;
        chosen = mask;
      }
      applyMask(mask); // XOR again to undo
    }
  } else if (!Number.isInteger(chosen) || chosen < 0 || chosen > 7) {
    throw new RangeError("Mask must be 0-7");
  }
  applyMask(chosen);
  drawFormat(chosen);
  return { version, size, ecc, mask: chosen, modules };
}

export function maskApplies(mask: number, x: number, y: number): boolean {
  switch (mask) {
    case 0: return (x + y) % 2 === 0;
    case 1: return y % 2 === 0;
    case 2: return x % 3 === 0;
    case 3: return (x + y) % 3 === 0;
    case 4: return (Math.floor(x / 3) + Math.floor(y / 2)) % 2 === 0;
    case 5: return ((x * y) % 2) + ((x * y) % 3) === 0;
    case 6: return (((x * y) % 2) + ((x * y) % 3)) % 2 === 0;
    case 7: return (((x + y) % 2) + ((x * y) % 3)) % 2 === 0;
    default: throw new RangeError("Mask must be 0-7");
  }
}

export function getPenaltyScore(modules: boolean[][]): number {
  const size = modules.length;
  let penalty = 0;
  let dark = 0;

  const scoreLine = (line: boolean[]) => {
    // Rule 1: runs of five or more same-colored modules.
    let run = 1;
    for (let i = 1; i <= line.length; i++) {
      if (i < line.length && line[i] === line[i - 1]) {
        run++;
      } else {
        if (run >= 5) {
          penalty += 3 + (run - 5);
        }
        run = 1;
      }
    }
    // Rule 3: 1:1:3:1:1 finder-like pattern with four light modules on either side
    // (the quiet zone counts as light).
    const padded = [false, false, false, false, ...line, false, false, false, false];
    const core = [true, false, true, true, true, false, true];
    for (let i = 4; i + core.length + 4 <= padded.length; i++) {
      if (core.every((value, k) => padded[i + k] === value)) {
        if (!padded.slice(i - 4, i).some(Boolean)) {
          penalty += 40;
        }
        if (!padded.slice(i + 7, i + 11).some(Boolean)) {
          penalty += 40;
        }
      }
    }
  };

  for (let y = 0; y < size; y++) {
    scoreLine(modules[y]);
    for (let x = 0; x < size; x++) {
      if (modules[y][x]) {
        dark++;
      }
    }
  }
  for (let x = 0; x < size; x++) {
    scoreLine(modules.map((row) => row[x]));
  }
  // Rule 2: 2x2 blocks of the same color.
  for (let y = 0; y < size - 1; y++) {
    for (let x = 0; x < size - 1; x++) {
      const color = modules[y][x];
      if (color === modules[y][x + 1] && color === modules[y + 1][x] && color === modules[y + 1][x + 1]) {
        penalty += 3;
      }
    }
  }
  // Rule 4: balance of dark modules.
  const total = size * size;
  const k = Math.ceil(Math.abs(dark * 20 - total * 10) / total) - 1;
  penalty += k * 10;
  return penalty;
}
