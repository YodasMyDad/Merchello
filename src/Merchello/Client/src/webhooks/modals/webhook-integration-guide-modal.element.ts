import { html, css } from "@umbraco-cms/backoffice/external/lit";
import { customElement } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { renderSafeMarkdownFragment } from "@shared/utils/sanitize-markdown.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import type {
  WebhookIntegrationGuideModalData,
  WebhookIntegrationGuideModalValue,
} from "@webhooks/modals/webhook-integration-guide-modal.token.js";
import { localizeTerm } from "@localization/utils/localize.js";

const CODE_SNIPPETS = {
  csharp: `### C# (ASP.NET Core)

\`\`\`csharp
using System.Security.Cryptography;
using System.Text;

public static bool VerifyWebhook(byte[] rawBody, string? signature, string secret)
{
    if (string.IsNullOrEmpty(signature))
        return false;

    var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), rawBody);
    var expected = Convert.ToBase64String(hash);

    var sigBytes = Encoding.UTF8.GetBytes(signature);
    var expectedBytes = Encoding.UTF8.GetBytes(expected);

    return sigBytes.Length == expectedBytes.Length &&
           CryptographicOperations.FixedTimeEquals(sigBytes, expectedBytes);
}

[HttpPost("webhook")]
public async Task<IActionResult> HandleWebhook()
{
    using var ms = new MemoryStream();
    await Request.Body.CopyToAsync(ms);
    var rawBody = ms.ToArray();
    var signature = Request.Headers["X-Merchello-Hmac-SHA256"].FirstOrDefault();

    if (!VerifyWebhook(rawBody, signature, _webhookSecret))
        return Unauthorized();

    // Process the webhook...
    return Ok();
}
\`\`\``,
  node: `### Node.js (Express)

\`\`\`javascript
const crypto = require('crypto');

function verifyWebhook(rawBodyBuffer, signature, secret) {
  if (!signature || typeof signature !== 'string') {
    return false;
  }

  const expected = crypto
    .createHmac('sha256', secret)
    .update(rawBodyBuffer)
    .digest('base64');

  const sigBuf = Buffer.from(signature, 'utf8');
  const expBuf = Buffer.from(expected, 'utf8');

  if (sigBuf.length !== expBuf.length) {
    return false;
  }

  return crypto.timingSafeEqual(sigBuf, expBuf);
}

app.post('/webhook', express.raw({ type: 'application/json' }), (req, res) => {
  const signature = req.headers['x-merchello-hmac-sha256'];

  if (!verifyWebhook(req.body, signature, process.env.WEBHOOK_SECRET)) {
    return res.status(401).send('Invalid signature');
  }

  const payload = JSON.parse(req.body.toString('utf8'));
  // Process the webhook...
  res.status(200).send('OK');
});
\`\`\``,
  python: `### Python (Flask)

\`\`\`python
import base64
import hashlib
import hmac

def verify_webhook(raw_body: bytes, signature: str | None, secret: str) -> bool:
    if not signature:
        return False

    expected = base64.b64encode(
        hmac.new(
            secret.encode('utf-8'),
            raw_body,
            hashlib.sha256
        ).digest()
    ).decode('utf-8')

    return hmac.compare_digest(signature, expected)

@app.route('/webhook', methods=['POST'])
def handle_webhook():
    signature = request.headers.get('X-Merchello-Hmac-SHA256')
    raw_body = request.get_data()

    if not verify_webhook(raw_body, signature, WEBHOOK_SECRET):
        return 'Invalid signature', 401

    payload = request.get_json()
    # Process the webhook...
    return 'OK', 200
\`\`\``,
  payload: `\`\`\`json
{
  "id": "0194f2b0-0000-7000-8000-000000000001",
  "topic": "order.created",
  "timestamp": "2026-01-15T12:00:00Z",
  "api_version": "2024-01",
  "data": {
    "id": "...",
    "invoiceId": "...",
    "invoiceNumber": "INV-10042",
    "status": "Pending",
    "currencyCode": "GBP",
    "total": 124.50,
    "customer": { "email": "buyer@example.com" },
    "lineItems": []
  }
}
\`\`\``,
};

@customElement("merchello-webhook-integration-guide-modal")
export class MerchelloWebhookIntegrationGuideModalElement extends UmbModalBaseElement<
  WebhookIntegrationGuideModalData,
  WebhookIntegrationGuideModalValue
> {
  private _buildGuideMarkdown(): string {
    return [
      `## ${localizeTerm(this, "merchelloWebhooks_guideHeadersHeading", "Headers")}`,
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guideHeadersIntro",
        "Every webhook request includes these headers:",
      ),
      "",
      `| ${localizeTerm(this, "merchelloWebhooks_guideHeaderCol", "Header")} | ${localizeTerm(this, "merchelloCommon_description", "Description")} |`,
      "|--------|-------------|",
      `| \`X-Merchello-Hmac-SHA256\` | ${localizeTerm(this, "merchelloWebhooks_guideHeaderHmac256Desc", "Base64 HMAC-SHA256 signature (when using HMAC-SHA256 auth)")} |`,
      `| \`X-Merchello-Hmac-SHA512\` | ${localizeTerm(this, "merchelloWebhooks_guideHeaderHmac512Desc", "Base64 HMAC-SHA512 signature (when using HMAC-SHA512 auth)")} |`,
      `| \`X-Merchello-Topic\` | ${localizeTerm(this, "merchelloWebhooks_guideHeaderTopicDesc", "Event type (e.g., `order.created`, `shipment.status_changed`, or `test.ping`)")} |`,
      `| \`X-Merchello-Delivery-Id\` | ${localizeTerm(this, "merchelloWebhooks_guideHeaderDeliveryIdDesc", "Unique delivery GUID — use this key to make your handler idempotent")} |`,
      `| \`X-Merchello-Timestamp\` | ${localizeTerm(this, "merchelloWebhooks_guideHeaderTimestampDesc", "Unix timestamp (seconds, UTC) when the delivery attempt was sent")} |`,
      `| \`Content-Type\` | ${localizeTerm(this, "merchelloWebhooks_guideHeaderContentTypeDesc", "`application/json` (default)")} |`,
      "| `User-Agent` | `Merchello-Webhooks/1.0` |",
      "",
      localizeTerm(this, "merchelloWebhooks_guideOtherAuthIntro", "Other authentication modes send:"),
      localizeTerm(
        this,
        "merchelloWebhooks_guideOtherAuthBearer",
        "- **Bearer Token:** `Authorization: Bearer <token>`",
      ),
      localizeTerm(
        this,
        "merchelloWebhooks_guideOtherAuthApiKey",
        "- **API Key:** `<AuthHeaderName>: <key>` (defaults to `X-Api-Key`)",
      ),
      localizeTerm(
        this,
        "merchelloWebhooks_guideOtherAuthBasic",
        "- **Basic Auth:** `Authorization: Basic <base64(username:password)>`",
      ),
      "",
      "---",
      "",
      `## ${localizeTerm(this, "merchelloWebhooks_guideVerifyHeading", "Verifying HMAC Signatures")}`,
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guideVerifyIntro",
        "To verify a webhook is genuinely from Merchello and hasn't been tampered with:",
      ),
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guideVerifyStep1",
        "1. Read the **exact raw request body bytes** (before JSON parsing or formatting)",
      ),
      localizeTerm(
        this,
        "merchelloWebhooks_guideVerifyStep2",
        "2. Read the signature from `X-Merchello-Hmac-SHA256` (or `X-Merchello-Hmac-SHA512` if configured for SHA-512)",
      ),
      localizeTerm(
        this,
        "merchelloWebhooks_guideVerifyStep3",
        "3. Compute the Base64-encoded HMAC over the raw UTF-8 body using your subscription secret",
      ),
      localizeTerm(
        this,
        "merchelloWebhooks_guideVerifyStep4",
        "4. Compare signatures using **constant-time comparison** (and reject missing or different-length headers)",
      ),
      "",
      CODE_SNIPPETS.csharp,
      "",
      CODE_SNIPPETS.node,
      "",
      CODE_SNIPPETS.python,
      "",
      "---",
      "",
      `## ${localizeTerm(this, "merchelloWebhooks_guidePayloadHeading", "Payload Structure")}`,
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guidePayloadIntro",
        "Every event is wrapped in a standard JSON envelope:",
      ),
      "",
      CODE_SNIPPETS.payload,
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guidePayloadTestNote",
        'Test deliveries sent from the backoffice use `topic: "test.ping"` with `X-Merchello-Topic: test.ping`.',
      ),
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guideRichPayloadNote",
        "Event `data` objects contain rich topic-specific snapshots (order/invoice totals, line items, shipment tracking, customer details, or product changes) so most receivers can process events without making follow-up API round-trips. Preview exact topic schemas inside the webhook subscription editor.",
      ),
      "",
      "---",
      "",
      `## ${localizeTerm(this, "merchelloWebhooks_guideCircuitBreakerHeading", "Circuit Breaker & Auto-Disable")}`,
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guideCircuitBreakerDesc",
        "To protect outbound queues when a receiving endpoint is down, Merchello tracks consecutive delivery failures per subscription. When failures reach the circuit-breaker threshold, the subscription is automatically paused and marked **Auto-Disabled**. Inspect failed deliveries to fix your endpoint, then toggle the subscription back to **Active** to reset the counter and resume deliveries.",
      ),
      "",
      "---",
      "",
      `## ${localizeTerm(this, "merchelloWebhooks_guideBestPracticesHeading", "Best Practices")}`,
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guidePractice1",
        "1. **Always verify signatures** — Reject unsigned or invalid requests with `401 Unauthorized` before parsing or acting on the payload.",
      ),
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guidePractice2",
        "2. **Respond quickly with 2xx** — Return a `2xx` status within 5 seconds (queue heavy work asynchronously). Merchello treats any non-2xx response as a failure.",
      ),
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guidePractice3",
        "3. **Use final URLs (no redirects)** — For SSRF security, Merchello does not follow `301`/`302`/`307`/`308` redirects. Configure the exact final HTTPS endpoint URL.",
      ),
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guidePractice4",
        "4. **Handle retries idempotently** — Failed deliveries are retried automatically with backoff (default: 1m, 5m, 15m, 1h) and honour `Retry-After` on `429`/`503`. Deduplicate using `X-Merchello-Delivery-Id`.",
      ),
      "",
      localizeTerm(
        this,
        "merchelloWebhooks_guidePractice5",
        "5. **Check timestamps** — Optionally reject deliveries whose `X-Merchello-Timestamp` is older than 5 minutes to limit replay windows.",
      ),
    ].join("\n");
  }

  private _handleClose(): void {
    this.modalContext?.submit();
  }

  override render() {
    const closeLabel = localizeTerm(this, "merchelloCommon_close", "Close");
    return html`
      <umb-body-layout
        headline=${localizeTerm(
          this,
          "merchelloWebhooks_integrationGuideHeadline",
          "Webhook Integration Guide",
        )}>
        <div id="main">
          <uui-box>
            <div class="markdown-content">
              ${renderSafeMarkdownFragment(this._buildGuideMarkdown(), { openLinksInNewTab: true })}
            </div>
          </uui-box>
        </div>

        <uui-button slot="actions" label=${closeLabel} look="secondary" @click=${this._handleClose}>
          ${closeLabel}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .markdown-content {
      line-height: 1.6;
      color: var(--uui-color-text);
    }

    .markdown-content h1,
    .markdown-content h2,
    .markdown-content h3 {
      margin-top: var(--uui-size-space-5);
      margin-bottom: var(--uui-size-space-3);
      font-weight: 600;
      color: var(--uui-color-text);
    }

    .markdown-content h1:first-child,
    .markdown-content h2:first-child,
    .markdown-content h3:first-child {
      margin-top: 0;
    }

    .markdown-content h2 {
      font-size: 1.25rem;
      border-bottom: 1px solid var(--uui-color-border);
      padding-bottom: var(--uui-size-space-2);
    }

    .markdown-content h3 {
      font-size: 1.1rem;
    }

    .markdown-content p {
      margin: var(--uui-size-space-3) 0;
    }

    .markdown-content ul,
    .markdown-content ol {
      margin: var(--uui-size-space-3) 0;
      padding-inline-start: var(--uui-size-space-6);
    }

    .markdown-content li {
      margin: var(--uui-size-space-2) 0;
    }

    .markdown-content code {
      background: var(--uui-color-surface-alt);
      padding: 2px 6px;
      border-radius: 4px;
      font-family: var(--uui-font-monospace, monospace);
      font-size: 0.875em;
    }

    .markdown-content pre {
      background: var(--uui-color-surface-alt);
      padding: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      overflow-x: auto;
      margin: var(--uui-size-space-4) 0;
    }

    .markdown-content pre code {
      background: none;
      padding: 0;
      font-size: 0.85em;
      line-height: 1.5;
    }

    .markdown-content table {
      width: 100%;
      border-collapse: collapse;
      margin: var(--uui-size-space-4) 0;
    }

    .markdown-content th,
    .markdown-content td {
      border: 1px solid var(--uui-color-border);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      text-align: start;
    }

    .markdown-content th {
      background: var(--uui-color-surface-alt);
      font-weight: 600;
    }

    .markdown-content hr {
      border: none;
      border-top: 1px solid var(--uui-color-border);
      margin: var(--uui-size-space-5) 0;
    }

    .markdown-content strong {
      font-weight: 600;
    }

    #main {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }
  `,
  ];
}

export default MerchelloWebhookIntegrationGuideModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-webhook-integration-guide-modal": MerchelloWebhookIntegrationGuideModalElement;
  }
}


