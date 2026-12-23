import { channels, media, net, socket } from 'octopus';
import { decodeFrame, encodeFrame, getHeader } from './protobuf.js';

const DEFAULT_FEISHU_BASE = 'https://open.feishu.cn';
const DEFAULT_LARK_BASE = 'https://open.larksuite.com';
const MAX_CARD_CONTENT_BYTES = 26 * 1024; // Leave headroom under Feishu's 30 KB card JSON cap
const MAX_DOWNLOAD_BYTES = 30 * 1024 * 1024;
const IMAGE_EXTENSIONS = new Set(['.png', '.jpg', '.jpeg', '.webp', '.gif']);
const STREAM_TIMEOUT_CODES = new Set(['200850', '300309']);

const textEncoder = new TextEncoder();
const textDecoder = new TextDecoder();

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
  return String(settings?.domain ?? 'feishu').toLowerCase() === 'lark'
    ? DEFAULT_LARK_BASE
    : DEFAULT_FEISHU_BASE;
}

function parseConversationTarget(conversationKey) {
  const raw = String(conversationKey ?? '').trim();
  if (raw.startsWith('thread:')) {
    const parts = raw.split(':');
    return { chatId: parts[1] ?? raw, threadId: parts[2] };
  }
  if (raw.startsWith('dm:') || raw.startsWith('group:')) {
    return { chatId: raw.slice(raw.indexOf(':') + 1), threadId: undefined };
  }
  return { chatId: raw, threadId: undefined };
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

function makeUuid(prefix) {
  return `${prefix}_${Date.now().toString(36)}_${Math.random().toString(36).slice(2, 10)}`;
}

function fileExtension(name) {
  const s = String(name ?? '').toLowerCase();
  const dot = s.lastIndexOf('.');
  return dot >= 0 ? s.slice(dot) : '';
}

function buildInteractiveCardJson(markdownText, buttons) {
  const elements = [
    {
      tag: 'markdown',
      content: truncateUtf8(markdownText, MAX_CARD_CONTENT_BYTES),
      element_id: 'md_content',
    },
  ];
  if (Array.isArray(buttons) && buttons.length > 0) {
    const btnElements = buttons.slice(0, 6).map(btn => ({
      tag: 'button',
      text: { tag: 'plain_text', content: String(btn.label ?? 'OK') },
      type: btn.style === 'danger' ? 'danger' : 'primary',
      behaviors: [
        {
          type: 'callback',
          value: { callback_data: String(btn.data ?? '') },
        },
      ],
    }));
    elements.push({
      tag: 'column_set',
      flex_mode: 'none',
      columns: btnElements.map(el => ({
        tag: 'column',
        width: 'auto',
        elements: [el],
      })),
    });
  }
  return JSON.stringify({
    schema: '2.0',
    config: { wide_screen_mode: true, update_multi: true },
    body: { elements },
  });
}

function buildStreamingCardJson(initialText) {
  return JSON.stringify({
    schema: '2.0',
    config: {
      streaming_mode: true,
      update_multi: true,
      summary: { content: '[Generating...]' },
      streaming_config: {
        print_frequency_ms: { default: 50 },
        print_step: { default: 1 },
      },
    },
    body: {
      elements: [
        {
          tag: 'markdown',
          content: truncateUtf8(initialText || '…', MAX_CARD_CONTENT_BYTES),
          element_id: 'md_content',
        },
      ],
    },
  });
}

function extractTextFromMessageContent(msgType, rawContent) {
  if (!rawContent) return '';
  let parsed = null;
  try { parsed = JSON.parse(rawContent); } catch { return String(rawContent); }
  if (msgType === 'text') return String(parsed?.text ?? '');
  if (msgType === 'post') {
    const parts = [];
    const body = parsed?.zh_cn ?? parsed?.en_us ?? parsed;
    if (body?.title) parts.push(String(body.title));
    if (Array.isArray(body?.content)) {
      for (const line of body.content) {
        if (!Array.isArray(line)) continue;
        parts.push(line.map(n => n?.text ?? (n?.tag === 'at' ? `@${n.user_name ?? ''}` : '')).join(''));
      }
    }
    return parts.filter(Boolean).join('\n');
  }
  return '';
}

function createChatPacer(maxPerSec = 5) {
  const windows = new Map();
  return async function pace(chatId, signal) {
    const key = String(chatId || 'default');
    while (!signal?.aborted) {
      const now = Date.now();
      let list = windows.get(key);
      if (!list) { list = []; windows.set(key, list); }
      while (list.length > 0 && now - list[0] >= 1000) list.shift();
      if (list.length < maxPerSec) {
        list.push(now);
        return;
      }
      const waitMs = Math.max(20, 1000 - (now - list[0]) + 10);
      await sleep(waitMs, signal);
    }
  };
}

export function activate(ctx) {
  const connStates = new Map();

  async function fetchTenantToken(apiBase, appId, appSecret, signal) {
    const res = await net.fetch(`${apiBase}/open-apis/auth/v3/tenant_access_token/internal`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ app_id: appId, app_secret: appSecret }),
      timeoutMs: 15000,
      signal,
    });
    let body = null;
    try { body = await res.json(); } catch {}
    if (!res.ok || body?.code !== 0 || !body?.tenant_access_token) {
      return {
        ok: false,
        status: res.status,
        code: body?.code,
        error: body?.msg || `HTTP ${res.status}`,
      };
    }
    const expireSec = Math.max(120, Number(body.expire ?? 7200) || 7200);
    return {
      ok: true,
      token: String(body.tenant_access_token),
      expiresAt: Date.now() + (expireSec - 60) * 1000,
    };
  }

  async function ensureToken(state, signal) {
    if (state.token && Date.now() < state.tokenExpiresAt) {
      return state.token;
    }
    const fetched = await fetchTenantToken(state.apiBase, state.appId, state.appSecret, signal);
    if (!fetched.ok) {
      throw new Error(fetched.error || 'Failed to obtain tenant_access_token');
    }
    state.token = fetched.token;
    state.tokenExpiresAt = fetched.expiresAt;
    return state.token;
  }

  async function feishuApi(state, method, path, payload, signal, allowRefresh = true) {
    const token = await ensureToken(state, signal);
    const res = await net.fetch(`${state.apiBase}${path}`, {
      method,
      headers: {
        'Authorization': `Bearer ${token}`,
        'Content-Type': 'application/json; charset=utf-8',
      },
      body: payload !== undefined ? JSON.stringify(payload) : undefined,
      timeoutMs: 20000,
      signal,
    });
    let body = null;
    try { body = await res.json(); } catch {}
    const code = body?.code;
    if (allowRefresh && (res.status === 401 || code === 99991663 || String(code) === '99991663')) {
      state.token = '';
      state.tokenExpiresAt = 0;
      return feishuApi(state, method, path, payload, signal, false);
    }
    const resetHeader = res.headers?.['x-ogw-ratelimit-reset'];
    const retryAfterMs = res.status === 429
      ? Math.max(500, (Number(resetHeader) || 1) * 1000)
      : undefined;
    return {
      httpStatus: res.status,
      ok: res.ok && (code === undefined || code === 0),
      code: code !== undefined ? String(code) : String(res.status),
      msg: body?.msg || (res.ok ? '' : `HTTP ${res.status}`),
      data: body?.data ?? body,
      retryAfterMs,
    };
  }

  ctx.subscriptions.push(channels.register('feishu', {
    async verify(req) {
      const appId = String(req?.credentials?.appId ?? req?.appId ?? '').trim();
      const appSecret = String(req?.credentials?.appSecret ?? req?.appSecret ?? '').trim();
      if (!appId || !appSecret) return { ok: false, error: 'App ID and App Secret are required.' };
      const apiBase = resolveApiBase(req?.settings);
      const tok = await fetchTenantToken(apiBase, appId, appSecret);
      if (!tok.ok) return { ok: false, error: tok.error || 'Invalid Feishu App credentials.' };

      let displayName = appId;
      try {
        const info = await net.fetch(`${apiBase}/open-apis/bot/v3/info/`, {
          method: 'GET',
          headers: { Authorization: `Bearer ${tok.token}` },
          timeoutMs: 10000,
        });
        const infoJson = await info.json();
        if (info.ok && infoJson?.bot?.app_name) {
          displayName = String(infoJson.bot.app_name);
        }
      } catch {}

      return { ok: true, accountId: appId, displayName };
    },

    async start(conn) {
      const appId = String(conn.credentials?.appId ?? '').trim();
      const appSecret = String(conn.credentials?.appSecret ?? '').trim();
      if (!appId || !appSecret) {
        conn.status('needs_login', 'Missing Feishu App ID or App Secret.');
        return;
      }

      const apiBase = resolveApiBase(conn.settings);
      const state = {
        connId: conn.connId,
        apiBase,
        appId,
        appSecret,
        token: '',
        tokenExpiresAt: 0,
        botOpenId: '',
        botName: appId,
        streams: new Map(),
        pace: createChatPacer(5),
        ws: null,
        pingTimer: null,
      };
      connStates.set(conn.connId, state);

      const tok = await fetchTenantToken(apiBase, appId, appSecret, conn.signal);
      if (!tok.ok) {
        conn.status('needs_login', tok.error || 'Feishu authentication failed.');
        return;
      }
      state.token = tok.token;
      state.tokenExpiresAt = tok.expiresAt;

      // Learn bot open_id for accurate group @mention checks
      try {
        const infoRes = await net.fetch(`${apiBase}/open-apis/bot/v3/info/`, {
          method: 'GET',
          headers: { Authorization: `Bearer ${state.token}` },
          timeoutMs: 10000,
          signal: conn.signal,
        });
        const infoJson = await infoRes.json();
        if (infoRes.ok && infoJson?.bot) {
          state.botOpenId = String(infoJson.bot.open_id ?? '');
          state.botName = String(infoJson.bot.app_name ?? appId);
        }
      } catch {}

      // Fetch WebSocket endpoint
      const epRes = await net.fetch(`${apiBase}/callback/ws/endpoint`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', locale: 'zh' },
        body: JSON.stringify({ AppID: appId, AppSecret: appSecret }),
        timeoutMs: 15000,
        signal: conn.signal,
      });
      let epBody = null;
      try { epBody = await epRes.json(); } catch {}
      const wsUrl = epBody?.data?.URL ?? epBody?.URL;
      if (!epRes.ok || !wsUrl) {
        const msg = epBody?.msg || `Failed to fetch Feishu WebSocket endpoint (HTTP ${epRes.status})`;
        conn.status(epRes.status === 401 || epRes.status === 403 ? 'needs_login' : 'error', msg);
        return;
      }

      const pingIntervalSec = Math.max(15, Number(epBody?.data?.ClientConfig?.PingInterval ?? 120) || 120);
      const serviceMatch = /[?&]service_id=(\d+)/.exec(wsUrl);
      const serviceId = serviceMatch ? Number(serviceMatch[1]) : 0;

      const ws = await socket(wsUrl, { signal: conn.signal });
      state.ws = ws;
      conn.status('online', state.botName);

      // Periodic protobuf control ping
      let pingSeq = 1;
      state.pingTimer = setInterval(() => {
        if (ws.closed || conn.signal.aborted) return;
        try {
          const pingFrame = encodeFrame({
            seqId: pingSeq++,
            logId: 0,
            service: serviceId,
            method: 0,
            headers: [{ key: 'type', value: 'ping' }],
          });
          ws.send(pingFrame).catch(() => {});
        } catch {}
      }, pingIntervalSec * 1000);

      const handleEventPayload = async (eventJson) => {
        const eventType = eventJson?.header?.event_type ?? eventJson?.type ?? '';
        const ev = eventJson?.event ?? {};

        if (eventType === 'card.action.trigger') {
          const operatorId = String(ev?.operator?.open_id ?? ev?.operator?.user_id ?? '');
          const chatId = String(ev?.context?.open_chat_id ?? ev?.open_chat_id ?? operatorId);
          const actionVal = ev?.action?.value ?? {};
          const cbData = String(actionVal?.callback_data ?? actionVal?.data ?? '');
          if (!cbData) return;
          await conn.receive({
            kind: 'callback',
            conversationKey: `dm:${chatId}`,
            conversationType: 'dm',
            sender: { id: operatorId, name: operatorId },
            data: cbData,
          });
          return;
        }

        if (eventType !== 'im.message.receive_v1') return;
        const msg = ev.message;
        const sender = ev.sender;
        if (!msg || !msg.message_id || !msg.chat_id) return;
        if (sender?.sender_type === 'app') return;

        const senderId = String(sender?.sender_id?.open_id ?? sender?.sender_id?.user_id ?? 'unknown');
        const chatType = String(msg.chat_type ?? 'p2p').toLowerCase();
        const isDm = chatType === 'p2p';
        const threadId = msg.thread_id || msg.root_id;
        const convType = isDm ? 'dm' : (threadId ? 'thread' : 'group');
        const convKey = isDm
          ? `dm:${msg.chat_id}`
          : (threadId ? `thread:${msg.chat_id}:${threadId}` : `group:${msg.chat_id}`);

        const mentions = Array.isArray(msg.mentions) ? msg.mentions : [];
        const mentioned = isDm || mentions.some(m =>
          (state.botOpenId && m?.id?.open_id === state.botOpenId)
          || (!state.botOpenId && m?.key === '@_user_1'));

        let text = extractTextFromMessageContent(msg.message_type, msg.content);
        // Strip placeholder mention keys like @_user_1 cleanly
        for (const m of mentions) {
          if (m?.key) text = text.split(m.key).join('').trim();
        }

        const attachments = [];
        if (msg.message_type === 'image' || msg.message_type === 'file') {
          let parsed = null;
          try { parsed = JSON.parse(msg.content); } catch {}
          const key = msg.message_type === 'image' ? parsed?.image_key : parsed?.file_key;
          if (key) {
            try {
              const token = await ensureToken(state, conn.signal);
              const resType = msg.message_type === 'image' ? 'image' : 'file';
              const dlUrl = `${state.apiBase}/open-apis/im/v1/messages/${encodeURIComponent(msg.message_id)}/resources/${encodeURIComponent(key)}?type=${resType}`;
              const dl = await media.download(dlUrl, {
                connId: conn.connId,
                maxBytes: MAX_DOWNLOAD_BYTES,
                headers: { Authorization: `Bearer ${token}` },
                filename: parsed?.file_name || `${key}.${resType === 'image' ? 'png' : 'bin'}`,
                signal: conn.signal,
              });
              if (dl?.ref) {
                attachments.push({ ref: dl.ref, relativePath: dl.relativePath, kind: resType });
              }
            } catch (e) {
              conn.log('warn', `Failed to download Feishu resource: ${e?.message ?? e}`);
            }
          }
        }

        if (!text && attachments.length === 0) return;
        const tsMs = Number(msg.create_time);
        const timestamp = Number.isFinite(tsMs) && tsMs > 0
          ? new Date(tsMs).toISOString()
          : new Date().toISOString();

        await conn.receive({
          kind: 'message',
          messageId: String(msg.message_id),
          conversationKey: convKey,
          conversationType: convType,
          conversationTitle: isDm ? senderId : `Feishu ${msg.chat_id}`,
          sender: { id: senderId, name: senderId },
          text,
          mentioned,
          timestamp,
          attachments,
        });
      };

      // Multi-frame protobuf fragment cache (Feishu splits large payloads via headers: message_id, sum, seq).
      const fragments = new Map();
      const pruneFragments = () => {
        const now = Date.now();
        for (const [k, v] of fragments) {
          if (v.expiresAt <= now) fragments.delete(k);
        }
      };
      const reassemblePayload = (frame) => {
        const sum = Number(getHeader(frame, 'sum') ?? 1) || 1;
        const seq = Number(getHeader(frame, 'seq') ?? 0) || 0;
        const msgId = getHeader(frame, 'message_id') ?? String(frame.seqId);
        if (sum <= 1) return { complete: true, payload: frame.payload };
        if (seq < 0 || seq >= sum) throw new Error(`Invalid Feishu WS fragment seq=${seq}/${sum}`);
        pruneFragments();
        let entry = fragments.get(msgId);
        if (!entry || entry.sum !== sum) {
          entry = { sum, parts: new Array(sum), received: 0, expiresAt: Date.now() + 15000 };
          fragments.set(msgId, entry);
        }
        if (!entry.parts[seq]) entry.received++;
        entry.parts[seq] = frame.payload;
        if (entry.received < sum) return { complete: false, payload: null };
        fragments.delete(msgId);
        let totalLen = 0;
        for (const p of entry.parts) totalLen += p.length;
        const merged = new Uint8Array(totalLen);
        let offset = 0;
        for (const p of entry.parts) {
          merged.set(p, offset);
          offset += p.length;
        }
        return { complete: true, payload: merged };
      };

      const sendDataAck = async (frame, statusCode, startedAt) => {
        const elapsed = Math.max(0, Date.now() - startedAt);
        const ackHeaders = [...frame.headers, { key: 'biz_rt', value: String(elapsed) }];
        const ackPayload = textEncoder.encode(JSON.stringify({ code: statusCode }));
        const ackFrame = encodeFrame({
          seqId: frame.seqId,
          logId: frame.logId,
          service: frame.service,
          method: 1,
          headers: ackHeaders,
          payloadEncoding: frame.payloadEncoding,
          payloadType: frame.payloadType,
          payload: ackPayload,
          logIdNew: frame.logIdNew,
        });
        await ws.send(ackFrame);
      };

      // Consume WebSocket frames until closed or aborted
      try {
        while (!conn.signal.aborted && !ws.closed) {
          const item = await ws.receive();
          if (item.done || conn.signal.aborted) break;
          const wsFrame = item.value;
          if (!wsFrame || wsFrame.kind !== 'binary' || !(wsFrame.data instanceof Uint8Array)) continue;

          let frame;
          try {
            frame = decodeFrame(wsFrame.data);
          } catch (e) {
            conn.log('warn', `Failed to decode Feishu WS protobuf frame: ${e?.message ?? e}`);
            continue;
          }

          if (frame.method === 0) {
            const ctrlType = getHeader(frame, 'type');
            if (ctrlType === 'ping') {
              const pong = encodeFrame({
                seqId: frame.seqId,
                logId: frame.logId,
                service: frame.service,
                method: 0,
                headers: [{ key: 'type', value: 'pong' }],
              });
              await ws.send(pong);
            }
            continue;
          }

          if (frame.method === 1) {
            const startedAt = Date.now();
            try {
              const assembled = reassemblePayload(frame);
              if (!assembled.complete) {
                await sendDataAck(frame, 200, startedAt);
                continue;
              }
              const eventJson = JSON.parse(textDecoder.decode(assembled.payload));
              // Await dispatch within Feishu's 3s ACK budget (2.2s guard) so synchronous/immediate errors return 500 rather than false 200.
              let dispatchError = null;
              const dispatchPromise = handleEventPayload(eventJson).catch(err => {
                dispatchError = err;
                conn.log('warn', `Feishu event dispatch error: ${err?.message ?? err}`);
              });
              await Promise.race([dispatchPromise, sleep(2200, conn.signal)]);
              await sendDataAck(frame, dispatchError ? 500 : 200, startedAt);
            } catch (e) {
              conn.log('warn', `Feishu WS frame processing failed: ${e?.message ?? e}`);
              try { await sendDataAck(frame, 500, startedAt); } catch {}
            }
          }
        }
      } finally {
        if (state.pingTimer) { clearInterval(state.pingTimer); state.pingTimer = null; }
        try { await ws.close(1000, 'closing'); } catch {}
        if (!conn.signal.aborted) {
          conn.status('error', 'Feishu WebSocket connection closed.');
        }
      }
    },

    async stop(conn) {
      const state = connStates.get(conn.connId);
      if (state) {
        connStates.delete(conn.connId);
        if (state.pingTimer) clearInterval(state.pingTimer);
        if (state.ws) { try { await state.ws.close(1000, 'stopped'); } catch {} }
      }
    },

    async send(cmd, conn) {
      const state = connStates.get(cmd.connId ?? conn?.connId);
      if (!state) return { ok: false, error: 'Feishu channel is not connected.' };

      const target = parseConversationTarget(cmd.conversationKey);
      const op = String(cmd.op ?? 'send');

      if (op === 'react') {
        if (!cmd.messageId) return { ok: true };
        const res = await feishuApi(state, 'POST', `/open-apis/im/v1/messages/${encodeURIComponent(cmd.messageId)}/reactions`, {
          reaction_type: { emoji_type: 'EYES' },
        });
        return { ok: res.ok, status: res.httpStatus, retryAfterMs: res.retryAfterMs, errorCode: res.code, error: res.msg };
      }

      if (op === 'stream') {
        const phase = String(cmd.phase ?? 'update');
        if (phase === 'begin') {
          await state.pace(target.chatId);
          const initialText = String(cmd.text ?? '…');
          const created = await feishuApi(state, 'POST', '/open-apis/cardkit/v1/cards', {
            type: 'card_json',
            data: buildStreamingCardJson(initialText),
          });
          if (!created.ok || !created.data?.card_id) {
            return { ok: false, status: created.httpStatus, retryAfterMs: created.retryAfterMs, errorCode: created.code, error: created.msg };
          }
          const cardId = String(created.data.card_id);
          const cardRefContent = JSON.stringify({ type: 'card', data: { card_id: cardId } });

          const sent = cmd.replyTo
            ? await feishuApi(state, 'POST', `/open-apis/im/v1/messages/${encodeURIComponent(cmd.replyTo)}/reply`, {
                msg_type: 'interactive',
                content: cardRefContent,
                reply_in_thread: Boolean(target.threadId),
              })
            : await feishuApi(state, 'POST', '/open-apis/im/v1/messages?receive_id_type=chat_id', {
                receive_id: target.chatId,
                msg_type: 'interactive',
                content: cardRefContent,
              });

          if (!sent.ok) {
            return { ok: false, status: sent.httpStatus, retryAfterMs: sent.retryAfterMs, errorCode: sent.code, error: sent.msg };
          }
          const messageId = String(sent.data?.message_id ?? '');
          state.streams.set(cardId, { cardId, messageId, seq: 1, lastText: initialText });
          return { ok: true, streamId: cardId, messageId };
        }

        if (phase === 'update') {
          const cardId = String(cmd.streamId ?? '');
          const st = state.streams.get(cardId);
          if (!st) return { ok: false, errorCode: 'stream_expired', error: 'Unknown streamId' };

          const nextText = truncateUtf8(String(cmd.text ?? ''), MAX_CARD_CONTENT_BYTES);
          st.seq += 1;
          const isPrefix = nextText.startsWith(st.lastText);
          const upd = isPrefix
            ? await feishuApi(state, 'PUT', `/open-apis/cardkit/v1/cards/${encodeURIComponent(cardId)}/elements/md_content/content`, {
                content: nextText,
                sequence: st.seq,
                uuid: makeUuid('upd'),
              })
            : await feishuApi(state, 'PUT', `/open-apis/cardkit/v1/cards/${encodeURIComponent(cardId)}/elements/md_content`, {
                element: JSON.stringify({ tag: 'markdown', content: nextText, element_id: 'md_content' }),
                sequence: st.seq,
                uuid: makeUuid('rep'),
              });

          if (!upd.ok) {
            if (STREAM_TIMEOUT_CODES.has(upd.code)) {
              state.streams.delete(cardId);
            }
            return { ok: false, status: upd.httpStatus, retryAfterMs: upd.retryAfterMs, errorCode: upd.code, error: upd.msg };
          }
          st.lastText = nextText;
          return { ok: true, streamId: cardId, messageId: st.messageId };
        }

        if (phase === 'end') {
          const cardId = String(cmd.streamId ?? '');
          const st = state.streams.get(cardId);
          state.streams.delete(cardId);
          if (!st) return { ok: true };

          const finalText = truncateUtf8(String(cmd.text ?? st.lastText ?? ''), MAX_CARD_CONTENT_BYTES);
          if (finalText !== st.lastText) {
            st.seq += 1;
            const upd = await feishuApi(state, 'PUT', `/open-apis/cardkit/v1/cards/${encodeURIComponent(cardId)}/elements/md_content/content`, {
              content: finalText,
              sequence: st.seq,
              uuid: makeUuid('fin'),
            });
            if (!upd.ok && STREAM_TIMEOUT_CODES.has(upd.code)) {
              return { ok: false, status: upd.httpStatus, errorCode: upd.code, error: upd.msg };
            }
          }

          st.seq += 1;
          const summary = finalText.replace(/\s+/g, ' ').slice(0, 50);
          const closed = await feishuApi(state, 'PATCH', `/open-apis/cardkit/v1/cards/${encodeURIComponent(cardId)}/settings`, {
            settings: JSON.stringify({ config: { streaming_mode: false, summary: { content: summary } } }),
            sequence: st.seq,
            uuid: makeUuid('end'),
          });
          return {
            ok: closed.ok,
            streamId: cardId,
            messageId: st.messageId,
            status: closed.httpStatus,
            retryAfterMs: closed.retryAfterMs,
            errorCode: closed.code,
            error: closed.msg,
          };
        }
      }

      if (op === 'edit') {
        if (!cmd.messageId) return { ok: false, error: 'Missing messageId.' };
        await state.pace(target.chatId);
        const cardJson = buildInteractiveCardJson(String(cmd.text ?? ''), cmd.buttons);
        const res = await feishuApi(state, 'PATCH', `/open-apis/im/v1/messages/${encodeURIComponent(cmd.messageId)}`, {
          content: cardJson,
        });
        return { ok: res.ok, messageId: String(cmd.messageId), status: res.httpStatus, retryAfterMs: res.retryAfterMs, errorCode: res.code, error: res.msg };
      }

      if (op === 'sendFile') {
        const fileRef = cmd.fileRef;
        if (!fileRef) return { ok: false, error: 'Missing fileRef.' };
        await state.pace(target.chatId);
        const token = await ensureToken(state);
        const fileName = String(cmd.fileName ?? 'attachment');
        const isImage = IMAGE_EXTENSIONS.has(fileExtension(fileName));

        if (isImage) {
          const up = await media.upload(fileRef, {
            url: `${state.apiBase}/open-apis/im/v1/images`,
            headers: { Authorization: `Bearer ${token}` },
            fileField: 'image',
            fileName,
            form: { image_type: 'message' },
          });
          let parsed = null;
          try { parsed = JSON.parse(up.body); } catch {}
          const imageKey = parsed?.data?.image_key;
          if (up.status < 200 || up.status >= 300 || !imageKey) {
            return { ok: false, status: up.status, error: parsed?.msg || `Image upload failed (${up.status})` };
          }
          const sent = await feishuApi(state, 'POST', '/open-apis/im/v1/messages?receive_id_type=chat_id', {
            receive_id: target.chatId,
            msg_type: 'image',
            content: JSON.stringify({ image_key: imageKey }),
          });
          return { ok: sent.ok, messageId: sent.data?.message_id ? String(sent.data.message_id) : undefined, status: sent.httpStatus, errorCode: sent.code, error: sent.msg };
        }

        const up = await media.upload(fileRef, {
          url: `${state.apiBase}/open-apis/im/v1/files`,
          headers: { Authorization: `Bearer ${token}` },
          fileField: 'file',
          fileName,
          form: { file_type: 'stream', file_name: fileName },
        });
        let parsed = null;
        try { parsed = JSON.parse(up.body); } catch {}
        const fileKey = parsed?.data?.file_key;
        if (up.status < 200 || up.status >= 300 || !fileKey) {
          return { ok: false, status: up.status, error: parsed?.msg || `File upload failed (${up.status})` };
        }
        const sent = await feishuApi(state, 'POST', '/open-apis/im/v1/messages?receive_id_type=chat_id', {
          receive_id: target.chatId,
          msg_type: 'file',
          content: JSON.stringify({ file_key: fileKey }),
        });
        return { ok: sent.ok, messageId: sent.data?.message_id ? String(sent.data.message_id) : undefined, status: sent.httpStatus, errorCode: sent.code, error: sent.msg };
      }

      // Default op: 'send'
      await state.pace(target.chatId);
      const cardJson = buildInteractiveCardJson(String(cmd.text ?? ''), cmd.buttons);
      const sent = cmd.replyTo
        ? await feishuApi(state, 'POST', `/open-apis/im/v1/messages/${encodeURIComponent(cmd.replyTo)}/reply`, {
            msg_type: 'interactive',
            content: cardJson,
            reply_in_thread: Boolean(target.threadId),
          })
        : await feishuApi(state, 'POST', '/open-apis/im/v1/messages?receive_id_type=chat_id', {
            receive_id: target.chatId,
            msg_type: 'interactive',
            content: cardJson,
          });
      return {
        ok: sent.ok,
        messageId: sent.data?.message_id ? String(sent.data.message_id) : undefined,
        status: sent.httpStatus,
        retryAfterMs: sent.retryAfterMs,
        errorCode: sent.code,
        error: sent.msg,
      };
    },
  }));
}
