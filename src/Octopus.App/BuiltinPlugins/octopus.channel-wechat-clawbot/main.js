import { channels, crypto, media, net } from 'octopus';

const DEFAULT_API_BASE = 'https://ilinkai.weixin.qq.com';
const DEFAULT_CDN_BASE = 'https://novac2c.cdn.weixin.qq.com/c2c';
const DEFAULT_POLL_TIMEOUT_MS = 35000;
const MIN_POLL_TIMEOUT_MS = 10000;
const MAX_POLL_TIMEOUT_MS = 70000;
const TYPING_TICKET_TTL_MS = 24 * 3600 * 1000;
const MAX_DOWNLOAD_BYTES = 100 * 1024 * 1024;
const ERR_SESSION_EXPIRED = -14;
const ERR_CONTEXT_OR_RATE = -2;
const CIRCUIT_BREAKER_MS = 3600 * 1000;
const IMAGE_EXTENSIONS = new Set(['.png', '.jpg', '.jpeg', '.webp', '.gif']);
const VIDEO_EXTENSIONS = new Set(['.mp4', '.mov']);

const sleep = (ms, signal) => new Promise(resolve => {
  if (signal?.aborted) { resolve(); return; }
  const t = setTimeout(resolve, Math.max(16, ms));
  signal?.addEventListener('abort', () => { clearTimeout(t); resolve(); });
});

function resolveApiBase(settings, credentials) {
  const custom = settings?.apiBaseUrl ?? credentials?.baseUrl;
  if (typeof custom === 'string' && custom.trim().length > 0) {
    return custom.trim().replace(/\/+$/, '');
  }
  return DEFAULT_API_BASE;
}

function resolveCdnBase(settings) {
  const custom = settings?.cdnBaseUrl;
  if (typeof custom === 'string' && custom.trim().length > 0) {
    return custom.trim().replace(/\/+$/, '');
  }
  return DEFAULT_CDN_BASE;
}

function makeClientId(prefix) {
  return `${prefix}_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 10)}`;
}

function parseUserId(conversationKey) {
  const raw = String(conversationKey ?? '').trim();
  return raw.startsWith('dm:') ? raw.slice(3) : raw;
}

function fileExtension(name) {
  const s = String(name ?? '').toLowerCase();
  const dot = s.lastIndexOf('.');
  return dot >= 0 ? s.slice(dot) : '';
}

function base64ToBytes(b64) {
  const clean = String(b64 ?? '').replace(/\s+/g, '');
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
  const lookup = new Uint8Array(128).fill(255);
  for (let i = 0; i < alphabet.length; i++) lookup[alphabet.charCodeAt(i)] = i;
  let pad = 0;
  if (clean.endsWith('==')) pad = 2;
  else if (clean.endsWith('=')) pad = 1;
  const out = new Uint8Array(Math.floor((clean.length * 3) / 4) - pad);
  let pos = 0;
  for (let i = 0; i < clean.length; i += 4) {
    const a = lookup[clean.charCodeAt(i)] ?? 0;
    const b = lookup[clean.charCodeAt(i + 1)] ?? 0;
    const c = clean[i + 2] === '=' ? 0 : (lookup[clean.charCodeAt(i + 2)] ?? 0);
    const d = clean[i + 3] === '=' ? 0 : (lookup[clean.charCodeAt(i + 3)] ?? 0);
    const n = (a << 18) | (b << 12) | (c << 6) | d;
    if (pos < out.length) out[pos++] = (n >> 16) & 255;
    if (pos < out.length) out[pos++] = (n >> 8) & 255;
    if (pos < out.length) out[pos++] = n & 255;
  }
  return out;
}

function bytesToBase64(bytes) {
  const alphabet = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/';
  let out = '';
  for (let i = 0; i < bytes.length; i += 3) {
    const a = bytes[i];
    const b = i + 1 < bytes.length ? bytes[i + 1] : 0;
    const c = i + 2 < bytes.length ? bytes[i + 2] : 0;
    const n = (a << 16) | (b << 8) | c;
    out += alphabet[(n >> 18) & 63];
    out += alphabet[(n >> 12) & 63];
    out += i + 1 < bytes.length ? alphabet[(n >> 6) & 63] : '=';
    out += i + 2 < bytes.length ? alphabet[n & 63] : '=';
  }
  return out;
}

function bytesToHex(bytes) {
  let s = '';
  for (let i = 0; i < bytes.length; i++) {
    s += bytes[i].toString(16).padStart(2, '0');
  }
  return s;
}

function hexToBytes(hex) {
  const out = new Uint8Array(hex.length / 2);
  for (let i = 0; i < out.length; i++) {
    out[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
  }
  return out;
}

/**
 * WeChat ClawBot media AES-128-ECB keys come in two formats (verified from @tencent-weixin/openclaw-weixin):
 *   1. base64(16 raw bytes)
 *   2. base64(32 ASCII hex characters representing 16 bytes)
 * Also supports raw 32-char hex string directly. Returns base64 of the 16 raw key bytes.
 */
function normalizeWechatAesKeyBase64(rawKey) {
  if (!rawKey || typeof rawKey !== 'string') return null;
  const trimmed = rawKey.trim();
  if (!trimmed) return null;
  if (/^[0-9a-fA-F]{32}$/.test(trimmed)) {
    return bytesToBase64(hexToBytes(trimmed));
  }
  const decoded = base64ToBytes(trimmed);
  if (decoded.length === 16) {
    return bytesToBase64(decoded);
  }
  if (decoded.length === 32) {
    const ascii = new TextDecoder().decode(decoded);
    if (/^[0-9a-fA-F]{32}$/.test(ascii)) {
      return bytesToBase64(hexToBytes(ascii));
    }
  }
  return null;
}

function buildAuthHeaders(botToken) {
  const uinBytes = new TextEncoder().encode(String(Math.floor(Math.random() * 0xffffffff) >>> 0));
  const headers = {
    'Content-Type': 'application/json',
    'AuthorizationType': 'ilink_bot_token',
    'X-WECHAT-UIN': bytesToBase64(uinBytes),
  };
  if (botToken) {
    headers['Authorization'] = `Bearer ${botToken}`;
  }
  return headers;
}

const activeSessions = new Map();
const qrLoginSessions = new Map(); // sessionId -> { apiBase }

function createSessionState(conn) {
  const botToken = String(conn.credentials?.botToken ?? conn.credentials?.token ?? '').trim();
  return {
    conn,
    botToken,
    ilinkBotId: String(conn.credentials?.ilinkBotId ?? '').trim(),
    apiBase: resolveApiBase(conn.settings, conn.credentials),
    cdnBase: resolveCdnBase(conn.settings),
    pollTimeoutMs: DEFAULT_POLL_TIMEOUT_MS,
    contextTokens: new Map(), // userId -> { token, updatedAt }
    typingTickets: new Map(), // userId -> { ticket, expiresAt }
  };
}

async function ilinkPost(session, path, body, timeoutMs = 20000, signal) {
  const res = await net.fetch(`${session.apiBase}${path}`, {
    method: 'POST',
    headers: buildAuthHeaders(session.botToken),
    body: JSON.stringify({
      ...body,
      base_info: { channel_version: '1.0.0' },
    }),
    timeoutMs,
    signal,
  });
  let payload = null;
  try { payload = await res.json(); } catch {}
  return { ok: res.ok, status: res.status, payload };
}

async function getContextToken(session, userId) {
  const cached = session.contextTokens.get(userId);
  if (cached?.token) return cached.token;
  try {
    const saved = await session.conn.state.get(`ctx:${userId}`);
    if (saved && typeof saved === 'object' && typeof saved.token === 'string') {
      session.contextTokens.set(userId, saved);
      return saved.token;
    }
  } catch {}
  return null;
}

async function saveContextToken(session, userId, token) {
  if (!userId || !token) return;
  const entry = { token: String(token), updatedAt: Date.now() };
  session.contextTokens.set(userId, entry);
  try { await session.conn.state.set(`ctx:${userId}`, entry); } catch {}
}

async function getTypingTicket(session, userId, signal) {
  const cached = session.typingTickets.get(userId);
  if (cached && cached.ticket && Date.now() < cached.expiresAt) {
    return cached.ticket;
  }
  const ctxToken = await getContextToken(session, userId);
  const res = await ilinkPost(session, '/ilink/bot/getconfig', {
    ilink_user_id: userId,
    context_token: ctxToken ?? undefined,
  }, 15000, signal);
  const ticket = res.ok ? res.payload?.typing_ticket : null;
  if (typeof ticket === 'string' && ticket.length > 0) {
    session.typingTickets.set(userId, { ticket, expiresAt: Date.now() + TYPING_TICKET_TTL_MS });
    return ticket;
  }
  return null;
}

function resolveMediaDownloadUrl(session, mediaObj) {
  if (typeof mediaObj?.url === 'string' && mediaObj.url.length > 0) return mediaObj.url;
  if (typeof mediaObj?.full_url === 'string' && mediaObj.full_url.length > 0) return mediaObj.full_url;
  const encParam = mediaObj?.encrypt_query_param;
  if (typeof encParam === 'string' && encParam.length > 0) {
    return `${session.cdnBase}/download?encrypted_query_param=${encodeURIComponent(encParam)}`;
  }
  return null;
}

async function downloadWechatMedia(session, mediaObj, explicitAesKey, kind, fileName, signal) {
  const url = resolveMediaDownloadUrl(session, mediaObj);
  if (!url) return null;
  const aesKeyB64 = normalizeWechatAesKeyBase64(explicitAesKey ?? mediaObj?.aes_key);
  const downloaded = await media.download(url, {
    connId: session.conn.id,
    maxBytes: MAX_DOWNLOAD_BYTES,
    filename: fileName || `${kind}.bin`,
    decrypt: aesKeyB64 ? { algorithm: 'aes-128-ecb', keyBase64: aesKeyB64 } : undefined,
    signal,
  });
  return {
    ref: downloaded.ref,
    relativePath: downloaded.relativePath,
    kind,
  };
}

async function handleInboundWechatMessage(session, msg, signal) {
  // Ignore bot's own echo messages (message_type === 2).
  if (Number(msg?.message_type ?? 1) === 2) return;
  const fromUser = String(msg?.from_user_id ?? '').trim();
  if (!fromUser) return;

  if (typeof msg?.context_token === 'string' && msg.context_token.trim().length > 0) {
    await saveContextToken(session, fromUser, msg.context_token.trim());
  }

  const items = Array.isArray(msg?.item_list) ? msg.item_list : [];
  const texts = [];
  const attachments = [];

  for (const item of items) {
    const type = Number(item?.type ?? 0);
    if (type === 1) {
      const t = String(item?.text_item?.text ?? '').trim();
      if (t) texts.push(t);
    } else if (type === 2 && item?.image_item) {
      try {
        const att = await downloadWechatMedia(
          session,
          item.image_item.media,
          item.image_item.aeskey ?? item.image_item.media?.aes_key,
          'image',
          'image.jpg',
          signal);
        if (att) attachments.push(att);
      } catch (err) {
        session.conn.log('warn', `WeChat image download failed: ${err?.message ?? err}`);
      }
    } else if (type === 3 && item?.voice_item) {
      const transcript = String(item.voice_item.text ?? '').trim();
      try {
        const att = await downloadWechatMedia(
          session,
          item.voice_item.media,
          item.voice_item.media?.aes_key,
          'audio',
          'voice.silk',
          signal);
        if (att) {
          if (transcript) att.transcript = transcript;
          attachments.push(att);
        } else if (transcript) {
          texts.push(transcript);
        }
      } catch (err) {
        session.conn.log('warn', `WeChat voice download failed: ${err?.message ?? err}`);
        if (transcript) texts.push(transcript);
      }
    } else if (type === 4 && item?.file_item) {
      try {
        const att = await downloadWechatMedia(
          session,
          item.file_item.media,
          item.file_item.media?.aes_key,
          'file',
          item.file_item.file_name ?? 'file.bin',
          signal);
        if (att) attachments.push(att);
      } catch (err) {
        session.conn.log('warn', `WeChat file download failed: ${err?.message ?? err}`);
      }
    } else if (type === 5 && item?.video_item) {
      try {
        const att = await downloadWechatMedia(
          session,
          item.video_item.media,
          item.video_item.media?.aes_key,
          'video',
          'video.mp4',
          signal);
        if (att) attachments.push(att);
      } catch (err) {
        session.conn.log('warn', `WeChat video download failed: ${err?.message ?? err}`);
      }
    }
  }

  const combinedText = texts.join('\n').trim();
  if (!combinedText && attachments.length === 0) return;

  await session.conn.receive({
    kind: 'message',
    messageId: String(msg?.message_id ?? msg?.seq ?? makeClientId('wxmsg')),
    conversationKey: `dm:${fromUser}`,
    conversationTitle: fromUser,
    conversationType: 'dm',
    senderId: fromUser,
    senderName: fromUser,
    text: combinedText,
    mentioned: false,
    timestamp: msg?.create_time_ms ? Number(msg.create_time_ms) : Date.now(),
    attachments,
  });
}

async function runPollLoop(session) {
  const { conn } = session;
  let cursor = '';
  try {
    const saved = await conn.state.get('cursor');
    if (typeof saved === 'string') cursor = saved;
  } catch {}

  let consecutiveErrors = 0;
  conn.status('online', 'WeChat ClawBot polling active');

  while (!conn.signal.aborted) {
    try {
      const fetchTimeout = Math.min(88000, session.pollTimeoutMs + 15000);
      const res = await ilinkPost(session, '/ilink/bot/getupdates', {
        get_updates_buf: cursor,
      }, fetchTimeout, conn.signal);

      const ret = Number(res.payload?.ret ?? res.payload?.errcode ?? 0);
      if (ret === ERR_SESSION_EXPIRED) {
        // -14: bot_token invalidated -> 1-hour circuit breaker & require QR re-login.
        try { await conn.state.set('pausedUntil', Date.now() + CIRCUIT_BREAKER_MS); } catch {}
        conn.status('needs_login', 'WeChat ClawBot session expired (-14). Scan QR code to sign in again.');
        return;
      }

      if (ret === ERR_CONTEXT_OR_RATE) {
        conn.log('warn', 'WeChat ClawBot getupdates returned -2 (rate limited); backing off.');
        await sleep(5000, conn.signal);
        continue;
      }

      if (!res.ok) {
        throw new Error(`getupdates HTTP ${res.status}`);
      }

      if (typeof res.payload?.longpolling_timeout_ms === 'number' && res.payload.longpolling_timeout_ms > 0) {
        session.pollTimeoutMs = Math.max(MIN_POLL_TIMEOUT_MS, Math.min(MAX_POLL_TIMEOUT_MS, res.payload.longpolling_timeout_ms));
      }

      if (typeof res.payload?.get_updates_buf === 'string' && res.payload.get_updates_buf !== cursor) {
        cursor = res.payload.get_updates_buf;
        try { await conn.state.set('cursor', cursor); } catch {}
      }

      consecutiveErrors = 0;
      const msgs = Array.isArray(res.payload?.msgs) ? res.payload.msgs : [];
      for (const msg of msgs) {
        if (conn.signal.aborted) break;
        await handleInboundWechatMessage(session, msg, conn.signal);
      }
    } catch (err) {
      if (conn.signal.aborted) break;
      consecutiveErrors++;
      conn.log('warn', `WeChat ClawBot poll error (#${consecutiveErrors}): ${err?.message ?? err}`);
      if (consecutiveErrors >= 3) {
        conn.status('error', String(err?.message ?? err));
      }
      await sleep(Math.min(30000, 1000 * (2 ** Math.min(consecutiveErrors, 5))), conn.signal);
    }
  }
}

async function handleSend(req, conn) {
  const session = activeSessions.get(String(req?.connId ?? conn?.id ?? ''));
  if (!session) return { ok: false, error: 'WeChat ClawBot channel is not running.' };

  const op = String(req?.op ?? 'send');
  const conversationKey = String(req?.conversationKey ?? '');
  const toUserId = parseUserId(conversationKey);
  const signal = session.conn.signal;

  if (op === 'typing') {
    const on = req?.on !== false;
    const ticket = await getTypingTicket(session, toUserId, signal);
    if (!ticket) return { ok: true, degraded: 'no_typing_ticket' };
    await ilinkPost(session, '/ilink/bot/sendtyping', {
      ilink_user_id: toUserId,
      typing_ticket: ticket,
      status: on ? 1 : 2,
    }, 10000, signal);
    return { ok: true };
  }

  if (op === 'send') {
    const text = String(req?.text ?? '');
    const contextToken = await getContextToken(session, toUserId);
    if (!contextToken) {
      return { ok: false, errorCode: '-2', error: 'No active WeChat context_token for this user (proactive window expired).' };
    }
    const clientId = makeClientId('wxout');
    const res = await ilinkPost(session, '/ilink/bot/sendmessage', {
      msg: {
        from_user_id: '',
        to_user_id: toUserId,
        client_id: clientId,
        message_type: 2,
        message_state: 2,
        context_token: contextToken,
        item_list: [{ type: 1, text_item: { text } }],
      },
    }, 20000, signal);

    const ret = Number(res.payload?.ret ?? res.payload?.errcode ?? 0);
    if (ret === ERR_SESSION_EXPIRED) {
      session.conn.status('needs_login', 'WeChat ClawBot session expired (-14).');
      return { ok: false, errorCode: '-14', error: 'WeChat session expired (-14).' };
    }
    if (ret === ERR_CONTEXT_OR_RATE) {
      return { ok: false, errorCode: '-2', error: 'WeChat context_token expired or rate limited (-2).' };
    }
    if (!res.ok) {
      return { ok: false, statusCode: res.status, error: `HTTP ${res.status}` };
    }
    return { ok: true, messageId: clientId };
  }

  if (op === 'sendFile') {
    const fileRef = String(req?.fileRef ?? '');
    const fileName = String(req?.fileName ?? 'file.bin');
    const contextToken = await getContextToken(session, toUserId);
    if (!contextToken) {
      return { ok: false, errorCode: '-2', error: 'No active WeChat context_token for this user.' };
    }
    const ext = fileExtension(fileName);
    const isImage = IMAGE_EXTENSIONS.has(ext);
    const isVideo = VIDEO_EXTENSIONS.has(ext);
    const mediaType = isImage ? 1 : isVideo ? 2 : 3;

    const info = await media.inspect(fileRef, { signal });
    const rawSize = Number(info?.bytes ?? 0);
    const rawMd5 = String(info?.md5 ?? '');
    const aesKeyBytes = await crypto.randomBytes(16);
    const aesKeyHex = bytesToHex(aesKeyBytes);
    const aesKeyB64 = bytesToBase64(aesKeyBytes);
    const paddedCipherSize = Math.floor(rawSize / 16 + 1) * 16;
    const filekey = makeClientId('wxfile');

    const slotRes = await ilinkPost(session, '/ilink/bot/getuploadurl', {
      filekey,
      media_type: mediaType,
      to_user_id: toUserId,
      rawsize: rawSize,
      rawfilemd5: rawMd5,
      filesize: paddedCipherSize,
      no_need_thumb: true,
      aeskey: aesKeyHex,
    }, 15000, signal);

    const uploadParam = slotRes.payload?.upload_param;
    const uploadFullUrl = slotRes.payload?.upload_full_url
      ?? (uploadParam ? `${session.cdnBase}/upload?encrypted_query_param=${encodeURIComponent(uploadParam)}&filekey=${encodeURIComponent(filekey)}` : null);
    if (!slotRes.ok || !uploadFullUrl) {
      return { ok: false, error: 'WeChat getuploadurl failed.' };
    }

    const upRes = await media.upload(fileRef, {
      url: uploadFullUrl,
      method: 'POST',
      rawBody: true,
      contentType: 'application/octet-stream',
      encrypt: { algorithm: 'aes-128-ecb', keyBase64: aesKeyB64 },
      signal,
    });
    if (upRes.status < 200 || upRes.status >= 300) {
      return { ok: false, statusCode: upRes.status, error: `WeChat CDN upload HTTP ${upRes.status}` };
    }
    const downloadParam = upRes.headers?.['x-encrypted-param'] ?? upRes.headers?.['x-wechat-download-param'] ?? uploadParam ?? '';

    const mediaPayload = {
      encrypt_query_param: downloadParam,
      aes_key: bytesToBase64(new TextEncoder().encode(aesKeyHex)),
      encrypt_type: 1,
    };
    const item = isImage
      ? { type: 2, image_item: { media: mediaPayload, mid_size: paddedCipherSize } }
      : isVideo
        ? { type: 5, video_item: { media: mediaPayload, video_size: paddedCipherSize } }
        : { type: 4, file_item: { media: mediaPayload, file_name: fileName, len: String(rawSize) } };

    const clientId = makeClientId('wxmedia');
    const sendRes = await ilinkPost(session, '/ilink/bot/sendmessage', {
      msg: {
        from_user_id: '',
        to_user_id: toUserId,
        client_id: clientId,
        message_type: 2,
        message_state: 2,
        context_token: contextToken,
        item_list: [item],
      },
    }, 20000, signal);
    if (!sendRes.ok) return { ok: false, statusCode: sendRes.status, error: `HTTP ${sendRes.status}` };
    return { ok: true, messageId: clientId };
  }

  return { ok: true, degraded: 'unsupported' };
}

export function activate(ctx) {
  ctx.subscriptions.push(
    channels.register('wechat-clawbot', {
      login: {
        async start(input) {
          const apiBase = resolveApiBase(input?.settings ?? input, null);
          const res = await net.fetch(`${apiBase}/ilink/bot/get_bot_qrcode?bot_type=3`, {
            method: 'GET',
            headers: { 'iLink-App-ClientVersion': '1' },
            timeoutMs: 15000,
          });
          let payload = null;
          try { payload = await res.json(); } catch {}
          if (!res.ok || !payload?.qrcode) {
            throw new Error(`WeChat QR start failed: HTTP ${res.status}`);
          }
          const sessionId = String(payload.qrcode);
          qrLoginSessions.set(sessionId, { apiBase });
          const qr = String(payload.qrcode_img_content ?? payload.qrcode_url ?? payload.qrcode);
          return {
            sessionId,
            qr,
            qrUrl: qr,
            expiresInSec: Number(payload.expires_in ?? 300),
            hint: 'Scan with WeChat to bind this ClawBot.',
          };
        },

        async poll(input) {
          const sessionId = String(input?.sessionId ?? '').trim();
          const meta = qrLoginSessions.get(sessionId);
          const apiBase = resolveApiBase(input?.settings ?? input, { baseUrl: meta?.apiBase });
          const res = await net.fetch(`${apiBase}/ilink/bot/get_qrcode_status?qrcode=${encodeURIComponent(sessionId)}`, {
            method: 'GET',
            headers: { 'iLink-App-ClientVersion': '1' },
            timeoutMs: 40000,
          });
          let payload = null;
          try { payload = await res.json(); } catch {}
          if (!res.ok || !payload) {
            return { state: 'failed', message: `HTTP ${res.status}` };
          }
          const status = String(payload.status ?? 'wait').toLowerCase();
          if (status === 'wait') return { state: 'waiting' };
          if (status === 'scaned' || status === 'scanned') return { state: 'scanned' };
          if (status === 'expired') {
            qrLoginSessions.delete(sessionId);
            return { state: 'expired', message: 'QR code expired.' };
          }
          if (status === 'confirmed' && payload.bot_token) {
            qrLoginSessions.delete(sessionId);
            const botId = String(payload.ilink_bot_id ?? 'wechat-clawbot');
            const ownerId = payload.ilink_user_id ? String(payload.ilink_user_id) : null;
            return {
              state: 'confirmed',
              token: String(payload.bot_token),
              credentials: {
                botToken: String(payload.bot_token),
                ilinkBotId: botId,
                baseUrl: String(payload.baseurl ?? apiBase),
              },
              account: { id: botId, name: `WeChat (${botId})`, handle: botId },
              owner: ownerId ? { id: ownerId, name: ownerId } : undefined,
            };
          }
          return { state: 'waiting' };
        },
      },

      async start(conn) {
        const session = createSessionState(conn);
        if (!session.botToken) {
          conn.status('needs_login', 'WeChat ClawBot token missing. Scan QR code to sign in.');
          return;
        }
        try {
          const pausedUntil = Number(await conn.state.get('pausedUntil') ?? 0);
          if (pausedUntil > Date.now()) {
            conn.status('needs_login', 'WeChat ClawBot session expired (-14). Scan QR code to sign in again.');
            return;
          }
        } catch {}

        activeSessions.set(conn.id, session);
        try {
          await runPollLoop(session);
        } finally {
          if (activeSessions.get(conn.id) === session) activeSessions.delete(conn.id);
        }
      },

      async stop(conn) {
        activeSessions.delete(conn.id);
      },

      send: handleSend,
    }),
  );
}
