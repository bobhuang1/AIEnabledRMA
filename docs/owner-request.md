# Owner request: owner handover checks

Send this note to the owner. Each numbered item links to the full request, exact values and
closing proof in [`operations.md`](operations.md#owner-handover). For the current state of each
check, run `scripts/handover-status.sh`; `--next` prints the first open check and its command. No secret belongs in an email or
issue: the owner puts secrets in `prod.env` on the Linux host or in the secret store, and sends the
rest as plain values.

The repository holds no real hostname, mailbox, reviewer name or credential for any of them.

1. [Trial hostname, mailbox, DNS and TLS](operations.md#1-trial-hostname-mailbox-dns-and-tls)
2. [Stripe test-mode run and webhook](operations.md#2-stripe-test-mode-run-and-webhook)
3. [Hosted-provider eval run](operations.md#3-hosted-provider-eval-run)
4. [Signed corpus review](operations.md#4-signed-corpus-review)
5. [Dataverse CRM import](operations.md#5-dataverse-crm-import)
6. [Registry push and second-host key rotation](operations.md#6-registry-push-and-second-host-key-rotation)

## Reply checklist

- [ ] The owner answers every check that `scripts/handover-status.sh` lists as open.
- [ ] The owner confirms where each secret is stored and which values are plain replies.
