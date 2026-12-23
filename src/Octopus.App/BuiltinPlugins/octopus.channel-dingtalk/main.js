import { channels, media, net, socket } from 'octopus';

const DEFAULT_API_BASE = 'https://api.dingtalk.com';
const DEFAULT_OAPI_BASE = 'https://oapi.dingtalk.com';
const DEFAULT_CARD_TEMPLATE = '382e4302-551d-4880-bf29-a30acfab2e71.schema';
const MAX_MSG_PARAM_BYTES = 14000; // Leave headroom under DingTalk's 15000 B msgParam limit
const MAX_IMAGE_UPLOAD_BYTES = 10 * 1024 * 1024;
const MAX_AUDIO_UPLOAD_BYTES = 2 * 1024 * 1024;
const MAX_FILE_UPLOAD_BYTES = 20 * 1024 * 1024;
const IMAGE_EXTENSIONS = new Set(['.png', '.jpg', '.jpeg', '.webp', '.gif']);
const AUDIO_EXTENSIONS = new Set(['.amr', '.mp3', '.wav', '.ogg']);

const textEncoder = new TextEncoder();

const sleep = (ms, signal) => new Promise(resolve => {
  if (signal?.aborted) { resolve(); return; }
  const t = setTimeout(resolve, Math.max(16, ms));
  signal?.addEventListener('abort', () => { clearTimeout(t); resolve(); });
});

function resolveApiBase(settings) {
  const custom = settings?.apiBaseUrl;
  if (typeof custom === 'string' && custom.trim().length > 0) {
    return custom.trim().replace(/\/+$/, '');
  }
  return DEFAULT_API_BASE;
}

function resolveOapiBase(settings) {
  const custom = settings?.oapiBaseUrl ?? settings?.apiBaseUrl;
  if (typeof custom === 'string' && custom.trim().length > 0) {
    return custom.trim().replace(/\/+$/, '');
  }
  return DEFAULT_OAPI_BASE;
}

function resolveCardTemplate(settings) {
  const tpl = settings?.cardTemplateId;
  return typeof tpl === 'string' && tpl.trim().length > 0 ? tpl.trim() : DEFAULT_CARD_TEMPLATE;
}

function parseConversationTarget(conversationKey) {
  const raw = String(conversationKey ?? '').trim();
  if (raw.startsWith('dm:')) return { isGroup: false, id: raw.slice(3) };
  if (raw.startsWith('group:')) return { isGroup: true, id: raw.slice(6) };
  return { isGroup: false, id: raw };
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

function makeTrackId(prefix) {
  return `${prefix}_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 10)}`;
}

// DingTalk standard edition limit: 20 QPS client-side token bucket.
function createQpsPacer(maxPerSec = 20) {
  const timestamps = [];
  return async function pace(signal) {
    while (!signal?.aborted) {
      const now = Date.now();
      while (timestamps.length > 0 && now - timestamps[0] >= 1000) timestamps.shift();
      if (timestamps.length < maxPerSec) {
        timestamps.push(now);
        return;
      }
      const waitMs = Math.max(20, 1000 - (now - timestamps[0]) + 10);
      await sleep(waitMs, signal);
    }
  };
}

function buildStreamingCardData(text, statusLine, buttons) {
  const content = statusLine ? `${statusLine}\n\n${text}` : text;
  const paramMap = {
    content: truncateUtf8(content || '…', MAX_MSG_PARAM_BYTES),
  };
  if (Array.isArray(buttons) && buttons.length > 0) {
    paramMap.actions = JSON.stringify(buttons.slice(0, 6).map(b => ({
      label: String(b.label ?? 'OK'),
      callback_data: String(b.data ?? ''),
      style: b.style === 'danger' ? 'danger' : 'primary',
    })));
  }
  return { cardParamMap: paramMap };
}

const activeSessions = new Map();

function createSessionState(conn) {
  return {
    conn,
    clientId: String(conn.credentials?.clientId ?? '').trim(),
    clientSecret: String(conn.credentials?.clientSecret ?? '').trim(),
    apiBase: resolveApiBase(conn.settings),
    oapiBase: resolveOapiBase(conn.settings),
    cardTemplateId: resolveCardTemplate(conn.settings),
    accessToken: null,
    tokenExpiresAt: 0,
    pace: createQpsPacer(20),
    streams: new Map(), // streamId -> { outTrackId, conversationKey, openSpaceId, startedAt, finalized }
    webhooks: new Map(), // conversationKey -> { url, expiresAt }
    ws: null,
  };
}

async function fetchAccessToken(apiBase, clientId, clientSecret, signal) {
  const res = await net.fetch(`${apiBase}/v1.0/oauth2/accessToken`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ appKey: clientId, appSecret: clientSecret }),
    signal,
    timeoutMs: 15000,
  });
  let payload = null;
  try { payload = await res.json(); } catch {}
  if (!res.ok || !payload?.accessToken) {
    return {
      ok: false,
      status: res.status,
      error: payload?.message ?? `HTTP ${res.status}`,
    };
  }
  return {
    ok: true,
    accessToken: String(payload.accessToken),
    expireIn: Number(payload.expireIn ?? 7200),
  };
}

async function getAccessToken(session, signal, forceRefresh = false) {
  const now = Date.now();
  if (!forceRefresh && session.accessToken && now < session.tokenExpiresAt - 120000) {
    return session.accessToken;
  }
  const tok = await fetchAccessToken(session.apiBase, session.clientId, session.clientSecret, signal);
  if (!tok.ok) {
    throw new Error(`DingTalk accessToken failed: ${tok.error}`);
  }
  session.accessToken = tok.accessToken;
  session.tokenExpiresAt = now + tok.expireIn * 1000;
  return session.accessToken;
}

async function dingtalkApi(session, method, path, body, signal, allowRetry = true) {
  await session.pace(signal);
  const token = await getAccessToken(session, signal);
  const res = await net.fetch(`${session.apiBase}${path}`, {
    method,
    headers: {
      'Content-Type': 'application/json',
      'x-acs-dingtalk-access-token': token,
    },
    body: body !== undefined ? JSON.stringify(body) : undefined,
    signal,
    timeoutMs: 20000,
  });

  let payload = null;
  try { payload = await res.json(); } catch {}

  // Token expired (HTTP 401 or InvalidAuthentication) -> refresh and retry once.
  if (allowRetry && (res.status === 401 || payload?.code === 'InvalidAuthentication')) {
    await getAccessToken(session, signal, true);
    return dingtalkApi(session, method, path, body, signal, false);
  }

  // QpsLimit (HTTP 403 / 429) -> back off 2s and retry once per verified DingTalk connector behavior.
  if (allowRetry && ((res.status === 403 && String(payload?.code ?? '').includes('QpsLimit')) || res.status === 429)) {
    await sleep(2000, signal);
    return dingtalkApi(session, method, path, body, signal, false);
  }

  if (!res.ok) {
    return {
      ok: false,
      status: res.status,
      errorCode: payload?.code ? String(payload.code) : String(res.status),
      error: payload?.message ?? `HTTP ${res.status}`,
      payload,
    };
  }
  return { ok: true, status: res.status, payload };
}

async function getValidWebhook(session, conversationKey) {
  let entry = session.webhooks.get(conversationKey);
  if (!entry) {
    try {
      const saved = await session.conn.state.get(`webhook:${conversationKey}`);
      if (saved && typeof saved === 'object' && typeof saved.url === 'string') {
        entry = saved;
        session.webhooks.set(conversationKey, entry);
      }
    } catch {}
  }
  if (!entry || typeof entry.url !== 'string' || !entry.url) return null;
  if (entry.expiresAt && Date.now() >= Number(entry.expiresAt) - 5000) {
    return null;
  }
  return entry.url;
}

async function sendViaSessionWebhook(session, conversationKey, text, signal) {
  const url = await getValidWebhook(session, conversationKey);
  if (!url) return null;
  const body = {
    msgtype: 'markdown',
    markdown: {
      title: 'Octopus',
      text: truncateUtf8(text, MAX_MSG_PARAM_BYTES),
    },
  };
  const res = await net.fetch(url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
    signal,
    timeoutMs: 15000,
  });
  let payload = null;
  try { payload = await res.json(); } catch {}
  if (!res.ok || (payload?.errcode && payload.errcode !== 0)) {
    return { ok: false, status: res.status, error: payload?.errmsg ?? `HTTP ${res.status}` };
  }
  return { ok: true, messageId: payload?.processQueryKey ?? makeTrackId('dtwh') };
}

async function sendViaOpenApi(session, conversationKey, msgKey, msgParamObj, signal) {
  const target = parseConversationTarget(conversationKey);
  const msgParam = JSON.stringify(msgParamObj);
  if (target.isGroup) {
    const res = await dingtalkApi(session, 'POST', '/v1.0/robot/groupMessages/send', {
      robotCode: session.clientId,
      openConversationId: target.id,
      msgKey,
      msgParam,
    }, signal);
    return res.ok
      ? { ok: true, messageId: res.payload?.processQueryKey ?? makeTrackId('dtgrp') }
      : { ok: false, statusCode: res.status, errorCode: res.errorCode, error: res.error };
  }
  const res = await dingtalkApi(session, 'POST', '/v1.0/robot/oToMessages/batchSend', {
    robotCode: session.clientId,
    userIds: [target.id],
    msgKey,
    msgParam,
  }, signal);
  return res.ok
    ? { ok: true, messageId: res.payload?.processQueryKey ?? makeTrackId('dtdm') }
    : { ok: false, statusCode: res.status, errorCode: res.errorCode, error: res.error };
}

function buildOpenSpaceId(conversationKey) {
  const target = parseConversationTarget(conversationKey);
  return target.isGroup
    ? `dtv1.card//IM_GROUP.${target.id}`
    : `dtv1.card//IM_ROBOT.${target.id}`;
}

async function createAndDeliverAiCard(session, conversationKey, text, statusLine, buttons, signal) {
  const target = parseConversationTarget(conversationKey);
  const outTrackId = makeTrackId('dtcard');
  const openSpaceId = buildOpenSpaceId(conversationKey);
  const createRes = await dingtalkApi(session, 'POST', '/v1.0/card/instances', {
    cardTemplateId: session.cardTemplateId,
    outTrackId,
    cardData: buildStreamingCardData(text, statusLine, buttons),
    callbackType: 'STREAM',
    imGroupOpenSpaceModel: { supportForward: true },
    imRobotOpenSpaceModel: { supportForward: true },
  }, signal);
  if (!createRes.ok) return createRes;

  const deliverBody = {
    outTrackId,
    openSpaceId,
    userIdType: 1,
  };
  if (target.isGroup) {
    deliverBody.imGroupOpenDeliverModel = { robotCode: session.clientId };
  } else {
    deliverBody.imRobotOpenDeliverModel = { spaceType: 'IM_ROBOT', robotCode: session.clientId };
  }
  const deliverRes = await dingtalkApi(session, 'POST', '/v1.0/card/instances/deliver', deliverBody, signal);
  if (!deliverRes.ok) return deliverRes;
  return { ok: true, outTrackId, openSpaceId };
}

async function streamUpdateAiCard(session, outTrackId, text, statusLine, isFinalize, signal) {
  const content = statusLine ? `${statusLine}\n\n${text}` : text;
  const encodedBytes = textEncoder.encode(content).length;
  if (encodedBytes > MAX_MSG_PARAM_BYTES) {
    return { ok: false, errorCode: 'ContentTooLong', error: `Card content (${encodedBytes} B) exceeds DingTalk msgParam limit.` };
  }
  return dingtalkApi(session, 'PUT', '/v1.0/card/streaming', {
    outTrackId,
    guid: makeTrackId('dtguid'),
    key: 'content',
    content: content || '…',
    isFull: true,
    isFinalize: Boolean(isFinalize),
    isError: false,
  }, signal);
}

async function downloadDingTalkMedia(session, downloadCode, kind, fileName, signal) {
  if (!downloadCode) return null;
  const res = await dingtalkApi(session, 'POST', '/v1.0/robot/messageFiles/download', {
    downloadCode,
    robotCode: session.clientId,
  }, signal);
  const downloadUrl = res.ok ? res.payload?.downloadUrl : null;
  if (!downloadUrl) return null;
  const downloaded = await media.download(downloadUrl, {
    connId: session.conn.id,
    maxBytes: MAX_FILE_UPLOAD_BYTES,
    filename: fileName || `${kind}.bin`,
    signal,
  });
  return {
    ref: downloaded.ref,
    relativePath: downloaded.relativePath,
    kind,
  };
}

async function handleInboundBotMessage(session, payload, signal) {
  const isGroup = String(payload?.conversationType ?? '1') === '2';
  const senderId = String(payload?.senderStaffId ?? payload?.senderId ?? 'unknown');
  const senderName = String(payload?.senderNick ?? senderId);
  const convId = isGroup ? String(payload?.conversationId ?? senderId) : senderId;
  const conversationKey = isGroup ? `group:${convId}` : `dm:${convId}`;
  const conversationTitle = isGroup ? String(payload?.conversationTitle ?? convId) : senderName;

  if (typeof payload?.sessionWebhook === 'string' && payload.sessionWebhook.trim().length > 0) {
    const entry = {
      url: payload.sessionWebhook.trim(),
      expiresAt: Number(payload.sessionWebhookExpiredTime ?? (Date.now() + 3600 * 1000)),
    };
    session.webhooks.set(conversationKey, entry);
    try { await session.conn.state.set(`webhook:${conversationKey}`, entry); } catch {}
  }

  const msgType = String(payload?.msgtype ?? 'text').toLowerCase();
  let text = '';
  const attachments = [];

  if (msgType === 'text') {
    text = String(payload?.text?.content ?? '').trim();
  } else if (msgType === 'richtext' && Array.isArray(payload?.content?.richText)) {
    const parts = [];
    for (const seg of payload.content.richText) {
      if (typeof seg?.text === 'string') parts.push(seg.text);
      if (seg?.downloadCode) {
        try {
          const att = await downloadDingTalkMedia(session, seg.downloadCode, 'image', 'image.png', signal);
          if (att) attachments.push(att);
        } catch (err) {
          session.conn.log('warn', `DingTalk richText image download failed: ${err?.message ?? err}`);
        }
      }
    }
    text = parts.join(' ').trim();
  } else if (msgType === 'picture' || msgType === 'file' || msgType === 'audio' || msgType === 'video') {
    const downloadCode = payload?.content?.downloadCode;
    const recognition = typeof payload?.content?.recognition === 'string' ? payload.content.recognition.trim() : '';
    const kind = msgType === 'picture' ? 'image' : msgType;
    const fileName = payload?.content?.fileName ?? `${kind}.${kind === 'image' ? 'png' : kind === 'audio' ? 'amr' : 'bin'}`;
    if (downloadCode) {
      try {
        const att = await downloadDingTalkMedia(session, downloadCode, kind, fileName, signal);
        if (att) {
          if (kind === 'audio' && recognition) att.transcript = recognition;
          attachments.push(att);
        }
      } catch (err) {
        session.conn.log('warn', `DingTalk ${kind} download failed: ${err?.message ?? err}`);
      }
    }
    if (kind === 'audio' && recognition && attachments.length === 0) {
      text = recognition;
    }
  }

  if (!text && attachments.length === 0) return;

  // DingTalk Stream only delivers group messages that @mentioned the bot.
  const mentioned = isGroup ? true : false;
  await session.conn.receive({
    kind: 'message',
    messageId: String(payload?.msgId ?? makeTrackId('dtmsg')),
    conversationKey,
    conversationTitle,
    conversationType: isGroup ? 'group' : 'dm',
    senderId,
    senderName,
    text,
    mentioned,
    timestamp: payload?.createAt ? Number(payload.createAt) : Date.now(),
    attachments,
  });
}

async function handleCardCallback(session, payload) {
  let actionData = '';
  try {
    const content = typeof payload?.content === 'string' ? JSON.parse(payload.content) : payload?.content;
    const params = content?.cardPrivateData?.params ?? content?.params ?? {};
    actionData = String(params.callback_data ?? params.data ?? payload?.callbackData ?? '');
  } catch {}
  if (!actionData) return;

  const senderId = String(payload?.userId ?? payload?.staffId ?? 'unknown');
  const convId = String(payload?.openConversationId ?? senderId);
  const isGroup = String(payload?.spaceType ?? '').toUpperCase() === 'IM_GROUP';
  await session.conn.receive({
    kind: 'callback',
    conversationKey: isGroup ? `group:${convId}` : `dm:${senderId}`,
    senderId,
    senderName: senderId,
    data: actionData,
  });
}

async function ackStreamFrame(ws, messageId, code = 200, message = 'OK', data = '{}') {
  await ws.send(JSON.stringify({
    code,
    headers: {
      contentType: 'application/json',
      messageId: String(messageId ?? ''),
    },
    message,
    data: typeof data === 'string' ? data : JSON.stringify(data),
  }));
}

async function openStreamConnection(session, signal) {
  const res = await net.fetch(`${session.apiBase}/v1.0/gateway/connections/open`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({
      clientId: session.clientId,
      clientSecret: session.clientSecret,
      subscriptions: [
        { type: 'CALLBACK', topic: '/v1.0/im/bot/messages/get' },
        { type: 'CALLBACK', topic: '/v1.0/card/instances/callback' },
      ],
      ua: 'octopus-channel-dingtalk/1.0',
    }),
    signal,
    timeoutMs: 15000,
  });
  let payload = null;
  try { payload = await res.json(); } catch {}
  if (!res.ok || !payload?.endpoint || !payload?.ticket) {
    if (res.status === 401 || res.status === 403) {
      return { ok: false, authFailed: true, error: payload?.message ?? `HTTP ${res.status}` };
    }
    return { ok: false, error: payload?.message ?? `HTTP ${res.status}` };
  }
  const sep = payload.endpoint.includes('?') ? '&' : '?';
  return { ok: true, wsUrl: `${payload.endpoint}${sep}ticket=${encodeURIComponent(payload.ticket)}` };
}

async function runStreamLoop(session) {
  const { conn } = session;
  let attempt = 0;
  const backoffs = [1000, 3000, 10000, 30000];

  while (!conn.signal.aborted) {
    conn.status('connecting', attempt === 0 ? 'Connecting to DingTalk Stream...' : `Reconnecting (#${attempt})...`);
    let ws = null;
    try {
      const opened = await openStreamConnection(session, conn.signal);
      if (!opened.ok) {
        if (opened.authFailed) {
          conn.status('needs_login', `DingTalk authentication failed: ${opened.error}`);
          return;
        }
        throw new Error(opened.error);
      }

      ws = await socket(opened.wsUrl, { signal: conn.signal });
      session.ws = ws;
      attempt = 0;
      conn.status('online', 'DingTalk Stream connected');

      while (!conn.signal.aborted && !ws.closed) {
        const next = await ws.receive();
        if (next.done || !next.value) break;
        const raw = next.value.kind === 'text' ? next.value.text : '';
        if (!raw) continue;

        let frame = null;
        try { frame = JSON.parse(raw); } catch { continue; }
        const type = String(frame?.type ?? '').toUpperCase();
        const topic = String(frame?.headers?.topic ?? '');
        const messageId = String(frame?.headers?.messageId ?? '');

        if (type === 'SYSTEM') {
          if (topic === 'ping') {
            await ackStreamFrame(ws, messageId, 200, 'OK', frame.data ?? '{}');
          } else if (topic === 'disconnect') {
            conn.log('info', 'DingTalk Stream requested reconnect (SYSTEM disconnect).');
            break;
          }
          continue;
        }

        if (type === 'CALLBACK') {
          let dataObj = null;
          try {
            dataObj = typeof frame.data === 'string' ? JSON.parse(frame.data) : frame.data;
          } catch (err) {
            await ackStreamFrame(ws, messageId, 500, 'Invalid JSON', '{}');
            conn.log('error', `DingTalk callback JSON parse failed: ${err?.message ?? err}`);
            continue;
          }
          // Ack promptly within DingTalk's 3s deadline, then dispatch asynchronously.
          await ackStreamFrame(ws, messageId, 200, 'OK', '{}');
          if (topic === '/v1.0/im/bot/messages/get') {
            Promise.resolve()
              .then(() => handleInboundBotMessage(session, dataObj, conn.signal))
              .catch(err => conn.log('error', `DingTalk message dispatch failed: ${err?.message ?? err}`));
          } else if (topic === '/v1.0/card/instances/callback') {
            Promise.resolve()
              .then(() => handleCardCallback(session, dataObj))
              .catch(err => conn.log('error', `DingTalk card callback dispatch failed: ${err?.message ?? err}`));
          }
        }
      }
    } catch (err) {
      if (conn.signal.aborted) break;
      conn.log('warn', `DingTalk Stream loop error: ${err?.message ?? err}`);
      conn.status('error', String(err?.message ?? err));
    } finally {
      session.ws = null;
      if (ws && !ws.closed) {
        try { await ws.close(1000, 'reconnect'); } catch {}
      }
    }

    if (conn.signal.aborted) break;
    const waitMs = backoffs[Math.min(attempt, backoffs.length - 1)];
    attempt++;
    await sleep(waitMs, conn.signal);
  }
}

async function handleSend(req, conn) {
  const session = activeSessions.get(String(req?.connId ?? conn?.id ?? ''));
  if (!session) return { ok: false, error: 'DingTalk channel is not running.' };

  const rawOp = String(req?.op ?? 'send');
  const op = rawOp === 'stream'
    ? (req?.phase === 'begin' ? 'streamBegin' : req?.phase === 'end' ? 'streamEnd' : 'streamUpdate')
    : rawOp;
  const conversationKey = String(req?.conversationKey ?? '');
  const signal = session.conn.signal;

  if (op === 'send') {
    const text = String(req?.text ?? '');
    const buttons = Array.isArray(req?.buttons) ? req.buttons : [];
    if (buttons.length > 0) {
      const card = await createAndDeliverAiCard(session, conversationKey, text, null, buttons, signal);
      if (card.ok) return { ok: true, messageId: card.outTrackId };
    }
    const viaHook = await sendViaSessionWebhook(session, conversationKey, text, signal);
    if (viaHook?.ok) return viaHook;
    return sendViaOpenApi(session, conversationKey, 'sampleMarkdown', {
      title: 'Octopus',
      text: truncateUtf8(text, MAX_MSG_PARAM_BYTES),
    }, signal);
  }

  if (op === 'streamBegin') {
    const text = String(req?.text ?? '…');
    const statusLine = req?.status ? String(req.status) : null;
    const created = await createAndDeliverAiCard(session, conversationKey, text, statusLine, [], signal);
    if (!created.ok) return { ok: false, statusCode: created.status, errorCode: created.errorCode, error: created.error };
    session.streams.set(created.outTrackId, {
      outTrackId: created.outTrackId,
      conversationKey,
      openSpaceId: created.openSpaceId,
      startedAt: Date.now(),
      finalized: false,
    });
    return { ok: true, streamId: created.outTrackId, messageId: created.outTrackId };
  }

  if (op === 'streamUpdate') {
    const streamId = String(req?.streamId ?? '');
    const st = session.streams.get(streamId);
    if (!st || st.finalized) return { ok: false, error: 'Unknown or finalized DingTalk card stream.' };
    const text = String(req?.text ?? '');
    const statusLine = req?.status ? String(req.status) : null;
    // 10-minute watchdog: finalize proactively at 9.5 min.
    const elapsedMs = Date.now() - st.startedAt;
    const res = await streamUpdateAiCard(session, st.outTrackId, text, statusLine, elapsedMs >= 570000, signal);
    if (elapsedMs >= 570000) st.finalized = true;
    return res.ok ? { ok: true, streamId } : { ok: false, statusCode: res.status, errorCode: res.errorCode, error: res.error };
  }

  if (op === 'streamEnd') {
    const streamId = String(req?.streamId ?? '');
    const st = session.streams.get(streamId);
    const text = String(req?.text ?? '');
    if (!st) {
      return handleSend({ ...req, op: 'send' }, conn);
    }
    session.streams.delete(streamId);
    if (st.finalized) return { ok: true, streamId, messageId: st.outTrackId };
    st.finalized = true;
    const res = await streamUpdateAiCard(session, st.outTrackId, text, null, true, signal);
    if (res.ok) return { ok: true, streamId, messageId: st.outTrackId };
    // Fall back to regular markdown when card exceeds msgParam limit or expired.
    return handleSend({ ...req, op: 'send' }, conn);
  }

  if (op === 'edit') {
    const messageId = String(req?.messageId ?? '');
    const text = String(req?.text ?? '');
    if (!messageId) return { ok: false, error: 'messageId is required.' };
    const res = await streamUpdateAiCard(session, messageId, text, null, true, signal);
    return res.ok ? { ok: true, messageId } : { ok: false, statusCode: res.status, errorCode: res.errorCode, error: res.error };
  }

  if (op === 'sendFile') {
    const fileRef = String(req?.fileRef ?? '');
    const fileName = String(req?.fileName ?? 'file.bin');
    const ext = fileExtension(fileName);
    const isImage = IMAGE_EXTENSIONS.has(ext);
    const isAudio = AUDIO_EXTENSIONS.has(ext);
    const mediaType = isImage ? 'image' : isAudio ? 'voice' : 'file';
    const maxBytes = isImage ? MAX_IMAGE_UPLOAD_BYTES : isAudio ? MAX_AUDIO_UPLOAD_BYTES : MAX_FILE_UPLOAD_BYTES;

    const info = await media.inspect(fileRef, { signal });
    if (Number(info?.bytes ?? 0) > maxBytes) {
      return { ok: false, error: `File exceeds DingTalk ${mediaType} limit (${maxBytes} bytes).` };
    }

    const token = await getAccessToken(session, signal);
    const uploadRes = await media.upload(fileRef, {
      url: `${session.oapiBase}/media/upload?access_token=${encodeURIComponent(token)}&type=${mediaType}`,
      method: 'POST',
      fileField: 'media',
      fileName,
      signal,
    });
    let uploadJson = null;
    try { uploadJson = JSON.parse(uploadRes.body ?? '{}'); } catch {}
    if (uploadRes.status < 200 || uploadRes.status >= 300 || !uploadJson?.media_id) {
      return { ok: false, statusCode: uploadRes.status, error: uploadJson?.errmsg ?? `Upload HTTP ${uploadRes.status}` };
    }

    const msgKey = isImage ? 'sampleImageMsg' : 'sampleFile';
    const msgParam = isImage
      ? { photoURL: uploadJson.media_id }
      : { mediaId: uploadJson.media_id, fileName, fileType: ext.replace(/^\./, '') || 'bin' };
    return sendViaOpenApi(session, conversationKey, msgKey, msgParam, signal);
  }

  return { ok: true, degraded: 'unsupported' };
}

export function activate(ctx) {
  ctx.subscriptions.push(
    channels.register('dingtalk', {
      async verify(input) {
        const clientId = String(input?.clientId ?? input?.credentials?.clientId ?? '').trim();
        const clientSecret = String(input?.clientSecret ?? input?.credentials?.clientSecret ?? '').trim();
        if (!clientId || !clientSecret) {
          return { ok: false, error: 'Client ID and Client Secret are required.' };
        }
        const apiBase = resolveApiBase(input?.settings ?? input);
        const res = await fetchAccessToken(apiBase, clientId, clientSecret);
        if (!res.ok) {
          return { ok: false, error: res.error };
        }
        return {
          ok: true,
          accountId: clientId,
          displayName: `DingTalk (${clientId.slice(0, 12)})`,
        };
      },

      async start(conn) {
        const session = createSessionState(conn);
        if (!session.clientId || !session.clientSecret) {
          conn.status('needs_login', 'DingTalk Client ID / Client Secret missing.');
          return;
        }
        activeSessions.set(conn.id, session);
        try {
          await runStreamLoop(session);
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
