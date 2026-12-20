# Owner request: six open checks

Send this list to the owner. Each check needs only the values or account named below. No secret
belongs in an email or issue: the owner puts secrets in `prod.env` on the Linux host or in the
secret store, and sends the rest as plain values. The full steps and proofs are in
[`operations.md`](operations.md#owner-handover).

The repository holds no real hostname, mailbox, reviewer name or credential for any of them.

## 1. Trial hostname, mailbox, DNS and TLS

- Web hostname (`RMA_WEB_HOST`), for example `returns.<company-domain>`.
- MCP hostname (`RMA_MCP_HOST`), for example `mcp.<company-domain>`. It must be different from the
  Web hostname.
- Mailbox for certificate notices (`ACME_EMAIL`), for example `ops@<company-domain>`.
- Alert receiver URL (`RMA_ALERT_WEBHOOK_URL`), an `https://` webhook or chat webhook.
- DNS: an A or AAAA record for each hostname, pointing at the Linux host's public IP.
- Network: inbound TCP 80 and 443 open to the public internet. Caddy gets and renews the TLS
  certificate automatically; no certificate file is needed.

## 2. Stripe test-mode run

- Stripe account in test mode.
- Test secret key `sk_test_...` (`STRIPE_SECRET_KEY`).
- Test publishable key `pk_test_...` (`STRIPE_PUBLISHABLE_KEY`), needed for the card form.
- Webhook signing secret `whsec_...` (`STRIPE_WEBHOOK_SECRET`) for this endpoint:
  `https://<RMA_WEB_HOST>/payments/stripe/webhook`.
- Register the endpoint in Stripe Dashboard for the five handled events:
  `payment_intent.payment_failed`, `payment_intent.canceled`, `charge.refunded`,
  `charge.dispute.created`, `charge.dispute.closed`.

## 3. Hosted-provider eval run

- HTTPS OpenAI-compatible base URL ending in `/v1`, for example `https://<provider-host>/v1`.
- Exact model id, for example `<model-name>`.
- Provider API key, read without echo as `RMA_EVAL_AI_API_KEY`.

## 4. Signed corpus review

- Full name of the named reviewer, a real person. The current articles say `docs-team`, which is
  not a real reviewer. `scripts/corpus-sign.sh` signs the articles through the pack's Docker
  Compose `migrate` service; the host needs no .NET SDK.

## 5. Dataverse CRM import

- Dataverse organisation URL (`DATAVERSE_BASE_URL`), for example
  `https://<org>.crm.dynamics.com`.
- Microsoft Entra ID app registration with client credentials: tenant ID
  (`DATAVERSE_TENANT_ID`), client ID (`DATAVERSE_CLIENT_ID`) and client secret
  (`DATAVERSE_CLIENT_SECRET`).
- A Dataverse application user with read access to incidents, resolutions, annotations and
  products.
- Confirmation of the field list: incident `incidentid`, `title`, `description`, `statecode`,
  `statuscode`, `modifiedon`, `_productid_value`; resolution `description`, `actualend`;
  annotation `subject`, `notetext`.

## 6. Registry push and second-host key rotation

- Registry host name (`REGISTRY_HOST`), registry user (`REGISTRY_USER`) and push token or password
  (`REGISTRY_TOKEN`).
- Repository namespace for four images: `rma-web`, `rma-mcp`, `rma-rag`, `rma-dbadmin`.
- A second Linux host for the rotation rehearsal: SSH host/user/key, Docker with the compose
  plugin, its own checkout or pulled images, its own `prod.env`, its own Web/MCP hostnames, ACME
  mailbox, alert receiver, DNS records, and open TCP 80 and 443.

## Reply checklist

- [ ] Trial hostnames, mailbox, alert receiver, DNS and ports are ready.
- [ ] Stripe test keys and webhook endpoint are ready on the host.
- [ ] Eval base URL, model and key are ready.
- [ ] Reviewer full name is supplied.
- [ ] Dataverse URL, app registration and field list are confirmed.
- [ ] Registry and second host are ready for the push and rotation rehearsal.
