import { channels, media, socket } from 'octopus';

const DEFAULT_WS_URL = 'wss://openws.work.weixin.qq.com';
const HEARTBEAT_INTERVAL_MS = 30000;
const MAX_STREAM_UTF8_BYTES = 20480;
const CHUNK_SIZE_BYTES = 512 * 1024;
const MAX_UPLOAD_CHUNKS = 100;
const MAX_IMAGE_OR_VIDEO_BYTES = 10 * 1024 * 1024;
const MAX_VOICE_BYTES = 2 * 1024 * 1024;
const MAX_FILE_BYTES = 20 * 1024 * 1024;
const ERR_RATE_LIMIT = 846607;
const ERR_STREAM_TIMEOUT = 846608;
const IMAGE_EXTENSIONS = new Set(['.png', '.jpg', '.jpeg', '.webp', '.gif']);
const VIDEO_EXTENSIONS = new Set(['.mp4', '.mov']);
const VOICE_EXTENSIONS = new Set(['.amr', '.mp3', '.wav', '.ogg']);

const textEncoder = new TextEncoder();

const sleep = (ms, signal) => new Promise(resolve => {
  if (signal?.aborted) { resolve(); return; }
  const t = setTimeout(resolve, Math.max(16, ms));
  signal?.addEventListener('abort', () => { clearTimeout(t); resolve(); });
});

function resolveWsUrl(settings) {
  const custom = settings?.wsUrl;
  return typeof custom === 'string' && custom.trim().length > 0 ? custom.trim() : DEFAULT_WS_URL;
}

function makeReqId(prefix) {
  return `${prefix}_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 10)}`;
}

function truncateUtf8(text, maxBytes) {
  const s = String(text ?? '');
  const encoded = textEncoder.encode(s);
  if (encoded.length <= maxBytes) return s;
  let cut = Math.floor((s.length * maxBytes) / encoded.length);
  while (cut > 0 && textEncoder.encode(s.slice(0, cut)).length > maxBytes - 4) {
    cut = Math.max(0, cut - 64);
  }
  return `${s.slice(0, cut)}…`;
}

function fileExtension(name) {
  const s = String(name ?? '').toLowerCase();
  const dot = s.lastIndexOf('.');
  return dot >= 0 ? s.slice(dot) : '';
}

function parseConversationTarget(conversationKey) {
  const raw = String(conversationKey ?? '').trim();
  if (raw.startsWith('group:')) return { chatType: 2, chatId: raw.slice(6) };
  if (raw.startsWith('dm:')) return { chatType: 1, chatId: raw.slice(3) };
  return { chatType: 1, chatId: raw };
}

function normalizeAesKeyBase64(aeskey) {
  if (!aeskey || typeof aeskey !== 'string') return null;
  const trimmed = aeskey.trim();
  if (!trimmed) return null;
  const padLen = (4 - (trimmed.length % 4)) % 4;
  return trimmed + '='.repeat(padLen);
}

const activeSessions = new Map();

function createSessionState(conn) {
  return {
    conn,
    botId: String(conn.credentials?.botId ?? '').trim(),
    secret: String(conn.credentials?.secret ?? '').trim(),
    wsUrl: resolveWsUrl(conn.settings),
    ws: null,
    pending: new Map(), // req_id -> { resolve, reject, timer }
    replyContexts: new Map(), // conversationKey -> { reqId, receivedAt, isCard }
    streams: new Map(), // streamId -> { conversationKey, reqId, startedAt }
    conflicted: false,
  };
}

function sendWsRequest(session, cmd, body, headersOverride = {}, timeoutMs = 15000) {
  const ws = session.ws;
  if (!ws || ws.closed) {
    return Promise.reject(new Error('WeCom WebSocket is not connected.'));
  }
  const reqId = headersOverride.req_id || makeReqId('wc');
  const frame = {
    cmd,
    headers: { ...headersOverride, req_id: reqId },
    body,
  };
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      session.pending.delete(reqId);
      reject(new Error(`WeCom WS request ${cmd} timed out.`));
    }, timeoutMs);
    session.pending.set(reqId, { resolve, reject, timer });
    ws.send(JSON.stringify(frame)).catch(err => {
      clearTimeout(timer);
      session.pending.delete(reqId);
      reject(err);
    });
  });
}

async function sendWeComCommand(session, cmd, body, headersOverride = {}, allowRetry = true) {
  let resp;
  try {
    resp = await sendWsRequest(session, cmd, body, headersOverride);
  } catch (err) {
    return { ok: false, error: String(err?.message ?? err) };
  }
  const errcode = Number(resp?.errcode ?? 0);
  if (errcode === 0) {
    return { ok: true, resp };
  }
  if (allowRetry && errcode === ERR_RATE_LIMIT) {
    await sleep(2000, session.conn.signal);
    return sendWeComCommand(session, cmd, body, headersOverride, false);
  }
  return {
    ok: false,
    errorCode: String(errcode),
    error: resp?.errmsg ?? `WeCom error ${errcode}`,
    resp,
  };
}

function getFreshReplyReqId(session, conversationKey, maxAgeMs = 4500, requireCard = false) {
  const ctx = session.replyContexts.get(conversationKey);
  if (!ctx) return null;
  if (requireCard && !ctx.isCard) return null;
  if (Date.now() - ctx.receivedAt > maxAgeMs) return null;
  return ctx.reqId;
}

async function downloadEncryptedAttachment(session, url, aeskey, kind, fileName, signal) {
  if (!url) return null;
  const normalizedKey = normalizeAesKeyBase64(aeskey);
  const downloaded = await media.download(url, {
    connId: session.conn.id,
    maxBytes: MAX_FILE_BYTES,
    filename: fileName || `${kind}.bin`,
    decrypt: normalizedKey ? { algorithm: 'aes-256-cbc', keyBase64: normalizedKey, blockSize: 32 } : undefined,
    signal,
  });
  return {
    ref: downloaded.ref,
    relativePath: downloaded.relativePath,
    kind,
  };
}

async function handleMsgCallback(session, headers, body, signal) {
  const reqId = String(headers?.req_id ?? '');
  const chatType = Number(body?.chattype === 'group' ? 2 : body?.chattype === 'single' ? 1 : (body?.chat_type ?? 1));
  const isGroup = chatType === 2;
  const senderId = String(body?.from?.userid ?? body?.sender_id ?? 'unknown');
  const senderName = String(body?.from?.name ?? senderId);
  const chatId = isGroup ? String(body?.chatid ?? senderId) : senderId;
  const conversationKey = isGroup ? `group:${chatId}` : `dm:${chatId}`;

  if (reqId) {
    session.replyContexts.set(conversationKey, { reqId, receivedAt: Date.now(), isCard: false });
  }

  const msgType = String(body?.msgtype ?? 'text').toLowerCase();
  let text = '';
  const attachments = [];

  if (msgType === 'text') {
    text = String(body?.text?.content ?? '').trim();
  } else if (msgType === 'voice') {
    const transcript = String(body?.voice?.content ?? '').trim();
    const voiceUrl = body?.voice?.url;
    const aeskey = body?.voice?.aeskey ?? body?.aeskey;
    if (voiceUrl) {
      try {
        const att = await downloadEncryptedAttachment(session, voiceUrl, aeskey, 'audio', 'voice.amr', signal);
        if (att) {
          if (transcript) att.transcript = transcript;
          attachments.push(att);
        }
      } catch (err) {
        session.conn.log('warn', `WeCom voice download failed: ${err?.message ?? err}`);
      }
    }
    if (transcript && attachments.length === 0) text = transcript;
  } else if (msgType === 'image' || msgType === 'file' || msgType === 'video') {
    const part = body?.[msgType] ?? {};
    const url = part.url;
    const aeskey = part.aeskey ?? body?.aeskey;
    const fileName = part.filename ?? part.name ?? `${msgType}.${msgType === 'image' ? 'png' : 'bin'}`;
    if (url) {
      try {
        const att = await downloadEncryptedAttachment(session, url, aeskey, msgType, fileName, signal);
        if (att) attachments.push(att);
      } catch (err) {
        session.conn.log('warn', `WeCom ${msgType} download failed: ${err?.message ?? err}`);
      }
    }
  } else if (msgType === 'mixed' && Array.isArray(body?.mixed?.msg_item)) {
    const parts = [];
    for (const item of body.mixed.msg_item) {
      if (item?.msgtype === 'text' && item.text?.content) parts.push(String(item.text.content));
      if (item?.msgtype === 'image' && item.image?.url) {
        try {
          const att = await downloadEncryptedAttachment(session, item.image.url, item.image.aeskey ?? body?.aeskey, 'image', 'image.png', signal);
          if (att) attachments.push(att);
        } catch (err) {
          session.conn.log('warn', `WeCom mixed image download failed: ${err?.message ?? err}`);
        }
      }
    }
    text = parts.join('\n').trim();
  }

  if (!text && attachments.length === 0) return;

  await session.conn.receive({
    kind: 'message',
    messageId: String(body?.msgid ?? makeReqId('wcmsg')),
    conversationKey,
    conversationTitle: isGroup ? String(body?.chatname ?? chatId) : senderName,
    conversationType: isGroup ? 'group' : 'dm',
    senderId,
    senderName,
    text,
    mentioned: isGroup ? true : false, // WeCom long connection only delivers @mentioned group messages
    timestamp: body?.create_time ? Number(body.create_time) * 1000 : Date.now(),
    attachments,
  });
}

async function handleEventCallback(session, headers, body) {
  const reqId = String(headers?.req_id ?? '');
  const eventType = String(body?.event?.eventtype ?? body?.eventtype ?? '').toLowerCase();

  if (eventType === 'disconnected_event' || eventType === 'kicked') {
    session.conflicted = true;
    session.conn.status('conflict', 'WeCom connection replaced by another active client.');
    if (session.ws && !session.ws.closed) {
      try { await session.ws.close(1000, 'conflict'); } catch {}
    }
    return;
  }

  if (eventType === 'template_card_event') {
    const ev = body?.event?.template_card_event ?? body?.template_card_event ?? {};
    const actionKey = String(ev?.event_key ?? ev?.task_id ?? '');
    if (!actionKey) return;
    const senderId = String(body?.from?.userid ?? 'unknown');
    const isGroup = body?.chattype === 'group' || Number(body?.chat_type ?? 1) === 2;
    const chatId = isGroup ? String(body?.chatid ?? senderId) : senderId;
    const conversationKey = isGroup ? `group:${chatId}` : `dm:${chatId}`;
    if (reqId) {
      session.replyContexts.set(conversationKey, { reqId, receivedAt: Date.now(), isCard: true });
    }
    await session.conn.receive({
      kind: 'callback',
      conversationKey,
      senderId,
      senderName: senderId,
      data: actionKey,
    });
  }
}

async function runWeComLoop(session) {
  const { conn } = session;
  let attempt = 0;
  const backoffs = [1000, 3000, 10000, 30000];

  while (!conn.signal.aborted && !session.conflicted) {
    conn.status('connecting', attempt === 0 ? 'Connecting to WeCom...' : `Reconnecting (#${attempt})...`);
    let ws = null;
    let heartbeatTimer = null;

    try {
      ws = await socket(session.wsUrl, { signal: conn.signal });
      session.ws = ws;

      const subReqId = makeReqId('sub');
      const subPromise = sendWsRequest(session, 'aibot_subscribe', {
        bot_id: session.botId,
        secret: session.secret,
      }, { req_id: subReqId }, 15000);

      // Pump receive frames in parallel while awaiting subscribe response
      let subscribed = false;
      const pumpDone = (async () => {
        while (!conn.signal.aborted && !ws.closed) {
          const next = await ws.receive();
          if (next.done || !next.value) break;
          const raw = next.value.kind === 'text' ? next.value.text : '';
          if (!raw) continue;
          let frame = null;
          try { frame = JSON.parse(raw); } catch { continue; }

          const reqId = frame?.headers?.req_id;
          if (reqId && session.pending.has(reqId) && !frame?.cmd) {
            const waiter = session.pending.get(reqId);
            session.pending.delete(reqId);
            clearTimeout(waiter.timer);
            waiter.resolve(frame);
            continue;
          }
          if (reqId && session.pending.has(reqId) && frame?.errcode !== undefined) {
            const waiter = session.pending.get(reqId);
            session.pending.delete(reqId);
            clearTimeout(waiter.timer);
            waiter.resolve(frame);
            continue;
          }

          const cmd = String(frame?.cmd ?? '');
          if (cmd === 'aibot_msg_callback') {
            Promise.resolve()
              .then(() => handleMsgCallback(session, frame.headers, frame.body, conn.signal))
              .catch(err => conn.log('error', `WeCom msg dispatch error: ${err?.message ?? err}`));
          } else if (cmd === 'aibot_event_callback') {
            Promise.resolve()
              .then(() => handleEventCallback(session, frame.headers, frame.body))
              .catch(err => conn.log('error', `WeCom event dispatch error: ${err?.message ?? err}`));
          }
        }
      })();

      const subResp = await subPromise;
      const subCode = Number(subResp?.errcode ?? 0);
      if (subCode !== 0) {
        if (subCode === 40001 || subCode === 40014 || subCode === 42001) {
          conn.status('needs_login', `WeCom authentication failed (${subCode}): ${subResp?.errmsg ?? ''}`);
          return;
        }
        throw new Error(`WeCom subscribe failed (${subCode}): ${subResp?.errmsg ?? ''}`);
      }

      subscribed = true;
      attempt = 0;
      conn.status('online', 'WeCom long connection online');

      heartbeatTimer = setInterval(() => {
        if (!ws.closed && !conn.signal.aborted) {
          sendWsRequest(session, 'ping', {}, {}, 10000).catch(() => {});
        }
      }, HEARTBEAT_INTERVAL_MS);

      await pumpDone;
      if (!subscribed) break;
    } catch (err) {
      if (conn.signal.aborted || session.conflicted) break;
      conn.log('warn', `WeCom WS error: ${err?.message ?? err}`);
      conn.status('error', String(err?.message ?? err));
    } finally {
      if (heartbeatTimer) clearInterval(heartbeatTimer);
      for (const [, waiter] of session.pending) {
        clearTimeout(waiter.timer);
        waiter.reject(new Error('WeCom socket closed.'));
      }
      session.pending.clear();
      session.ws = null;
      if (ws && !ws.closed) {
        try { await ws.close(1000, 'reconnect'); } catch {}
      }
    }

    if (conn.signal.aborted || session.conflicted) break;
    const waitMs = backoffs[Math.min(attempt, backoffs.length - 1)];
    attempt++;
    await sleep(waitMs, conn.signal);
  }
}

async function sendStreamMessage(session, conversationKey, streamId, text, finish, preferredReqId) {
  const target = parseConversationTarget(conversationKey);
  const content = truncateUtf8(text || '…', MAX_STREAM_UTF8_BYTES);
  const body = {
    msgtype: 'stream',
    stream: {
      id: streamId,
      finish: Boolean(finish),
      content,
    },
  };

  if (preferredReqId) {
    return sendWeComCommand(session, 'aibot_respond_msg', body, { req_id: preferredReqId });
  }
  return sendWeComCommand(session, 'aibot_send_msg', {
    chatid: target.chatId,
    chat_type: target.chatType,
    ...body,
  });
}

async function uploadMediaChunks(session, fileRef, mediaType, fileName, signal) {
  const info = await media.inspect(fileRef, { signal });
  const totalSize = Number(info?.bytes ?? 0);
  const md5 = String(info?.md5 ?? '');
  const totalChunks = Math.max(1, Math.ceil(totalSize / CHUNK_SIZE_BYTES));
  if (totalChunks > MAX_UPLOAD_CHUNKS) {
    return { ok: false, error: `File requires ${totalChunks} chunks (max ${MAX_UPLOAD_CHUNKS}).` };
  }

  const initRes = await sendWeComCommand(session, 'aibot_upload_media_init', {
    type: mediaType,
    filename: fileName,
    total_size: totalSize,
    total_chunks: totalChunks,
    md5,
  });
  if (!initRes.ok) return initRes;
  const uploadId = initRes.resp?.body?.upload_id ?? initRes.resp?.upload_id;
  if (!uploadId) return { ok: false, error: 'WeCom upload init did not return upload_id.' };

  for (let idx = 0; idx < totalChunks; idx++) {
    const chunk = await media.readChunk(fileRef, {
      offset: idx * CHUNK_SIZE_BYTES,
      length: CHUNK_SIZE_BYTES,
      signal,
    });
    const chunkRes = await sendWeComCommand(session, 'aibot_upload_media_chunk', {
      upload_id: uploadId,
      chunk_index: idx,
      base64_data: chunk.base64,
    });
    if (!chunkRes.ok) return chunkRes;
  }

  const finRes = await sendWeComCommand(session, 'aibot_upload_media_finish', { upload_id: uploadId });
  if (!finRes.ok) return finRes;
  const mediaId = finRes.resp?.body?.media_id ?? finRes.resp?.media_id;
  if (!mediaId) return { ok: false, error: 'WeCom upload finish did not return media_id.' };
  return { ok: true, mediaId };
}

async function handleSend(req, conn) {
  const session = activeSessions.get(String(req?.connId ?? conn?.id ?? ''));
  if (!session) return { ok: false, error: 'WeCom channel is not running.' };

  const rawOp = String(req?.op ?? 'send');
  const op = rawOp === 'stream'
    ? (req?.phase === 'begin' ? 'streamBegin' : req?.phase === 'end' ? 'streamEnd' : 'streamUpdate')
    : rawOp;
  const conversationKey = String(req?.conversationKey ?? '');
  const target = parseConversationTarget(conversationKey);
  const signal = session.conn.signal;

  if (op === 'send') {
    const text = String(req?.text ?? '');
    const buttons = Array.isArray(req?.buttons) ? req.buttons : [];
    const freshReqId = getFreshReplyReqId(session, conversationKey);

    if (buttons.length > 0) {
      const taskId = makeReqId('task');
      const cardBody = {
        msgtype: 'template_card',
        template_card: {
          card_type: 'button_interaction',
          main_title: { title: 'Octopus' },
          sub_title_text: truncateUtf8(text, 512),
          task_id: taskId,
          button_list: buttons.slice(0, 6).map(b => ({
            text: String(b.label ?? 'OK'),
            style: b.style === 'danger' ? 3 : 1,
            key: String(b.data ?? ''),
          })),
        },
      };
      const res = freshReqId
        ? await sendWeComCommand(session, 'aibot_respond_msg', cardBody, { req_id: freshReqId })
        : await sendWeComCommand(session, 'aibot_send_msg', { chatid: target.chatId, chat_type: target.chatType, ...cardBody });
      return res.ok ? { ok: true, messageId: taskId } : { ok: false, errorCode: res.errorCode, error: res.error };
    }

    const mdBody = {
      msgtype: 'markdown',
      markdown: { content: truncateUtf8(text, MAX_STREAM_UTF8_BYTES) },
    };
    const res = freshReqId
      ? await sendWeComCommand(session, 'aibot_respond_msg', mdBody, { req_id: freshReqId })
      : await sendWeComCommand(session, 'aibot_send_msg', { chatid: target.chatId, chat_type: target.chatType, ...mdBody });
    return res.ok ? { ok: true, messageId: makeReqId('wcmsg') } : { ok: false, errorCode: res.errorCode, error: res.error };
  }

  if (op === 'streamBegin') {
    const streamId = makeReqId('wcs');
    const reqId = getFreshReplyReqId(session, conversationKey);
    const text = String(req?.text ?? '…');
    const statusLine = req?.status ? String(req.status) : null;
    const rendered = statusLine ? `${statusLine}\n\n${text}` : text;
    const res = await sendStreamMessage(session, conversationKey, streamId, rendered, false, reqId);
    if (!res.ok) return { ok: false, errorCode: res.errorCode, error: res.error };
    session.streams.set(streamId, { activeStreamId: streamId, conversationKey, reqId, startedAt: Date.now() });
    return { ok: true, streamId, messageId: streamId };
  }

  if (op === 'streamUpdate') {
    const streamId = String(req?.streamId ?? '');
    const st = session.streams.get(streamId);
    if (!st) return { ok: false, error: 'Unknown WeCom streamId.' };
    const text = String(req?.text ?? '');
    const statusLine = req?.status ? String(req.status) : null;
    const rendered = statusLine ? `${statusLine}\n\n${text}` : text;
    const res = await sendStreamMessage(session, st.conversationKey, st.activeStreamId, rendered, false, st.reqId);
    if (!res.ok && String(res.errorCode) === String(ERR_STREAM_TIMEOUT)) {
      // 10-minute stream expired (846608): rotate active stream id while keeping host's streamId handle valid.
      st.activeStreamId = makeReqId('wcs');
      st.reqId = null;
      const retry = await sendStreamMessage(session, st.conversationKey, st.activeStreamId, rendered, false, null);
      return retry.ok ? { ok: true, streamId } : { ok: false, errorCode: retry.errorCode, error: retry.error };
    }
    return res.ok ? { ok: true, streamId } : { ok: false, errorCode: res.errorCode, error: res.error };
  }

  if (op === 'streamEnd') {
    const streamId = String(req?.streamId ?? '');
    const st = session.streams.get(streamId);
    const text = String(req?.text ?? '');
    session.streams.delete(streamId);
    if (!st) return handleSend({ ...req, op: 'send' }, conn);
    const res = await sendStreamMessage(session, st.conversationKey, st.activeStreamId, text, true, st.reqId);
    if (!res.ok && String(res.errorCode) === String(ERR_STREAM_TIMEOUT)) {
      return handleSend({ ...req, op: 'send' }, conn);
    }
    return res.ok ? { ok: true, streamId, messageId: st.activeStreamId } : { ok: false, errorCode: res.errorCode, error: res.error };
  }

  if (op === 'edit') {
    const cardReqId = getFreshReplyReqId(session, conversationKey, 4800, true);
    if (!cardReqId) return { ok: true, degraded: 'unsupported' };
    const text = String(req?.text ?? '');
    const res = await sendWeComCommand(session, 'aibot_respond_update_msg', {
      response_type: 'update_template_card',
      template_card: {
        card_type: 'text_notice',
        main_title: { title: 'Octopus' },
        sub_title_text: truncateUtf8(text, 512),
      },
    }, { req_id: cardReqId });
    return res.ok ? { ok: true, messageId: String(req?.messageId ?? '') } : { ok: false, errorCode: res.errorCode, error: res.error };
  }

  if (op === 'sendFile') {
    const fileRef = String(req?.fileRef ?? '');
    const fileName = String(req?.fileName ?? 'file.bin');
    const ext = fileExtension(fileName);
    const mediaType = IMAGE_EXTENSIONS.has(ext)
      ? 'image'
      : VIDEO_EXTENSIONS.has(ext)
        ? 'video'
        : VOICE_EXTENSIONS.has(ext)
          ? 'voice'
          : 'file';
    const maxBytes = mediaType === 'voice'
      ? MAX_VOICE_BYTES
      : (mediaType === 'image' || mediaType === 'video')
        ? MAX_IMAGE_OR_VIDEO_BYTES
        : MAX_FILE_BYTES;

    const info = await media.inspect(fileRef, { signal });
    if (Number(info?.bytes ?? 0) > maxBytes) {
      return { ok: false, error: `File exceeds WeCom ${mediaType} limit (${maxBytes} bytes).` };
    }

    const uploaded = await uploadMediaChunks(session, fileRef, mediaType, fileName, signal);
    if (!uploaded.ok) return { ok: false, errorCode: uploaded.errorCode, error: uploaded.error };

    const sendRes = await sendWeComCommand(session, 'aibot_send_msg', {
      chatid: target.chatId,
      chat_type: target.chatType,
      msgtype: mediaType,
      [mediaType]: { media_id: uploaded.mediaId },
    });
    return sendRes.ok ? { ok: true, messageId: uploaded.mediaId } : { ok: false, errorCode: sendRes.errorCode, error: sendRes.error };
  }

  return { ok: true, degraded: 'unsupported' };
}

export function activate(ctx) {
  ctx.subscriptions.push(
    channels.register('wecom', {
      async verify(input) {
        const botId = String(input?.botId ?? input?.credentials?.botId ?? '').trim();
        const secret = String(input?.secret ?? input?.credentials?.secret ?? '').trim();
        if (!botId || !secret) {
          return { ok: false, error: 'Bot ID and Secret are required.' };
        }
        const wsUrl = resolveWsUrl(input?.settings ?? input);
        let ws = null;
        try {
          ws = await socket(wsUrl);
          const reqId = makeReqId('verify');
          await ws.send(JSON.stringify({
            cmd: 'aibot_subscribe',
            headers: { req_id: reqId },
            body: { bot_id: botId, secret },
          }));
          const next = await ws.receive();
          if (next.done || !next.value || next.value.kind !== 'text') {
            return { ok: false, error: 'WeCom server closed before subscribe ack.' };
          }
          const resp = JSON.parse(next.value.text);
          const code = Number(resp?.errcode ?? 0);
          if (code !== 0) {
            return { ok: false, error: resp?.errmsg ?? `WeCom error ${code}` };
          }
          return { ok: true, accountId: botId, displayName: `WeCom (${botId.slice(0, 12)})` };
        } catch (err) {
          return { ok: false, error: String(err?.message ?? err) };
        } finally {
          if (ws && !ws.closed) {
            try { await ws.close(1000, 'verify_done'); } catch {}
          }
        }
      },

      async start(conn) {
        const session = createSessionState(conn);
        if (!session.botId || !session.secret) {
          conn.status('needs_login', 'WeCom Bot ID / Secret missing.');
          return;
        }
        activeSessions.set(conn.id, session);
        try {
          await runWeComLoop(session);
        } finally {
          if (activeSessions.get(conn.id) === session) activeSessions.delete(conn.id);
        }
      },

      async stop(conn) {
        const session = activeSessions.get(conn.id);
        activeSessions.delete(conn.id);
        if (session?.ws && !session.ws.closed) {
          try { await session.ws.close(1000, 'stopped'); } catch {}
        }
      },

      send: handleSend,
    }),
  );
}
