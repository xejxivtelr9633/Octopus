// Minimal zero-dependency protobuf codec for Feishu/Lark WebSocket pbbp2.Frame.
// Schema:
//   message Header { string key = 1; string value = 2; }
//   message Frame {
//     uint64 SeqID = 1;
//     uint64 LogID = 2;
//     int32 service = 3;
//     int32 method = 4;
//     repeated Header headers = 5;
//     string payload_encoding = 6;
//     string payload_type = 7;
//     bytes payload = 8;
//     string LogIDNew = 9;
//   }

const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder();

function writeVarint(out, value) {
  let v = typeof value === 'bigint' ? value : BigInt(Math.max(0, Math.trunc(Number(value) || 0)));
  while (v >= 0x80n) {
    out.push(Number((v & 0x7fn) | 0x80n));
    v >>= 7n;
  }
  out.push(Number(v));
}

function readVarint(buf, state) {
  let result = 0n;
  let shift = 0n;
  while (state.pos < buf.length) {
    const b = buf[state.pos++];
    result |= BigInt(b & 0x7f) << shift;
    if ((b & 0x80) === 0) return result;
    shift += 7n;
    if (shift > 70n) throw new Error('Malformed protobuf varint');
  }
  throw new Error('Unexpected EOF reading protobuf varint');
}

function writeTag(out, fieldNumber, wireType) {
  writeVarint(out, (fieldNumber << 3) | wireType);
}

function writeBytes(out, fieldNumber, bytes) {
  if (!bytes || bytes.length === 0) return;
  writeTag(out, fieldNumber, 2);
  writeVarint(out, bytes.length);
  for (let i = 0; i < bytes.length; i++) out.push(bytes[i]);
}

function writeString(out, fieldNumber, str) {
  if (typeof str !== 'string' || str.length === 0) return;
  writeBytes(out, fieldNumber, textEncoder.encode(str));
}

function encodeHeader(h) {
  const out = [];
  writeString(out, 1, String(h?.key ?? ''));
  writeString(out, 2, String(h?.value ?? ''));
  return new Uint8Array(out);
}

function decodeHeader(buf) {
  const state = { pos: 0 };
  let key = '';
  let value = '';
  while (state.pos < buf.length) {
    const tag = Number(readVarint(buf, state));
    const field = tag >>> 3;
    const wire = tag & 7;
    if (wire === 2) {
      const len = Number(readVarint(buf, state));
      const slice = buf.subarray(state.pos, state.pos + len);
      state.pos += len;
      if (field === 1) key = textDecoder.decode(slice);
      else if (field === 2) value = textDecoder.decode(slice);
    } else {
      skipField(buf, state, wire);
    }
  }
  return { key, value };
}

function skipField(buf, state, wire) {
  switch (wire) {
    case 0: readVarint(buf, state); break;
    case 1: state.pos += 8; break;
    case 2: {
      const len = Number(readVarint(buf, state));
      state.pos += len;
      break;
    }
    case 5: state.pos += 4; break;
    default: throw new Error(`Unsupported protobuf wire type ${wire}`);
  }
}

export function encodeFrame(frame) {
  const out = [];
  if (frame.seqId !== undefined && frame.seqId !== 0 && frame.seqId !== 0n) {
    writeTag(out, 1, 0);
    writeVarint(out, frame.seqId);
  }
  if (frame.logId !== undefined && frame.logId !== 0 && frame.logId !== 0n) {
    writeTag(out, 2, 0);
    writeVarint(out, frame.logId);
  }
  if (frame.service) {
    writeTag(out, 3, 0);
    writeVarint(out, frame.service);
  }
  if (frame.method) {
    writeTag(out, 4, 0);
    writeVarint(out, frame.method);
  }
  if (Array.isArray(frame.headers)) {
    for (const h of frame.headers) {
      writeBytes(out, 5, encodeHeader(h));
    }
  }
  if (frame.payloadEncoding) writeString(out, 6, frame.payloadEncoding);
  if (frame.payloadType) writeString(out, 7, frame.payloadType);
  if (frame.payload && frame.payload.length > 0) writeBytes(out, 8, frame.payload);
  if (frame.logIdNew) writeString(out, 9, frame.logIdNew);
  return new Uint8Array(out);
}

export function decodeFrame(bytes) {
  const buf = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes ?? []);
  const state = { pos: 0 };
  const frame = {
    seqId: 0n,
    logId: 0n,
    service: 0,
    method: 0,
    headers: [],
    payloadEncoding: '',
    payloadType: '',
    payload: new Uint8Array(0),
    logIdNew: '',
  };

  while (state.pos < buf.length) {
    const tag = Number(readVarint(buf, state));
    const field = tag >>> 3;
    const wire = tag & 7;
    if (wire === 0) {
      const v = readVarint(buf, state);
      if (field === 1) frame.seqId = v;
      else if (field === 2) frame.logId = v;
      else if (field === 3) frame.service = Number(v);
      else if (field === 4) frame.method = Number(v);
    } else if (wire === 2) {
      const len = Number(readVarint(buf, state));
      const slice = buf.subarray(state.pos, state.pos + len);
      state.pos += len;
      if (field === 5) frame.headers.push(decodeHeader(slice));
      else if (field === 6) frame.payloadEncoding = textDecoder.decode(slice);
      else if (field === 7) frame.payloadType = textDecoder.decode(slice);
      else if (field === 8) frame.payload = slice;
      else if (field === 9) frame.logIdNew = textDecoder.decode(slice);
    } else {
      skipField(buf, state, wire);
    }
  }
  return frame;
}

export function getHeader(frame, key) {
  const target = String(key).toLowerCase();
  const hit = frame?.headers?.find(h => String(h.key).toLowerCase() === target);
  return hit ? hit.value : undefined;
}
