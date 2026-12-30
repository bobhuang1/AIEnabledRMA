# Owner request: owner handover checks

This page is the ready-to-send email draft for the owner. Run `scripts/handover-status.sh` for the
live state of each check, and `scripts/handover-status.sh --email` to print this draft from that
state. Each check links to the full request, exact value forms and closing proof in
[`operations.md`](operations.md#owner-handover):

1. [Trial hostname, mailbox, DNS and TLS](operations.md#1-trial-hostname-mailbox-dns-and-tls)
2. [Stripe test-mode run and webhook](operations.md#2-stripe-test-mode-run-and-webhook)
3. [Hosted-provider eval run](operations.md#3-hosted-provider-eval-run)
4. [Signed corpus review](operations.md#4-signed-corpus-review)
5. [Dataverse CRM import](operations.md#5-dataverse-crm-import)
6. [Registry push and second-host key rotation](operations.md#6-registry-push-and-second-host-key-rotation)

No secret belongs in an email or issue: the owner puts secrets in `prod.env` on the Linux host, the
alert webhook in `/etc/aienabledrma/alert.env`, or the value in the secret store, and sends the rest
as plain values.

## Email draft

Copy the text from the Subject line through the reply request and send it. It holds no live state;
the handover status script lists which checks are still open.

Subject: AIEnabledRMA owner handover: checks need your input

---

Hello,

We are ready for the owner handover of AIEnabledRMA. Some checks may still need a value or an
account that only you can supply. The checks still open are listed by scripts/handover-status.sh
on the Linux host.

Do not send secrets by email. Put secrets in prod.env on the Linux host, the alert webhook in
/etc/aienabledrma/alert.env, or the secret store. Send only plain values by email. The repository
holds no real hostname, mailbox, reviewer name or credential for any of them.

The full request, exact value forms and closing proof for each check are in docs/operations.md,
section "Owner handover".

In short, we need this from you:

1. Trial hostname, mailbox, DNS and TLS: two real public host names for the Web and MCP front
   doors, a real mailbox for certificate notices, a real https alert webhook (in
   /etc/aienabledrma/alert.env), and DNS records for both host names. Check 1 comes first: check 2
   uses the host name and TLS from it.
2. Stripe test-mode run and webhook: a Stripe test-mode account with its test keys, and the
   webhook endpoint registered with the URL built from the host in check 1.
3. Hosted-provider eval run: an OpenAI-compatible chat endpoint whose URL ends in /v1, the exact
   model name, and its API key.
4. Signed corpus review: the full name of the real person who reads and signs the knowledge base
   articles.
5. Dataverse CRM import: the organisation URL, an Entra app registration with read access, and a
   yes or no on the field list in the runbook.
6. Registry push and second-host key rotation: a registry host with push credentials, repository
   names, and a second Linux host for the key rotation rehearsal.

Please reply to every open check. In your reply, say where each secret is stored and which values
are plain replies.

## Reply checklist

- [ ] The owner answers every check that scripts/handover-status.sh lists as open.
- [ ] The owner confirms where each secret is stored and which values are plain replies.
