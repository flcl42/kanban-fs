const assert = require("assert/strict");
const crypto = require("crypto");
const {
  encodeQr,
  getQrBlockLayout,
  getQrByteCapacity,
  renderQrSvg,
} = require("../out/qr-code.js");

// ---------------------------------------------------------------------------
// 1. Reference matrices produced by an independent encoder (Python segno 1.6.6,
//    byte mode, mask 0). For every version 1-40 and level L/M the input fills the
//    symbol to its exact byte capacity, so this checks version selection, block
//    layout, Reed-Solomon, interleaving, function patterns and format/version info.
//    The SHA-256 is over the row-major "0"/"1" module string.
// ---------------------------------------------------------------------------
const REFERENCE_HASHES = {
  L1: "cc11a2150b088bc63b42bfaa88a7a62a17e192362a871dc76dd518fa02b5a5df",
  L2: "ccaaf14c7766cd2b070afe35916382da848fb67e44ceb980fc4c8d4c7bf9b056",
  L3: "fb516de8b707661ad184494293e791f0ae55e5c73b8f1d5e8e8912018b51bfd4",
  L4: "ee418b87d31461e4d88c42a9127faa0d4d6c940aac86348495a72064f5b81058",
  L5: "cf5e93950923d08c380f4eea23ece327002575ab466f0d10c059452bc472e0b0",
  L6: "498c0753c425162150fe91710de05eef7c001d9ad42350347baf2a227bee1363",
  L7: "28e3b3fe43016ad7261002dac67ad4bf5eb1e59d2ae8bf264ab963a4a7c9aff1",
  L8: "622bb59ba7edef24505014f62e6067c1e1acb860c3aaa36c25cd81a932cec99e",
  L9: "6828b078db6b3ff025fa1ff44faa80278230d70b6c9214fcc191c14c57d2dd64",
  L10: "ef3d21337111a93f6c805b26be6237b1f870bd8437418164bcee1648f2354d4e",
  L11: "a4ac0d37eb30679eade77a7654bbe2627893eb3f81304d8e74fe4cba9f93bce5",
  L12: "9ad118a88f885de3243d813c3be052684a0546ddb17680306f748aed3591d0c7",
  L13: "fa08ed183a6797bc3fd880ee3936b36d0df6e3149961f0df2c0ed9dc00c6f316",
  L14: "b906511af86511825be228745c3781bf62594f83c05e19120c30ae8882040c8b",
  L15: "c3dd0ff335beff411e001f0ba7e14e25d9d3550d88b03ae82bb799ff0eaeb7a3",
  L16: "1cb53a5c287b79c0dbff2e7868b65fffa0f322f67a17bd1d9e856544397dbc7b",
  L17: "b024451f945ca81d4912c56f2780a79ffc8263c51d6b46845ce05ffc0fc2864e",
  L18: "5094d9ec69217e971f9a710fe56113beca0933a817537483b42e39eac81ce7be",
  L19: "59571757b7b18a583d8871389dce8f1c656994a56ed2937a4b28ba5c62abe61b",
  L20: "0c583ceed3d0a8a1929b00f69154b7243169ad2c85ce922d0d10a5056f5103af",
  L21: "26e0dc19f35631fa3f5a4e80cf129386bebf3ab9bc95e24dc19fe900d48dc382",
  L22: "ee920c2510cdad311a25792d3e7a1e3b60b3eed5da443295d161d0d3e97bb2d8",
  L23: "08000a9d92f7e8c7bcf7ed30adcc76c7dc1ae30260e09fcf93d612ea3ede9e1e",
  L24: "c5b19dd6abdb0906c491193cdf922ce4dcc1713eba0dc6637b185a469d55aa59",
  L25: "6d3cea97c49f7d6d7f6e478e19ee230de22a162cc4d9d6407b2b1706807ea3f2",
  L26: "e29f0bd52e2ec75b53408d82eb496638a26525ae5a1f7e9fe279bb3b9a48979b",
  L27: "7bb99015c5885a32d19e2ca10b228baa2a1275e2a4defb06969e512699041683",
  L28: "2a3cc132f14d6da1aca21a5ea2a12e0efed0813887b44a9fde56df23ec85d2d8",
  L29: "ee11f7a2538ca08029eb93e92df5c8f05d3ec2c0bc09b69e77468438c83a475c",
  L30: "1ab3c210bcc226c6897efae47f8c047d8066129a7133b857a49f0d28c632b93f",
  L31: "2c73ad05aefde47dbeff5d80d6475448b896f7d9a8355b168a8a85231a282320",
  L32: "4ab1767291065005409e2549c5a914b5282525a8e2cf38661a02a1d63941bb3b",
  L33: "de7d537612342df9d074fc8d3441eeaa29e516bb7bc713f6998ad27a2c4dda96",
  L34: "666271094d25a238160fae8441eb3c2090275c45c5475099c593823d603f93ac",
  L35: "9a99b8d6b880257023eb61595b5d70dfa4ac7b8b6ab3f0dad47d34967909b787",
  L36: "15e3388ac95c76059cff54f411265635fe05442b55ac4cf3036068bacbca24c0",
  L37: "acb09561be7af16d5071256e44418b1b8c2d3fbe7e29e08e2a6c6e4d64404b1f",
  L38: "28bc8933ae777087b54f9ceae898d6753f46a14aaa7949bc44791d03ee50a092",
  L39: "3dbe89435460ef45d400f609390dab7b69335f0a9491f8466a4df4a26519dc75",
  L40: "1aa88964314bc9f27eba2d3bc506a0d38a94cc574b7bae8dc70881ce58676f71",
  M1: "abd555b2ddd1c69f8b30a0fe7883fd89e3f7add27cf8a70de6eaca0ac01b1cdd",
  M2: "6a59fb3d6307a065ee6a814643d0047ba9664ecd53cedaab304318b3d75e8ee4",
  M3: "cfffae052f7403d9ea1bd19c76a8df9f5964a5a5e023c80c40cb20ce3dc94b24",
  M4: "c8974a402035b86cf62713fb008dc51be569ad3b7284bf051b182b22b833d1f2",
  M5: "4ab0e75ec1f3eedeccce449fcc0b8932f9623d039a49350213504a57a278eb26",
  M6: "6cb6f464ac3f9eb3dff55985d599bf3bc6ee863598ba3d95cd8a3cdbe025d82e",
  M7: "a4d7c35338d0e24889a20f8f02a955677440100ffafee5c0ed0a369510eb19b2",
  M8: "e8dd818b7c5fcb1411cbe9f6b080d0be01c77d0dd2fde05c924cc378cf50af94",
  M9: "5fdc8143e5b93e75483d642850624437fe5350bf1ceddbe045df508c5407f122",
  M10: "de60c1841bfaac408ace19044d936cfb81cb0468eb64f422131062b78db701c0",
  M11: "336e934a9660441524b6877d7473146a956c1cb73ac9246d8fb5bf6df46728b2",
  M12: "3ce7d8a4e672d5cea4ddc47b519286770810cf72c1ca4f4c63f20111218bacee",
  M13: "ec206088a20b146282bb76bfd6ef9b454f814a631a5c72e4df07cf7dc2b41462",
  M14: "d28cf7c3424eb0406c4dc0e7d3f8a4f5760f400dd08a2dcfd1305462d1fade07",
  M15: "6a04d88e2779826c98e38247b62bbc576724d87c514641a73faa9f407a755260",
  M16: "567d23f7c2882f8e0ced859a5cb2cbb6aaf459b5902174221d10a21c709442b6",
  M17: "9c13b531f65694dea64f35e5503ef316e799642896ef606cca6bef8d159f872d",
  M18: "d1ebf06f5e0ab4b8a3c118c68ac955de799309a2acc5beba01303c69082afeac",
  M19: "ce915cf03aa3e236db14731ffc5b353c9196b9323c8c9d3f86d707d7a3ec79e3",
  M20: "71aca21160a5d1fade62132e0ca0fbbc6297aed3d2e03990142460b6c36cced3",
  M21: "910da2130b30d75214ce9c1d251bae9400c6cfffd12445ac1ffc903dea1a4a3d",
  M22: "6b9e0444e8fd5006f9764a3aa6ec9248629fba36dd5ee57cdab207f884f98657",
  M23: "495fe447e2a96d602294d2c9fac0c697a7996a87ced4c6f3f54ed98737bb6cb9",
  M24: "3b60f0b2f096becfaabe438d3ddde59d05e7efc960036281ce662b3daec965ab",
  M25: "cd486b728395809431b03fcff25f0503ddd8c9fec75afed52f5f4f03a4d179fb",
  M26: "ffc8d137730c4e4ed9736d83fc2808df068dfe32f6f7c3c41b6d0c8dad825bbc",
  M27: "78597d7f5146e963ee2d78820cd5dd0c80f1a3b7ac1b9a51cb724187c1b8ba82",
  M28: "e8f717fb225c880fc24586eb3a3f558d5acb11e68bfa0be719358870f9683036",
  M29: "78a44356994ba44ab6bbdfac51c774dd4d5c3f48afbc053391819d6b3a3866ba",
  M30: "bbd872d71330e0bbe8283bc6a89a7a557f3e0ac1f3543219e95d353fc13f8d5b",
  M31: "f512963a5ec3bc2685cf17115d93b0052443641bf012232607b2d948f908fa9e",
  M32: "c44e39c4f5512d3e8380aa1292bec892a5bfdcc074aeebc9a784843891c26528",
  M33: "79e93513d156bfe37d0edfeb522dedca17a70a7c3c65b33ac5f25c4f3f2fd8fd",
  M34: "599600346050237299553a951bc609c5f9c68df124062654d8573905a3b283c8",
  M35: "5e10e5d115e405e5902d27551cda572749df9804d6c9dbb7517a67afb7507a7a",
  M36: "e4ec918ce548124d43d6c1bc1c92653a625705f80da11f6e4a39fa097db4859b",
  M37: "2f1d53d60f505b4bb9de402790aa5ac3a3de1093c2229cd0d18a46abdfe5925a",
  M38: "dfd70cd8ac12e4785daa81785733251dc2336819fe6ceeb60ce8122cb81cbdb9",
  M39: "d6c0b753b03dc111b41443f485ff69e0addaf30db07107e95d0fc04ad410c1d9",
  M40: "488d5b860ed9fed65b7cd7d5a586e0b9b44e469fe85bad829fe769ae7d6bb387",
};

function referenceText(length) {
  let text = "";
  for (let i = 0; i < length; i++) {
    text += String.fromCharCode(32 + ((i * i * 31 + i * 17) % 95));
  }
  return text;
}

function moduleHash(qr) {
  const bits = qr.modules.map((row) => row.map((dark) => (dark ? "1" : "0")).join("")).join("");
  return crypto.createHash("sha256").update(bits).digest("hex");
}

// Second independent encoder (Python qrcode, mask 0) for inputs that do not fill the
// symbol, so terminator and pad-byte handling are checked too. Entries are
// [version, sha256].
const PARTIAL_REFERENCES = {
  helloL: [1, "e86a3b95c70fb4db0264374d8dc0c43578624d0e4fe158d417c1becc796ded39"],
  helloM: [1, "99ccedcf0d82e92a63894c8b42e405a3ac50eafa33ee2ce68fa895813fdcb386"],
  x300L: [11, "d0e99d48c1aa34f5c390f2c63a707bac6f4137ba3bfc2ecf73ea5631a1f3680b"],
  x300M: [13, "1b0ce35009886d141b2800ee67e997155ea1eb28e586cb0e5ca6fe1176fa9bd4"],
  uri1L: [12, "f55a9cef12bb7fc50edc9e228a8d2e614cd685168689bcfe1e376208d7115aa2"],
  uri1M: [14, "d38e72deccacbf75ced8548105c22dfc784b7e064305911415b07e4527247f60"],
  uri2L: [15, "bb93d85b047278c69aacb13ef877fcb3a481e2df20eb7cd3062f6de14359eef5"],
  uri2M: [18, "5af2b63058513c8b50d06a5e039c6886389c5f064ebc751eb6db8e25cf2eb07f"],
  uri3L: [19, "1ac0affcd0c635c9d0b8a38ba45e7dce2d17143a353a0f1e851e6ce8383e490d"],
  uri3M: [22, "b521f3651be1fe1dc0b04ff05888102a846f934aaa8c6680995a17fe600c2cc4"],
};

// Well-known capacities from the QR specification (byte mode).
const KNOWN_CAPACITY = {
  L: { 1: 17, 2: 32, 3: 53, 4: 78, 5: 106, 10: 271, 20: 858, 40: 2953 },
  M: { 1: 14, 2: 26, 3: 42, 4: 62, 5: 84, 10: 213, 20: 666, 40: 2331 },
};
for (const ecc of ["L", "M"]) {
  for (const [version, capacity] of Object.entries(KNOWN_CAPACITY[ecc])) {
    assert.equal(getQrByteCapacity(Number(version), ecc), capacity, `capacity ${ecc}${version}`);
  }
}

for (const [key, expected] of Object.entries(REFERENCE_HASHES)) {
  const ecc = key[0];
  const version = Number(key.slice(1));
  const capacity = getQrByteCapacity(version, ecc);
  const qr = encodeQr(referenceText(capacity), { ecc, mask: 0 });
  assert.equal(qr.version, version, `${key}: version choice`);
  assert.equal(moduleHash(qr), expected, `${key}: matrix differs from reference`);
  if (version < 40) {
    const next = encodeQr(referenceText(capacity + 1), { ecc, mask: 0 });
    assert.equal(next.version > version, true, `${key}: capacity + 1 must move to a larger version`);
  }
}

// ---------------------------------------------------------------------------
// 2. Independent decoder: reads a module matrix back into text, checking the
//    format information BCH code and the Reed-Solomon syndromes of every block.
// ---------------------------------------------------------------------------
function gfTables() {
  const exp = new Array(512).fill(0);
  const log = new Array(256).fill(0);
  let x = 1;
  for (let i = 0; i < 255; i++) {
    exp[i] = x;
    log[x] = i;
    x <<= 1;
    if (x & 0x100) {
      x ^= 0x11d;
    }
  }
  for (let i = 255; i < 512; i++) {
    exp[i] = exp[i - 255];
  }
  return { exp, log };
}
const GF = gfTables();
const gfMul = (a, b) => (a === 0 || b === 0 ? 0 : GF.exp[GF.log[a] + GF.log[b]]);

function bch(value, poly, polyDegree, shift) {
  let remainder = value;
  for (let i = 0; i < shift; i++) {
    remainder = (remainder << 1) ^ ((remainder >>> (polyDegree - 1)) * poly);
  }
  return remainder;
}
function formatBits(eccBits, mask) {
  const data = (eccBits << 3) | mask;
  return ((data << 10) | bch(data, 0x537, 10, 10)) ^ 0x5412;
}

// Known values from the specification: level L / mask 0 and level M / mask 0.
assert.equal(formatBits(1, 0), 0b111011111000100);
assert.equal(formatBits(0, 0), 0b101010000010010);

function alignmentPositions(version) {
  if (version === 1) {
    return [];
  }
  const count = Math.floor(version / 7) + 2;
  const size = version * 4 + 17;
  const step = version === 32 ? 26 : Math.ceil((version * 4 + 4) / (count * 2 - 2)) * 2;
  const result = [6];
  for (let pos = size - 7; result.length < count; pos -= step) {
    result.splice(1, 0, pos);
  }
  return result;
}
assert.deepEqual(alignmentPositions(7), [6, 22, 38]);
assert.deepEqual(alignmentPositions(14), [6, 26, 46, 66]);
assert.deepEqual(alignmentPositions(32), [6, 34, 60, 86, 112, 138]);
assert.deepEqual(alignmentPositions(40), [6, 30, 58, 86, 114, 142, 170]);

function functionMap(version) {
  const size = version * 4 + 17;
  const map = Array.from({ length: size }, () => new Array(size).fill(false));
  const mark = (x0, y0, w, h) => {
    for (let y = y0; y < y0 + h; y++) {
      for (let x = x0; x < x0 + w; x++) {
        map[y][x] = true;
      }
    }
  };
  mark(0, 0, 9, 9);
  mark(size - 8, 0, 8, 9);
  mark(0, size - 8, 9, 8);
  mark(6, 0, 1, size);
  mark(0, 6, size, 1);
  const positions = alignmentPositions(version);
  const last = positions.length - 1;
  positions.forEach((cx, i) => {
    positions.forEach((cy, j) => {
      if (!((i === 0 && j === 0) || (i === 0 && j === last) || (i === last && j === 0))) {
        mark(cx - 2, cy - 2, 5, 5);
      }
    });
  });
  if (version >= 7) {
    mark(size - 11, 0, 3, 6);
    mark(0, size - 11, 6, 3);
  }
  return map;
}

function maskBit(mask, x, y) {
  return [
    (x + y) % 2 === 0,
    y % 2 === 0,
    x % 3 === 0,
    (x + y) % 3 === 0,
    (Math.floor(x / 3) + Math.floor(y / 2)) % 2 === 0,
    ((x * y) % 2) + ((x * y) % 3) === 0,
    (((x * y) % 2) + ((x * y) % 3)) % 2 === 0,
    (((x + y) % 2) + ((x * y) % 3)) % 2 === 0,
  ][mask];
}

function popcount(value) {
  let count = 0;
  for (; value; value >>>= 1) {
    count += value & 1;
  }
  return count;
}

function decodeQr(modules) {
  const size = modules.length;
  const version = (size - 17) / 4;
  assert.ok(Number.isInteger(version) && version >= 1 && version <= 40, "valid symbol size");
  const get = (x, y) => (modules[y][x] ? 1 : 0);

  // Format information: both copies must agree and be a valid codeword.
  let copy1 = 0;
  for (let i = 0; i <= 5; i++) copy1 |= get(8, i) << i;
  copy1 |= get(8, 7) << 6;
  copy1 |= get(8, 8) << 7;
  copy1 |= get(7, 8) << 8;
  for (let i = 9; i < 15; i++) copy1 |= get(14 - i, 8) << i;
  let copy2 = 0;
  for (let i = 0; i < 8; i++) copy2 |= get(size - 1 - i, 8) << i;
  for (let i = 8; i < 15; i++) copy2 |= get(8, size - 15 + i) << i;
  assert.equal(copy1, copy2, "format information copies agree");
  assert.equal(get(8, size - 8), 1, "dark module");
  let eccBits = -1;
  let mask = -1;
  for (let e = 0; e < 4; e++) {
    for (let m = 0; m < 8; m++) {
      if (formatBits(e, m) === copy1) {
        eccBits = e;
        mask = m;
      }
    }
  }
  assert.notEqual(eccBits, -1, "format information is a valid codeword");
  const ecc = eccBits === 1 ? "L" : eccBits === 0 ? "M" : null;
  assert.ok(ecc, "level L or M");

  if (version >= 7) {
    const expected = (version << 12) | bch(version, 0x1f25, 12, 12);
    let bits1 = 0;
    let bits2 = 0;
    for (let i = 0; i < 18; i++) {
      bits1 |= get(size - 11 + (i % 3), Math.floor(i / 3)) << i;
      bits2 |= get(Math.floor(i / 3), size - 11 + (i % 3)) << i;
    }
    assert.equal(bits1, expected, "version information (top right)");
    assert.equal(bits2, expected, "version information (bottom left)");
  }

  // Read the codeword bits in zigzag order, undoing the mask.
  const isFunction = functionMap(version);
  const bits = [];
  for (let right = size - 1; right >= 1; right -= 2) {
    if (right === 6) right = 5;
    for (let vert = 0; vert < size; vert++) {
      for (let j = 0; j < 2; j++) {
        const x = right - j;
        const y = ((right + 1) & 2) === 0 ? size - 1 - vert : vert;
        if (!isFunction[y][x]) {
          bits.push(get(x, y) ^ (maskBit(mask, x, y) ? 1 : 0));
        }
      }
    }
  }
  const layout = getQrBlockLayout(version, ecc);
  const rawBits = layout.rawCodewords * 8;
  assert.ok(bits.length >= rawBits && bits.length - rawBits <= 7, "data module count");
  assert.ok(bits.slice(rawBits).every((bit) => bit === 0), "remainder bits are zero");
  const codewords = [];
  for (let i = 0; i < layout.rawCodewords; i++) {
    let value = 0;
    for (let b = 0; b < 8; b++) value = (value << 1) | bits[i * 8 + b];
    codewords.push(value);
  }

  // De-interleave the blocks and verify every block with Reed-Solomon syndromes.
  const shortBlocks = layout.blocks - (layout.rawCodewords % layout.blocks);
  const shortLength = Math.floor(layout.rawCodewords / layout.blocks);
  const blocks = Array.from({ length: layout.blocks }, () => []);
  let index = 0;
  for (let i = 0; i < shortLength + 1; i++) {
    for (let b = 0; b < layout.blocks; b++) {
      if (i === shortLength - layout.eccPerBlock && b < shortBlocks) {
        continue; // short blocks have no byte at this position
      }
      blocks[b].push(codewords[index++]);
    }
  }
  assert.equal(index, codewords.length, "all codewords consumed");
  const data = [];
  blocks.forEach((block, b) => {
    const dataLength = block.length - layout.eccPerBlock;
    assert.equal(dataLength, shortLength - layout.eccPerBlock + (b < shortBlocks ? 0 : 1));
    for (let root = 0; root < layout.eccPerBlock; root++) {
      let syndrome = 0;
      for (const byte of block) {
        syndrome = gfMul(syndrome, GF.exp[root]) ^ byte;
      }
      assert.equal(syndrome, 0, `Reed-Solomon syndrome ${root} of block ${b}`);
    }
    data.push(...block.slice(0, dataLength));
  });

  // Byte-mode payload.
  const dataBits = data.flatMap((byte) => Array.from({ length: 8 }, (_, i) => (byte >> (7 - i)) & 1));
  let cursor = 0;
  const read = (count) => {
    let value = 0;
    for (let i = 0; i < count; i++) value = (value << 1) | dataBits[cursor++];
    return value;
  };
  assert.equal(read(4), 0b0100, "byte mode indicator");
  const length = read(version < 10 ? 8 : 16);
  const bytes = [];
  for (let i = 0; i < length; i++) bytes.push(read(8));
  const terminator = Math.min(4, dataBits.length - cursor);
  assert.equal(read(terminator), 0, "terminator");
  cursor = Math.ceil(cursor / 8) * 8;
  for (let pad = 0; cursor < dataBits.length; pad ^= 1) {
    assert.equal(read(8), [0xec, 0x11][pad], "pad byte");
  }
  return { text: Buffer.from(bytes).toString("utf8"), version, ecc, mask };
}

function pairingUri(keyLength, relays) {
  const peer = "12D3KooW" + "A".repeat(44);
  const addrs = Array.from({ length: relays }, (_, i) =>
    encodeURIComponent(`/ip4/203.0.113.${i + 7}/tcp/4001/p2p/12D3KooW${"B".repeat(44)}/p2p-circuit/p2p/${peer}`)
  );
  return `aikanban://pair?v=1&n=${encodeURIComponent("my board")}&p=${peer}&${addrs.map((a) => `a=${a}`).join("&")}&k=${"k".repeat(keyLength)}`;
}

const PARTIAL_INPUTS = {
  hello: "hello",
  x300: "x".repeat(300),
  uri1: pairingUri(86, 1),
  uri2: pairingUri(86, 2),
  uri3: pairingUri(171, 3),
};
for (const [key, [version, expected]] of Object.entries(PARTIAL_REFERENCES)) {
  const name = key.slice(0, -1);
  const qr = encodeQr(PARTIAL_INPUTS[name], { ecc: key.slice(-1), mask: 0 });
  assert.equal(qr.version, version, `${key}: version choice`);
  assert.equal(moduleHash(qr), expected, `${key}: matrix differs from reference`);
}

const samples = [
  "",
  "a",
  "hello",
  "https://example.com/?q=ключ",
  "Привет мир ✓",
  "x".repeat(300),
  pairingUri(86, 1),
  pairingUri(86, 2),
  pairingUri(171, 3),
  referenceText(1500),
];
for (const text of samples) {
  for (const ecc of ["L", "M"]) {
    const qr = encodeQr(text, { ecc });
    const decoded = decodeQr(qr.modules);
    assert.equal(decoded.text, text, `round trip ${ecc} length ${text.length}`);
    assert.equal(decoded.ecc, ecc);
    assert.equal(decoded.version, qr.version);
    assert.equal(decoded.mask, qr.mask);
    for (let mask = 0; mask < 8; mask++) {
      const forced = encodeQr(text, { ecc, mask });
      assert.equal(decodeQr(forced.modules).text, text, `round trip ${ecc} mask ${mask}`);
    }
  }
}

// Every version and level at full capacity decodes.
for (const ecc of ["L", "M"]) {
  for (let version = 1; version <= 40; version++) {
    const text = referenceText(getQrByteCapacity(version, ecc));
    const qr = encodeQr(text, { ecc });
    assert.equal(qr.version, version);
    assert.equal(decodeQr(qr.modules).text, text, `full capacity ${ecc}${version}`);
  }
}

// ---------------------------------------------------------------------------
// 3. Behaviour
// ---------------------------------------------------------------------------
assert.equal(encodeQr("hello", { ecc: "M" }).version, 1);
assert.equal(encodeQr("x".repeat(14), { ecc: "M" }).version, 1);
assert.equal(encodeQr("x".repeat(15), { ecc: "M" }).version, 2);
assert.equal(encodeQr("x".repeat(17), { ecc: "L" }).version, 1);
assert.equal(encodeQr("x".repeat(18), { ecc: "L" }).version, 2);
assert.equal(encodeQr("x", { minVersion: 5 }).version, 5);
assert.equal(encodeQr("x".repeat(2331), { ecc: "M" }).version, 40);
assert.throws(() => encodeQr("x".repeat(2332), { ecc: "M" }), RangeError);
assert.throws(() => encodeQr("x".repeat(2954), { ecc: "L" }), RangeError);
assert.throws(() => encodeQr("x", { mask: 8 }), RangeError);
assert.equal(encodeQr("x").ecc, "M", "default level is M");
assert.deepEqual(encodeQr("same").modules, encodeQr("same").modules, "deterministic");

const svg = renderQrSvg(encodeQr("hello"), { border: 4 });
assert.match(svg, /^<svg [^>]*viewBox="0 0 29 29"/);
assert.match(svg, /<path d="M\d+,\d+h1v1h-1z/);
assert.match(svg, /fill="#ffffff"/);

console.log("QR code tests passed");
