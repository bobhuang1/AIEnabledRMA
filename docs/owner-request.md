# Owner request: owner handover checks

This page is the ready-to-send email draft for the owner. Copy the text from the `Subject:` line to
the end and send it. `scripts/handover-status.sh` is the live source for each check's state: it
lists all six checks as open, with no value set, and all nine local drills with a recorded pass.
Each numbered item links to the full request, exact value forms and closing proof in
[`operations.md`](operations.md#owner-handover). No secret belongs in an email or issue: the owner
puts secrets in `prod.env` on the Linux host or in the secret store, and sends the rest as plain
values.

Subject: AIEnabledRMA owner handover: six checks need your input

---

Hello,

We are ready for the owner handover of AIEnabledRMA. All six checks are open and no value is set
yet. Each check needs a value or an account that only you can supply. The nine local drills already
have a recorded pass.

Do not send secrets by email. Put secrets in `prod.env` on the Linux host or the secret store. Send
only plain values by email. The repository holds no real hostname, mailbox, reviewer name or
credential for any of them.

The full request, exact value forms and closing proof for each check are in
[`docs/operations.md`](operations.md#owner-handover). In short, we need this from you:

1. [Trial hostname, mailbox, DNS and TLS](operations.md#1-trial-hostname-mailbox-dns-and-tls):
   two real public host names for the Web and MCP front doors, a real mailbox for certificate
   notices, a real https alert webhook, and DNS records for both host names. Check 1 comes first:
   check 2 uses the host name and TLS from it.
2. [Stripe test-mode run and webhook](operations.md#2-stripe-test-mode-run-and-webhook): a Stripe
   test-mode account with its test keys, and the webhook endpoint registered with the URL built
   from the host in check 1.
3. [Hosted-provider eval run](operations.md#3-hosted-provider-eval-run): an OpenAI-compatible chat
   endpoint whose URL ends in `/v1`, the exact model name, and its API key.
4. [Signed corpus review](operations.md#4-signed-corpus-review): the full name of the real person
   who reads and signs the knowledge base articles.
5. [Dataverse CRM import](operations.md#5-dataverse-crm-import): the organisation URL, an Entra app
   registration with read access, and a yes or no on the field list in the runbook.
6. [Registry push and second-host key rotation](operations.md#6-registry-push-and-second-host-key-rotation):
   a registry host with push credentials, repository names, and a second Linux host for the key
   rotation rehearsal.

Please reply to every open check. In your reply, say where each secret is stored and which values
are plain replies.

## Reply checklist

- [ ] The owner answers every check that `scripts/handover-status.sh` lists as open.
- [ ] The owner confirms where each secret is stored and which values are plain replies.
