import { channels, media, net } from 'octopus';

const DEFAULT_API_BASE = 'https://api.telegram.org';
const DEFAULT_POLL_TIMEOUT_SEC = 30;
const MAX_DOWNLOAD_BYTES = 20 * 1024 * 1024; // Bot API getFile limit: 20 MB
const MAX_CAPTION_LEN = 1024;
const IMAGE_EXTENSIONS = new Set(['.png', '.jpg', '.jpeg', '.webp', '.gif']);
// Strict BotFather token validation: numeric bot id + colon + URL-safe secret segment.
const TELEGRAM_TOKEN_RE = /^\d+:[A-Za-z0-9_-]{6,128}$/;

function validateToken(raw) {
  const token = String(raw ?? '').trim();
  if (!TELEGRAM_TOKEN_RE.test(token)) {
    throw new Error('Invalid Telegram Bot token format (expected "<bot_id>:<secret>").');
  }
  return token;
}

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

function parseChatTarget(conversationKey) {
  const raw = String(conversationKey ?? '').trim();
  let chatPart = raw;
  let threadId;
  if (raw.startsWith('thread:')) {
    const parts = raw.split(':');
    chatPart = parts[1] ?? raw;
    const tNum = Number(parts[2]);
    if (Number.isSafeInteger(tNum) && tNum > 0) threadId = tNum;
  } else {
    const hash = raw.indexOf('#');
    if (hash > 0) {
      chatPart = raw.slice(0, hash);
      const tNum = Number(raw.slice(hash + 1));
      if (Number.isSafeInteger(tNum) && tNum > 0) threadId = tNum;
    } else {
      const colon = raw.lastIndexOf(':');
      if (colon >= 0) chatPart = raw.slice(colon + 1);
    }
  }
  const num = Number(chatPart);
  return { chatId: Number.isSafeInteger(num) ? num : chatPart, messageThreadId: threadId };
}

function buildConversationKey(chat, messageThreadId) {
  const chatId = String(chat?.id ?? '');
  if (typeof messageThreadId === 'number' && Number.isSafeInteger(messageThreadId) && messageThreadId > 0) {
    return `thread:${chatId}:${messageThreadId}`;
  }
  return chatId;
}

async function tgCall(apiBase, token, method, payload, options = {}) {
  const validToken = validateToken(token);
  const url = `${apiBase}/bot${validToken}/${method}`;
  const res = await net.fetch(url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload ?? {}),
    timeoutMs: options.timeoutMs ?? 20000,
    signal: options.signal,
  });
  let body = null;
  try { body = await res.json(); } catch {}
  const retryAfterSec = body?.parameters?.retry_after;
  const retryAfterMs = typeof retryAfterSec === 'number' && retryAfterSec > 0
    ? Math.ceil(retryAfterSec * 1000)
    : undefined;
  return {
    httpStatus: res.status,
    ok: res.ok && body?.ok === true,
    result: body?.result ?? null,
    errorCode: body?.error_code ?? res.status,
    description: body?.description ?? (res.ok ? '' : `HTTP ${res.status}`),
    retryAfterMs,
  };
}

function buildInlineKeyboard(buttons, maxPerRow = 3) {
  if (!Array.isArray(buttons) || buttons.length === 0) return undefined;
  const rows = [];
  let row = [];
  for (const btn of buttons) {
    if (!btn || !btn.label || !btn.data) continue;
    row.push({
      text: String(btn.label),
      callback_data: String(btn.data).slice(0, 64),
    });
    if (row.length >= maxPerRow) {
      rows.push(row);
      row = [];
    }
  }
  if (row.length > 0) rows.push(row);
  return rows.length > 0 ? { inline_keyboard: rows } : undefined;
}

function formatSender(from) {
  if (!from) return { id: 'unknown', name: 'Unknown' };
  const nameParts = [from.first_name, from.last_name].filter(Boolean);
  return {
    id: String(from.id),
    name: nameParts.length > 0 ? nameParts.join(' ') : (from.username || String(from.id)),
    handle: from.username ? `@${from.username}` : undefined,
  };
}

function isBotMentioned(msg, botInfo) {
  if (!msg || !botInfo) return false;
  if (msg.reply_to_message?.from?.id && msg.reply_to_message.from.id === botInfo.id) {
    return true;
  }
  const username = (botInfo.username ?? '').toLowerCase();
  if (!username) return false;
  const text = String(msg.text ?? msg.caption ?? '');
  const lower = text.toLowerCase();
  if (lower.includes(`@${username}`)) return true;
  const entities = msg.entities ?? msg.caption_entities ?? [];
  for (const ent of entities) {
    if ((ent.type === 'mention' || ent.type === 'bot_command') && typeof ent.offset === 'number' && typeof ent.length === 'number') {
      const slice = text.slice(ent.offset, ent.offset + ent.length).toLowerCase();
      if (slice === `@${username}` || slice.endsWith(`@${username}`)) return true;
    }
  }
  return false;
}

async function downloadInboundAttachments(conn, apiBase, token, msg) {
  const specs = [];
  if (Array.isArray(msg.photo) && msg.photo.length > 0) {
    const largest = msg.photo[msg.photo.length - 1];
    specs.push({ fileId: largest.file_id, kind: 'image', filename: `photo_${msg.message_id}.jpg`, mimeType: 'image/jpeg', size: largest.file_size });
  }
  if (msg.document?.file_id) {
    specs.push({ fileId: msg.document.file_id, kind: 'file', filename: msg.document.file_name || `file_${msg.message_id}`, mimeType: msg.document.mime_type, size: msg.document.file_size });
  }
  if (msg.voice?.file_id) {
    specs.push({ fileId: msg.voice.file_id, kind: 'audio', filename: `voice_${msg.message_id}.ogg`, mimeType: msg.voice.mime_type || 'audio/ogg', size: msg.voice.file_size });
  }
  if (msg.audio?.file_id) {
    specs.push({ fileId: msg.audio.file_id, kind: 'audio', filename: msg.audio.file_name || `audio_${msg.message_id}.mp3`, mimeType: msg.audio.mime_type || 'audio/mpeg', size: msg.audio.file_size });
  }
  if (msg.video?.file_id) {
    specs.push({ fileId: msg.video.file_id, kind: 'video', filename: msg.video.file_name || `video_${msg.message_id}.mp4`, mimeType: msg.video.mime_type || 'video/mp4', size: msg.video.file_size });
  }

  const out = [];
  for (const spec of specs) {
    if (typeof spec.size === 'number' && spec.size > MAX_DOWNLOAD_BYTES) {
      conn.log('warn', `Skipped Telegram attachment > 20MB (${spec.filename})`);
      continue;
    }
    try {
      const fileRes = await tgCall(apiBase, token, 'getFile', { file_id: spec.fileId }, { signal: conn.signal });
      const filePath = fileRes.ok ? fileRes.result?.file_path : null;
      if (!filePath) continue;
      const validToken = validateToken(token);
      const fileUrl = `${apiBase}/file/bot${validToken}/${filePath}`;
      const dl = await media.download(fileUrl, {
        connId: conn.connId,
        maxBytes: MAX_DOWNLOAD_BYTES,
        filename: spec.filename,
        mimeType: spec.mimeType,
        signal: conn.signal,
      });
      if (dl?.ref) {
        out.push({
          ref: dl.ref,
          relativePath: dl.relativePath,
          kind: spec.kind,
        });
      }
    } catch (e) {
      conn.log('warn', `Failed to download Telegram attachment: ${e?.message ?? e}`);
    }
  }
  return out;
}

function fileExtension(name) {
  const s = String(name ?? '').toLowerCase();
  const dot = s.lastIndexOf('.');
  return dot >= 0 ? s.slice(dot) : '';
}

function mapSendResult(res) {
  if (res.ok) {
    return {
      ok: true,
      messageId: res.result?.message_id !== undefined ? String(res.result.message_id) : undefined,
    };
  }
  return {
    ok: false,
    status: res.httpStatus,
    retryAfterMs: res.retryAfterMs,
    errorCode: String(res.errorCode ?? res.httpStatus),
    error: res.description || 'Telegram API error',
  };
}

export function activate(ctx) {
  const botMetaByConn = new Map();

  ctx.subscriptions.push(channels.register('telegram', {
    async verify(req) {
      const rawToken = String(req?.credentials?.token ?? req?.token ?? '').trim();
      if (!rawToken) return { ok: false, error: 'Bot token is required.' };
      let token;
      try { token = validateToken(rawToken); }
      catch (e) { return { ok: false, error: e.message }; }
      const apiBase = resolveApiBase(req?.settings);
      const res = await tgCall(apiBase, token, 'getMe', {});
      if (!res.ok || !res.result) {
        return { ok: false, error: res.description || 'Invalid Telegram Bot token.' };
      }
      const u = res.result;
      return {
        ok: true,
        accountId: u.username ? `@${u.username}` : String(u.id),
        displayName: u.first_name || (u.username ? `@${u.username}` : 'Telegram Bot'),
      };
    },

    async start(conn) {
      const rawToken = String(conn.credentials?.token ?? '').trim();
      if (!rawToken) {
        conn.status('needs_login', 'Missing Telegram Bot token.');
        return;
      }
      let token;
      try { token = validateToken(rawToken); }
      catch (e) {
        conn.status('needs_login', e.message);
        return;
      }
      const apiBase = resolveApiBase(conn.settings);
      const pollTimeoutSec = Math.max(1, Math.min(40, Number(conn.settings?.pollTimeoutSec ?? DEFAULT_POLL_TIMEOUT_SEC) || DEFAULT_POLL_TIMEOUT_SEC));

      const me = await tgCall(apiBase, token, 'getMe', {}, { signal: conn.signal });
      if (!me.ok || !me.result) {
        if (me.httpStatus === 401 || me.errorCode === 401) {
          conn.status('needs_login', 'Telegram Bot token was rejected (HTTP 401).');
        } else {
          conn.status('error', me.description || 'Telegram getMe failed.');
        }
        return;
      }

      const botInfo = me.result;
      botMetaByConn.set(conn.connId, { apiBase, token, botInfo });

      // Clear any stale webhook before getUpdates polling so Telegram doesn't return 409.
      try {
        const wh = await tgCall(apiBase, token, 'getWebhookInfo', {}, { signal: conn.signal });
        if (wh.ok && wh.result?.url) {
          await tgCall(apiBase, token, 'deleteWebhook', { drop_pending_updates: false }, { signal: conn.signal });
        }
      } catch {}

      // Best-effort command menu registration
      try {
        await tgCall(apiBase, token, 'setMyCommands', {
          commands: [
            { command: 'new', description: 'Start a fresh conversation' },
            { command: 'stop', description: 'Stop the current reply' },
            { command: 'status', description: 'Show channel and Bot status' },
            { command: 'help', description: 'Show available commands' },
            { command: 'pair', description: 'Pair with this Bot using a code' },
          ],
        }, { signal: conn.signal });
      } catch {}

      conn.status('online', botInfo.username ? `@${botInfo.username}` : String(botInfo.id));

      let offset = Number(await conn.state.get('offset') ?? 0) || 0;
      let consecutiveErrors = 0;

      while (!conn.signal.aborted) {
        try {
          const poll = await tgCall(apiBase, token, 'getUpdates', {
            offset: offset > 0 ? offset : undefined,
            timeout: pollTimeoutSec,
            allowed_updates: ['message', 'callback_query', 'stopped_message_generation'],
          }, {
            timeoutMs: (pollTimeoutSec + 15) * 1000,
            signal: conn.signal,
          });

          if (conn.signal.aborted) break;

          if (!poll.ok) {
            if (poll.httpStatus === 409 || poll.errorCode === 409) {
              conn.status('conflict', 'Another Telegram Bot instance or webhook is polling this token (HTTP 409).');
              return;
            }
            if (poll.httpStatus === 401 || poll.errorCode === 401) {
              conn.status('needs_login', 'Telegram Bot token is no longer valid (HTTP 401).');
              return;
            }
            if (poll.httpStatus === 429 || poll.errorCode === 429) {
              await sleep(poll.retryAfterMs ?? 1000, conn.signal);
              continue;
            }
            consecutiveErrors++;
            if (consecutiveErrors >= 3) {
              conn.status('error', poll.description || `Telegram getUpdates failed (${poll.httpStatus})`);
            }
            await sleep(Math.min(15000, 1000 * consecutiveErrors), conn.signal);
            continue;
          }

          if (consecutiveErrors > 0) {
            consecutiveErrors = 0;
            conn.status('online', botInfo.username ? `@${botInfo.username}` : String(botInfo.id));
          }

          const updates = Array.isArray(poll.result) ? poll.result : [];
          for (const upd of updates) {
            if (conn.signal.aborted) break;
            if (typeof upd.update_id === 'number' && upd.update_id >= offset) {
              offset = upd.update_id + 1;
              await conn.state.set('offset', offset);
            }

            if (upd.stopped_message_generation) {
              const stopped = upd.stopped_message_generation;
              const chat = stopped.chat ?? {};
              await conn.receive({
                kind: 'stop',
                conversationKey: buildConversationKey(chat, stopped.message_thread_id),
                conversationType: chat.type === 'private' ? 'dm' : (stopped.message_thread_id ? 'thread' : 'group'),
              });
              continue;
            }

            if (upd.callback_query) {
              const cb = upd.callback_query;
              const chat = cb.message?.chat ?? {};
              const threadId = cb.message?.message_thread_id;
              const convType = chat.type === 'private' ? 'dm' : (threadId ? 'thread' : 'group');
              const convKey = chat.id !== undefined ? buildConversationKey(chat, threadId) : String(cb.from?.id ?? '');
              const res = await conn.receive({
                kind: 'callback',
                conversationKey: convKey,
                conversationType: convType,
                sender: formatSender(cb.from),
                data: String(cb.data ?? ''),
              });
              try {
                await tgCall(apiBase, token, 'answerCallbackQuery', {
                  callback_query_id: cb.id,
                  text: typeof res?.toast === 'string' ? res.toast.slice(0, 180) : undefined,
                }, { signal: conn.signal });
              } catch {}
              continue;
            }

            const msg = upd.message;
            if (!msg || !msg.chat) continue;
            if (msg.from?.is_bot) continue;

            const isPrivate = msg.chat.type === 'private';
            const threadId = !isPrivate ? msg.message_thread_id : undefined;
            const convType = isPrivate ? 'dm' : (threadId ? 'thread' : 'group');
            const sender = formatSender(msg.from);
            const convTitle = isPrivate
              ? sender.name
              : (msg.chat.title || `Group ${msg.chat.id}`);
            const text = String(msg.text ?? msg.caption ?? '');
            const attachments = await downloadInboundAttachments(conn, apiBase, token, msg);
            if (!text && attachments.length === 0) continue;

            const timestamp = typeof msg.date === 'number'
              ? new Date(msg.date * 1000).toISOString()
              : new Date().toISOString();

            await conn.receive({
              kind: 'message',
              messageId: String(msg.message_id),
              conversationKey: buildConversationKey(msg.chat, threadId),
              conversationType: convType,
              conversationTitle: convTitle,
              sender,
              text,
              mentioned: isPrivate ? true : isBotMentioned(msg, botInfo),
              timestamp,
              attachments,
            });
          }
        } catch (e) {
          if (conn.signal.aborted) break;
          consecutiveErrors++;
          conn.log('warn', `Telegram polling error: ${e?.message ?? e}`);
          await sleep(Math.min(15000, 1000 * consecutiveErrors), conn.signal);
        }
      }
    },

    async stop(conn) {
      botMetaByConn.delete(conn.connId);
    },

    async send(cmd, conn) {
      const meta = botMetaByConn.get(cmd.connId ?? conn?.connId);
      const rawToken = meta?.token ?? String(conn?.credentials?.token ?? '').trim();
      const apiBase = meta?.apiBase ?? resolveApiBase(conn?.settings);
      if (!rawToken) return { ok: false, error: 'Channel is not authenticated.' };
      let token;
      try { token = validateToken(rawToken); }
      catch (e) { return { ok: false, error: e.message }; }

      const { chatId, messageThreadId } = parseChatTarget(cmd.conversationKey);
      const op = String(cmd.op ?? 'send');

      if (op === 'typing') {
        const payload = { chat_id: chatId, action: 'typing' };
        if (messageThreadId) payload.message_thread_id = messageThreadId;
        const res = await tgCall(apiBase, token, 'sendChatAction', payload);
        return mapSendResult(res);
      }

      if (op === 'react') {
        const msgId = Number(cmd.messageId);
        if (!Number.isSafeInteger(msgId)) return { ok: true };
        const res = await tgCall(apiBase, token, 'setMessageReaction', {
          chat_id: chatId,
          message_id: msgId,
          reaction: [{ type: 'emoji', emoji: String(cmd.emoji || '👀') }],
        });
        return mapSendResult(res);
      }

      if (op === 'draft') {
        const draftId = Number(cmd.draftId) || 1;
        const payload = {
          chat_id: chatId,
          draft_id: draftId,
          text: String(cmd.text ?? '').slice(0, 4096),
          parse_mode: 'HTML',
          can_stop: cmd.canStop !== false,
          keep_on_stop: true,
        };
        if (messageThreadId) payload.message_thread_id = messageThreadId;
        let res = await tgCall(apiBase, token, 'sendMessageDraft', payload);
        if (!res.ok && res.httpStatus === 400 && /parse entities/i.test(res.description)) {
          delete payload.parse_mode;
          res = await tgCall(apiBase, token, 'sendMessageDraft', payload);
        }
        return mapSendResult(res);
      }

      if (op === 'edit') {
        const msgId = Number(cmd.messageId);
        if (!Number.isSafeInteger(msgId)) return { ok: false, error: 'Missing numeric messageId.' };
        const payload = {
          chat_id: chatId,
          message_id: msgId,
          text: String(cmd.text ?? '').slice(0, 4096),
          parse_mode: 'HTML',
        };
        if (cmd.clearButtons === true || (Array.isArray(cmd.buttons) && cmd.buttons.length === 0)) {
          payload.reply_markup = { inline_keyboard: [] };
        } else {
          const markup = buildInlineKeyboard(cmd.buttons);
          if (markup) payload.reply_markup = markup;
        }
        let res = await tgCall(apiBase, token, 'editMessageText', payload);
        if (!res.ok && /message is not modified/i.test(res.description)) {
          return { ok: true, messageId: String(msgId) };
        }
        if (!res.ok && res.httpStatus === 400 && /parse entities/i.test(res.description)) {
          delete payload.parse_mode;
          res = await tgCall(apiBase, token, 'editMessageText', payload);
        }
        return mapSendResult(res);
      }

      if (op === 'delete') {
        const msgId = Number(cmd.messageId);
        if (!Number.isSafeInteger(msgId)) return { ok: true };
        const res = await tgCall(apiBase, token, 'deleteMessage', { chat_id: chatId, message_id: msgId });
        return mapSendResult(res);
      }

      if (op === 'sendFile') {
        const fileRef = cmd.fileRef;
        if (!fileRef) return { ok: false, error: 'Missing fileRef.' };
        const fileName = String(cmd.fileName ?? 'attachment');
        const caption = String(cmd.caption ?? '').slice(0, MAX_CAPTION_LEN);
        const isImage = IMAGE_EXTENSIONS.has(fileExtension(fileName));

        const uploadAs = async (method, fieldName) => {
          const form = { chat_id: String(chatId) };
          if (messageThreadId) form.message_thread_id = String(messageThreadId);
          if (caption) form.caption = caption;
          const up = await media.upload(fileRef, {
            url: `${apiBase}/bot${token}/${method}`,
            fileField: fieldName,
            fileName,
            form,
          });
          let parsed = null;
          try { parsed = JSON.parse(up.body); } catch {}
          const retryAfterSec = parsed?.parameters?.retry_after;
          return {
            httpStatus: up.status,
            ok: up.status >= 200 && up.status < 300 && parsed?.ok === true,
            result: parsed?.result ?? null,
            errorCode: parsed?.error_code ?? up.status,
            description: parsed?.description ?? '',
            retryAfterMs: typeof retryAfterSec === 'number' ? Math.ceil(retryAfterSec * 1000) : undefined,
          };
        };

        let res = isImage
          ? await uploadAs('sendPhoto', 'photo')
          : await uploadAs('sendDocument', 'document');
        // Telegram sendPhoto enforces <= 10 MB & dimension limits; fall back to sendDocument on 400.
        if (!res.ok && isImage && res.httpStatus === 400) {
          res = await uploadAs('sendDocument', 'document');
        }
        return mapSendResult(res);
      }

      // Default op: 'send'
      const payload = {
        chat_id: chatId,
        text: String(cmd.text ?? '').slice(0, 4096),
        parse_mode: 'HTML',
      };
      if (messageThreadId) payload.message_thread_id = messageThreadId;
      if (cmd.replyTo && Number.isSafeInteger(Number(cmd.replyTo))) {
        payload.reply_parameters = { message_id: Number(cmd.replyTo), allow_sending_without_reply: true };
      }
      const markup = buildInlineKeyboard(cmd.buttons);
      if (markup) payload.reply_markup = markup;

      let res = await tgCall(apiBase, token, 'sendMessage', payload);
      if (!res.ok && res.httpStatus === 400 && /parse entities/i.test(res.description)) {
        delete payload.parse_mode;
        res = await tgCall(apiBase, token, 'sendMessage', payload);
      }
      return mapSendResult(res);
    },
  }));
}
