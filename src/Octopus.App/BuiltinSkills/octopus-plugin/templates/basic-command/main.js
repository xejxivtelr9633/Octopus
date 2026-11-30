import { commands, notifications } from 'octopus';

export function activate(ctx) {
  ctx.log.info('acme.hello activated');
  ctx.subscriptions.push(
    commands.register('acme.hello.run', async () => {
      await notifications.show({
        title: 'Hello from Octopus Plugin',
        body: 'Your Jaunt ES module plugin is running!',
      });
    })
  );
}

export function deactivate() {}
