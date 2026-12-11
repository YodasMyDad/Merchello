import { describe, expect, it, vi, beforeEach } from "vitest";

const withUrlMock = vi.fn();
const startMock = vi.fn(async () => {});
const invokeMock = vi.fn(async () => {});
const stopMock = vi.fn(async () => {});

vi.mock("@umbraco-cms/backoffice/class-api", () => ({
  UmbContextBase: class {
    consumeContext = vi.fn();
    provideContext = vi.fn();
    destroy(): void {}
  },
}));

vi.mock("@umbraco-cms/backoffice/current-user", () => ({
  UMB_CURRENT_USER_CONTEXT: Symbol("UMB_CURRENT_USER_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/observable-api", () => ({
  UmbArrayState: class<T> {
    #val: T[];
    constructor(init: T[]) { this.#val = init; }
    asObservable() { return { subscribe: vi.fn() }; }
    getValue() { return this.#val; }
    setValue(v: T[]) { this.#val = v; }
  },
  UmbStringState: class {
    #val: string | undefined;
    constructor(init: string | undefined) { this.#val = init; }
    asObservable() { return { subscribe: vi.fn() }; }
    getValue() { return this.#val; }
    setValue(v: string | undefined) { this.#val = v; }
  },
}));

vi.mock("@umbraco-cms/backoffice/external/signalr", () => ({
  HubConnectionState: {
    Disconnected: "Disconnected",
    Connected: "Connected",
  },
  LogLevel: { None: 6 },
  HubConnectionBuilder: class {
    withUrl(url: string, options: Record<string, unknown>) {
      withUrlMock(url, options);
      return this;
    }
    configureLogging() { return this; }
    withAutomaticReconnect() { return this; }
    build() {
      return {
        state: "Disconnected",
        on: vi.fn(),
        onreconnected: vi.fn(),
        onclose: vi.fn(),
        start: startMock,
        invoke: invokeMock,
        stop: stopMock,
      };
    }
  },
}));

import { MerchelloPresenceContext } from "@shared/presence/presence.context.js";

describe("MerchelloPresenceContext SignalR cookie auth", () => {
  beforeEach(() => {
    withUrlMock.mockClear();
    startMock.mockClear();
    invokeMock.mockClear();
    stopMock.mockClear();
  });

  it("connects with cookie credentials only and does not pass accessTokenFactory", async () => {
    const context = new MerchelloPresenceContext({} as never);
    await context.joinEntity("invoice:11111111-1111-1111-1111-111111111111");

    expect(withUrlMock).toHaveBeenCalledTimes(1);
    const [url, options] = withUrlMock.mock.calls[0] as [string, Record<string, unknown>];
    expect(url).toBe("/umbraco/merchello/presenceHub");
    expect(options).toEqual({ withCredentials: true });
    expect("accessTokenFactory" in options).toBe(false);

    context.destroy();
  });
});
