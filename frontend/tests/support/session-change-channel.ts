import { vi } from "vitest";

type MessageListener = (event: MessageEvent<unknown>) => void;

const channels = new Set<SessionChangeBroadcastChannel>();
const postedMessages: Array<{ name: string; data: unknown }> = [];

class SessionChangeBroadcastChannel {
  readonly messages: unknown[] = [];
  readonly listeners = new Set<MessageListener>();
  closed = false;

  constructor(readonly name: string) {
    channels.add(this);
  }

  addEventListener(type: string, listener: MessageListener): void {
    if (type === "message") this.listeners.add(listener);
  }

  removeEventListener(type: string, listener: MessageListener): void {
    if (type === "message") this.listeners.delete(listener);
  }

  postMessage(message: unknown): void {
    this.messages.push(message);
    postedMessages.push({ name: this.name, data: message });
    for (const channel of channels) {
      if (channel === this || channel.closed || channel.name !== this.name) continue;
      for (const listener of channel.listeners)
        listener({ data: message } as MessageEvent<unknown>);
    }
  }

  close(): void {
    this.closed = true;
    channels.delete(this);
  }
}

export function installSessionChangeChannel() {
  channels.clear();
  postedMessages.length = 0;
  vi.stubGlobal("BroadcastChannel", SessionChangeBroadcastChannel);

  return {
    posted: (name: string) => postedMessages.filter((message) => message.name === name),
  };
}
