import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { MerchelloPresenceContext } from "./presence.context.js";
import type { PresenceUser } from "./presence.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

const MAX_VISIBLE_AVATARS = 3;

// Stable WCAG AA (>= 4.5:1 against #fff) color palette for initials fallback, derived from userKey hash
const AVATAR_COLORS = [
  "#4f46e5", "#6d28d9", "#7c3aed", "#a21caf",
  "#be185d", "#be123c", "#b91c1c", "#c2410c",
  "#a16207", "#4d7c0f", "#15803d", "#0f766e",
  "#0e7490", "#0369a1", "#1d4ed8", "#1e40af",
];

function getInitials(name: string): string {
  const parts = name.trim().split(/\s+/);
  if (parts.length >= 2) {
    return (parts[0][0] + parts[parts.length - 1][0]).toUpperCase();
  }
  return (name[0] ?? "?").toUpperCase();
}

function getColorForUser(userKey: string): string {
  let hash = 0;
  for (let i = 0; i < userKey.length; i++) {
    hash = ((hash << 5) - hash + userKey.charCodeAt(i)) | 0;
  }
  return AVATAR_COLORS[Math.abs(hash) % AVATAR_COLORS.length];
}

@customElement("merchello-editing-presence")
export class MerchelloEditingPresenceElement extends UmbElementMixin(LitElement) {
  @property({ attribute: "entity-key" })
  entityKey = "";

  @state()
  private _users: PresenceUser[] = [];

  @state()
  private _currentUserKey?: string;

  @state()
  private _failedAvatarKeys: Set<string> = new Set();

  #presenceContext?: MerchelloPresenceContext;
  #ownsContext = false;
  #joinedEntityKey?: string;

  override connectedCallback(): void {
    super.connectedCallback();

    // Create the presence context unconditionally so async entityKey arrival works
    this.#presenceContext = new MerchelloPresenceContext(this);
    this.#ownsContext = true;

    this.observe(this.#presenceContext.currentUserKey$, (userKey) => {
      this._currentUserKey = userKey;
    }, "_currentUserKey");

    this.observe(this.#presenceContext.presenceUsers, (users) => {
      this._users = [...users];
    }, "_presenceUsers");

    this.#syncEntityKey();
  }

  override disconnectedCallback(): void {
    if (this.#ownsContext) {
      this.#presenceContext?.destroy();
    }
    this.#presenceContext = undefined;
    this.#ownsContext = false;
    this.#joinedEntityKey = undefined;
    super.disconnectedCallback();
  }

  override updated(changedProperties: Map<string, unknown>): void {
    super.updated(changedProperties);
    if (changedProperties.has("entityKey")) {
      this.#syncEntityKey();
    }
  }

  #syncEntityKey(): void {
    if (!this.#presenceContext) return;

    if (!this.entityKey) {
      if (this.#joinedEntityKey) {
        this.#joinedEntityKey = undefined;
        void this.#presenceContext.leaveEntity();
      }
      return;
    }

    if (this.entityKey === this.#joinedEntityKey) return;

    this.#joinedEntityKey = this.entityKey;
    void this.#presenceContext.joinEntity(this.entityKey);
  }

  #handleAvatarError(userKey: string): void {
    if (this._failedAvatarKeys.has(userKey)) return;
    const next = new Set(this._failedAvatarKeys);
    next.add(userKey);
    this._failedAvatarKeys = next;
  }

  override render() {
    if (this._users.length === 0) return nothing;

    const currentUserKey = this._currentUserKey ?? this.#presenceContext?.currentUserKey;
    const me = this._users.find((u) => u.userKey === currentUserKey);
    const others = this._users.filter((u) => u.userKey !== currentUserKey);

    const visibleOthersCount = me ? MAX_VISIBLE_AVATARS - 1 : MAX_VISIBLE_AVATARS;
    const visibleOthers = others.slice(0, visibleOthersCount);
    const hiddenUsers = others.slice(visibleOthersCount);
    // In flex-direction: row-reverse, DOM order [overflow, ...visibleOthers, me] renders visually as [You, other1, other2, +N]
    const visible = me ? [...visibleOthers, me] : visibleOthers;
    const overflow = hiddenUsers.length;
    const overflowTitle = hiddenUsers.map((u) => u.displayName).filter(Boolean).join(", ");

    return html`
      <div
        class="presence-container"
        aria-label=${localizeTerm(this, "merchelloShared_usersCurrentlyEditing", "Users currently editing")}
      >
        ${overflow > 0
          ? html`<div
              class="avatar overflow"
              title=${overflowTitle || localizeTerm(this, "merchelloShared_moreCount", "%0% more", overflow)}
            >+${overflow}</div>`
          : nothing}
        ${visible.map((user) => this.#renderAvatar(user, currentUserKey))}
      </div>
    `;
  }

  #renderAvatar(user: PresenceUser, currentUserKey?: string) {
    const isCurrentUser = Boolean(currentUserKey && user.userKey === currentUserKey);
    const avatarUrl = this._failedAvatarKeys.has(user.userKey) ? undefined : user.avatarUrls?.[0];
    const title = isCurrentUser ? localizeTerm(this, "merchelloShared_you", "You") : user.displayName;
    const youClass = isCurrentUser ? " you" : "";

    if (avatarUrl) {
      return html`
        <div class="avatar${youClass}" title=${title}>
          <img
            src=${avatarUrl}
            alt=${title}
            loading="lazy"
            @error=${() => this.#handleAvatarError(user.userKey)}
          />
        </div>
      `;
    }

    const initials = getInitials(user.displayName);
    const bgColor = getColorForUser(user.userKey);

    return html`
      <div class="avatar initials${youClass}" title=${title} style="background-color: ${bgColor}">
        ${initials}
      </div>
    `;
  }

  static override styles = css`
    :host {
      display: inline-flex;
      align-items: center;
    }

    .presence-container {
      display: flex;
      align-items: center;
      flex-direction: row-reverse;
      padding-inline-start: 8px;
    }

    .avatar {
      width: 28px;
      height: 28px;
      border-radius: 50%;
      border: 2px solid var(--uui-color-surface, #fff);
      overflow: hidden;
      display: flex;
      align-items: center;
      justify-content: center;
      margin-inline-start: -8px;
      cursor: default;
      flex-shrink: 0;
      position: relative;
      box-shadow: 0 1px 3px rgba(0, 0, 0, 0.12);
      transition: transform 0.15s ease;
    }

    .avatar:hover {
      transform: scale(1.15);
      z-index: 10;
    }

    .avatar img {
      width: 100%;
      height: 100%;
      object-fit: cover;
    }

    .avatar.initials {
      color: #fff;
      font-size: 11px;
      font-weight: 600;
      letter-spacing: 0.02em;
      user-select: none;
    }

    .avatar.you {
      border-color: #22c55e;
      box-shadow: 0 0 0 1px #22c55e, 0 1px 3px rgba(0, 0, 0, 0.12);
    }

    .avatar.overflow {
      background-color: var(--uui-color-default, #555);
      color: #fff;
      font-size: 10px;
      font-weight: 600;
      user-select: none;
    }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-editing-presence": MerchelloEditingPresenceElement;
  }
}
