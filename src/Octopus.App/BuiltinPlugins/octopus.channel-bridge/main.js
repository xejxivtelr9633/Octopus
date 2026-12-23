import { channels } from 'octopus';

export function activate(ctx) {
  ctx.subscriptions.push(
    channels.register('bridge', {
      async verify(input) {
        const name = String(input?.bridgeName ?? input?.credentials?.bridgeName ?? 'Local Bridge').trim();
        return {
          ok: true,
          accountId: name || 'bridge',
          displayName: name || 'Local Bridge',
        };
      },

      async start(conn) {
        // Outbound traffic and inbound events are handled directly by the host ChannelBridgeServer
        // over ws://127.0.0.1:<port>/channels/bridge once the external process connects.
        conn.status('connecting', 'Waiting for local bridge client to connect on ws://127.0.0.1...');
      },

      async stop() {},

      async send() {
        return { ok: false, error: 'External local bridge process is not connected.' };
      },
    }),
  );
}
