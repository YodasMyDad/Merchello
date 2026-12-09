import { UmbContextBase } from "@umbraco-cms/backoffice/class-api";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";
import { UMB_AUTH_CONTEXT } from "@umbraco-cms/backoffice/auth";
import { UMB_CURRENT_USER_CONTEXT } from "@umbraco-cms/backoffice/current-user";
import { UmbArrayState, UmbStringState } from "@umbraco-cms/backoffice/observable-api";
import {
  HubConnectionBuilder,
  HubConnectionState,
  LogLevel,
  type HubConnection,
} from "@umbraco-cms/backoffice/external/signalr";
import { MERCHELLO_PRESENCE_CONTEXT } from "./presence.context-token.js";
import type { PresenceUser } from "./presence.types.js";
import {
  ALL_STORES_TOKEN,
  getActiveStoreId,
  MERCHELLO_STORE_CHANGED_EVENT,
} from "@stores/services/active-store.store.js";

const HEARTBEAT_INTERVAL_MS = 15_000;
const HUB_PATH = "/umbraco/merchello/presenceHub";

function buildHubUrl(): string {
  const storeId = getActiveStoreId();
  if (storeId && storeId.toLowerCase() !== ALL_STORES_TOKEN) {
    return `${HUB_PATH}?storeId=${encodeURIComponent(storeId)}`;
  }
  return HUB_PATH;
}

export class MerchelloPresenceContext extends UmbContextBase {
  #connection?: HubConnection;
  #heartbeatTimer?: ReturnType<typeof setInterval>;
  #currentUserKey?: string;
  #currentEntityKey?: string;
  #connectingPromise?: Promise<void>;
  #destroyed = false;

  #presenceUsers = new UmbArrayState<PresenceUser>([], (u) => u.userKey);
  readonly presenceUsers = this.#presenceUsers.asObservable();

  #currentUserKeyState = new UmbStringState(undefined);
  readonly currentUserKey$ = this.#currentUserKeyState.asObservable();

  get currentUserKey(): string | undefined {
    return this.#currentUserKey;
  }

  #handleStoreChanged = (): void => {
    if (this.#destroyed || !this.#connection) return;
    void this.#reconnectForActiveStore();
  };

  constructor(host: UmbControllerHost) {
    super(host, MERCHELLO_PRESENCE_CONTEXT);

    if (typeof window !== "undefined") {
      window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    }

    this.consumeContext(UMB_CURRENT_USER_CONTEXT, (context) => {
      this.observe(context?.currentUser, (user) => {
        if (user) {
          this.#currentUserKey = user.unique;
          this.#currentUserKeyState.setValue(user.unique);
        }
      }, "_currentUser");
    });
  }

  async joinEntity(entityKey: string): Promise<void> {
    if (this.#destroyed || this.#currentEntityKey === entityKey) return;

    // Leave previous entity if any
    if (this.#currentEntityKey) {
      await this.#leaveCurrentEntity();
      if (this.#destroyed) return;
    }

    this.#currentEntityKey = entityKey;
    await this.#ensureConnected();

    // Guard: if destroyed or another joinEntity() call overtook this one during the
    // async connect, bail out — the newer call owns the entity key now.
    if (this.#destroyed || this.#currentEntityKey !== entityKey) return;

    if (this.#connection?.state === HubConnectionState.Connected) {
      try {
        await this.#connection.invoke("JoinEntity", entityKey);
      } catch {
        // Reconnect flow will re-join if connection dropped mid-invoke
      }
    }
  }

  async leaveEntity(): Promise<void> {
    await this.#leaveCurrentEntity();
    if (!this.#destroyed) {
      this.#presenceUsers.setValue([]);
    }

    // Disconnect when not tracking anything
    await this.#disconnect();
  }

  override destroy(): void {
    this.#destroyed = true;
    if (typeof window !== "undefined") {
      window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    }
    this.#stopHeartbeat();
    this.#leaveCurrentEntity()
      .finally(() => this.#disconnect())
      .catch(() => {});
    super.destroy();
  }

  async #reconnectForActiveStore(): Promise<void> {
    const entityToRejoin = this.#currentEntityKey;
    await this.#leaveCurrentEntity();
    await this.#disconnect();
    if (this.#destroyed) return;
    if (entityToRejoin) {
      await this.joinEntity(entityToRejoin);
    }
  }

  async #leaveCurrentEntity(): Promise<void> {
    if (!this.#currentEntityKey) return;

    const entityKey = this.#currentEntityKey;
    this.#currentEntityKey = undefined;

    if (this.#connection?.state === HubConnectionState.Connected) {
      try {
        await this.#connection.invoke("LeaveEntity", entityKey);
      } catch {
        // Connection may have dropped — server cleanup handles it
      }
    }
  }

  async #ensureConnected(): Promise<void> {
    if (this.#destroyed) return;
    if (this.#connection?.state === HubConnectionState.Connected) return;
    if (this.#connectingPromise) return this.#connectingPromise;

    this.#connectingPromise = this.#doConnect();
    try {
      await this.#connectingPromise;
    } finally {
      this.#connectingPromise = undefined;
    }
  }

  async #doConnect(): Promise<void> {
    if (this.#destroyed) return;

    let connection: HubConnection | undefined;
    try {
      // Get auth token from Umbraco's auth context
      const authContext = await this.getContext(UMB_AUTH_CONTEXT);
      if (this.#destroyed) return;

      const config = authContext?.getOpenApiConfiguration();
      const tokenFn = config?.token;

      connection = new HubConnectionBuilder()
        .withUrl(buildHubUrl(), {
          withCredentials: true,
          accessTokenFactory: async () => {
            const token = tokenFn ? await tokenFn() : undefined;
            return token ?? "";
          },
        })
        .configureLogging(LogLevel.None)
        .withAutomaticReconnect()
        .build();

      const activeConnection = connection;
      activeConnection.on("PresenceUpdated", (entityKey: string, users: PresenceUser[]) => {
        if (this.#destroyed || entityKey !== this.#currentEntityKey) return;
        this.#presenceUsers.setValue(users);
      });

      activeConnection.onreconnected(async () => {
        if (this.#destroyed || this.#connection !== activeConnection) return;
        // Re-join entity after reconnect
        if (this.#currentEntityKey) {
          try {
            await activeConnection.invoke("JoinEntity", this.#currentEntityKey);
          } catch {
            // Ignore invoke errors if connection dropped again
          }
        }
      });

      activeConnection.onclose(() => {
        if (this.#connection === activeConnection) {
          this.#stopHeartbeat();
        }
        if (!this.#destroyed) {
          this.#presenceUsers.setValue([]);
        }
      });

      this.#connection = activeConnection;

      await activeConnection.start();
      if (this.#destroyed || this.#connection !== activeConnection) {
        await activeConnection.stop().catch(() => {});
        if (this.#connection === activeConnection) {
          this.#connection = undefined;
        }
        return;
      }

      this.#startHeartbeat();
    } catch (err) {
      const isIntentionalStop =
        this.#destroyed || (connection !== undefined && this.#connection !== connection);
      if (!connection || this.#connection === connection) {
        this.#connection = undefined;
        this.#currentEntityKey = undefined;
      }
      if (!isIntentionalStop) {
        console.error("[MerchelloPresence] Failed to connect:", err);
      }
    }
  }

  async #disconnect(): Promise<void> {
    this.#stopHeartbeat();
    const connection = this.#connection;
    this.#connection = undefined;
    if (connection) {
      try {
        await connection.stop();
      } catch {
        // Ignore stop errors
      }
    }
  }

  #startHeartbeat(): void {
    this.#stopHeartbeat();
    if (this.#destroyed) return;

    this.#heartbeatTimer = setInterval(async () => {
      if (this.#destroyed) {
        this.#stopHeartbeat();
        return;
      }
      if (this.#connection?.state === HubConnectionState.Connected) {
        try {
          await this.#connection.invoke("Heartbeat");
        } catch {
          // Will be handled by reconnect logic
        }
      }
    }, HEARTBEAT_INTERVAL_MS);
  }

  #stopHeartbeat(): void {
    if (this.#heartbeatTimer) {
      clearInterval(this.#heartbeatTimer);
      this.#heartbeatTimer = undefined;
    }
  }
}
