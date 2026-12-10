# SMS insights backend — release 1

## Contract and scope

This release extends existing click/payment attribution. It does not add visitor-to-donor
identity matching or change the 24-hour browser attribution policy. New server-enforced
attribution windows and net partial-refund accounting are separate payment work.

Legacy `GET /sms/analytics` remains unchanged. Opt in with `contract=cohort_v1`.
All analytics requests derive organization identity from the authenticated Cognito subject;
query/body account identifiers never select another organization. Environment tags are
checked independently of the account scope key. Public tracking exposes no donor details.

### Automatic donation tracking

Enable `auto-tracking-enabled=true` in DynamoDB AppConfig's
`AppSettings.cloud_services.aws.sms` after completing the rollout. Configure
`donation-url-template`, `tracking-allowed-hosts` (a JSON array), and `tracking-base-url`
in the same section. Settings are selected by the invoked DEV/PROD alias; deployed
functions no longer use the old SMS environment variables. See
[the AppConfig rollout](sms-appconfig-rollout.md) for the configured hosts and routes.
The giving campaign ID is URL-escaped. Unsupported hosts and ownership mismatches are rejected.

Single send example (normal account/recipient authorization and consent still apply):

```json
{
  "resource_type": "campaign",
  "resource_id": "giving-campaign-id",
  "idempotency_key": "client-generated-send-operation-uuid",
  "to_phone_number": "+15555550100",
  "body": "Help us reach our goal: {{donation_link}}"
}
```

`destination_url` may override the template subject to the first-party allowlist. Existing
explicit `text_message_campaign_id` requests still work with automatic tracking disabled.
Without a supplied outreach ID, the backend generates one. The response preserves its
existing fields and adds `tracking: {text_message_campaign_id,status,reason}`. Reuse that
outreach ID for subsequent batches, with a NEW idempotency key for each intended dispatch.
Bulk tracking context belongs at the top level. Each recipient still gets its own link.

Use `{{donation_link}}` once. An existing exact destination URL is replaced in place,
including when surrounded by normal sentence punctuation. Duplicate donation CTAs are
rejected. If neither exists, one tracked link is appended. Other URLs are not rewritten.
Do not submit the resolved preview URL as the message body; submit the original placeholder.

`preview_only=true` on single/scheduled requests returns `body_preview`,
`credits_per_recipient` and tracking metadata without persisting a send/campaign.
Bulk audience preview retains its existing `recipient_summary`, adds `body_preview`,
`text_message_campaign_id`, and `tracking_status`, and estimates the final link's length.
The preview uses a dummy GUID and is not an active link. Send the returned outreach ID
to keep it stable between preview and dispatch. Scheduled preview does not reserve a send.

### Idempotency

The frontend must reuse `idempotency_key` for retries of the same operation and same payload.
The key is scoped by organization, application/environment and operation (send/bulk/schedule).
Transport metadata such as correlation IDs and headers is excluded from the payload fingerprint.
Completed retries return the original response; changed payloads under the same key are rejected.
The table stores a fingerprint and the private response, not raw authorization headers.

Keys are optional for backward compatibility: requests without keys retain existing retry
semantics and MUST NOT be assumed idempotent. Staff never have to enter a key manually.
No TTL is configured: deleting a reservation permits reuse and can duplicate an old send.

A crash after reserving a request can leave an uncertain operation. The same key returns
`status=processing, code=202, request_id=...` and never automatically reexecutes it. Inspect
the original logs/outbox/batch before resolving it. Do not delete its reservation or switch
keys to recover an uncertain send. Deterministic 400 validation rejections are persisted and
replayed as the same rejection; a corrected payload needs a new key. This favors preventing duplicate SMS/credit charges over
automatic recovery. Existing partially prepared bulk audiences remain dispatch-blocked.
HTTP integration should honor the response's existing status/code envelope conventions.

## Analytics API

Summary:

```text
GET /sms/analytics?contract=cohort_v1&from_utc=2026-11-01T00:00:00Z&to_utc=2026-11-08T00:00:00Z
```

Message breakdown: add `view=messages&limit=50`, optionally `batch_id` and/or
`text_message_campaign_id`. Use `next_token` with the same filters and page size.
For one message use `contract=cohort_v1&message_id=GUID`; do not combine message ID with
cohort filters or a continuation token. `view=messages` is also supported for one message.

* A cohort requires `from_utc < to_utc`, spans at most 90 days, and uses acceptance time
  (`SentAtUtc`), not creation time. Queued, canceled-before-dispatch, and rejected sends are
  not accepted messages. Later delivery failure does not erase provider acceptance.
* `outcome_before_utc` defaults to request time; it must be at or after `to_utc` and no later
  than now. A landing/donation must occur at or after message acceptance and strictly before
  this cutoff. Events may occur after the selected send period.
* All times are normalized to UTC. The effective cutoff is embedded in signed continuation
  tokens. Omit it on subsequent pages or send the same value. Tokens are bound to tenant,
  environment, filters, view and page size. Treat them as opaque.
* Responses include `as_of_utc`, `outcome_before_utc`, `consistency`, and `revenue_basis`.
  `consumed_read_capacity_units` reports DynamoDB's consumed-capacity total when supplied;
  unknown capacity is null rather than zero.
  Indexes are eventually consistent. This is current transaction state, not a historical
  ledger snapshot: later refunds can change a report even with the same cutoff. Pagination
  is ordered by acceptance time then message ID; late index arrivals can require a refresh.
* Summary responses include full-cohort `analytics`. Message-list responses contain only
  the selected page under `messages`, plus `next_token`; fetch the summary independently.
  Individual default-summary responses include their message row in `analytics.messages`.
* Maximum page size: 100. Maximum matching cohort: 2,000 messages. Maximum evaluated
  DynamoDB records: 50,000 per request, including filtered records. An exceeded budget fails
  explicitly; it never returns complete-looking partial totals. Narrow the range or batch.
  A single message with excessive lifetime events requires a future event-range index/archive.

Each rate is `{numerator, denominator, percentage}`. Percentages are rounded to two decimals;
zero denominators return null. Tracked provider-accepted messages form the eligible population.

| Field | Numerator | Denominator |
| --- | --- | --- |
| `click_through_rate` | Distinct eligible messages with a landing | Eligible messages |
| `message_conversion_rate` | Distinct eligible messages with a successful donation | Eligible messages |
| `click_to_conversion_rate` | Distinct clicked messages with a successful donation at/after their first qualifying landing | Distinct clicked messages |
| `tracking_coverage` | Tracked accepted messages | All accepted messages |

These are message-level rates, never proof that a particular browser visitor or recipient
donated. Multiple gifts/forwarded visitors count once per message in rate numerators.
Donations without recorded landings count toward message conversion and revenue, not
click-to-conversion. Distinct browser visitors are deduplicated across the full summary;
do not sum per-message visitor counts to reconstruct that summary.

Untracked messages have null engagement/donation fields and `tracking_reason=no_tracking_metadata`.
Tracked messages with no recorded activity have zero counts and false indicators. Browser
events are not verified humans; blocked JavaScript and automated browsers affect measurement.

Transactions are deduplicated by ID, keeping the latest state. Only `success` qualifies;
pending/failed/refunded states do not. `SmsDonationAmount` is the recorded donation component,
grouped by currency. Repeat/recurring payments remain included in donation and revenue totals,
but never inflate message conversion beyond one. Revenue is not a promise of net partial-refund
accounting: a partially refunded transaction still marked success retains its recorded SMS
donation amount. No historical outcomes are fabricated or attributed retroactively.

## Deployment and rollback

The old send/schedule/bulk folders are unresolved Git links in this checkout. Updated tracked
projects are `TextMessagingSend`, `TextMessagingSchedule`, and `TextMessagingSendBulk`.
Each is independently buildable and preserves the deployed assembly, namespace, handler,
function name and defaults. The solution and `lambda-runner.json` point to these projects.
Do not release from the obsolete Git-link folders.

For the current DEV/PROD rollout, follow [sms-appconfig-rollout.md](sms-appconfig-rollout.md),
which includes the conditional online backfill and existing event-table ownership.
The baseline sequence below also describes provisioning a new installation.

1. Keep AppConfig `insights-enabled=false` and automatic tracking disabled. Complete the baseline
   rollout in `SMS-TRACKING.md`, including click/payment application support and trusted
   delivery callbacks. Shared tables serve multiple environments; coordinate migrations.
2. Deploy the updated `sms-tracking-tables.json` (retained send-request table included).
3. Pause SMS writers as described in the baseline rollout. Run the original scope/index
   migration if necessary. Then run `migrate-sms-insights.ps1` in plan mode, inspect results,
   and use `-Apply -WritersPaused`. It adds `AccountSentAt-index` (account + sparse
   `AnalyticsSentAtUtc`), click `MessageID-index`, and transaction `SmsMessageID-index`.
   It normalizes accepted-send index keys without changing send/payment history. Repeat
   backfill verification for every app/runway sharing the table.
4. Deploy updated workers BEFORE resuming writers: dispatch acceptance now writes the sparse
   analytics timestamp atomically with `SentAtUtc`. This avoids indexing null timestamps on
   unsent messages. Do not resume an old worker that omits the analytics key.
5. Run migration `-Verify` with the same profile/region/app/runway. It fails on missing or
   inactive indexes, wrong schemas, incomplete accepted-message backfill, or missing request table.
6. Deploy the updated Lambda packages and `sms-insights-operations.json` with the existing
   sender/analytics roles and log groups. This policy is additive to the baseline campaign,
   link, consent and payment permissions. Configure an operations SNS topic for alarms.
   Structured `SmsSendRequestNeedsReconciliation` logs include the request ID; route these
   to existing operational alerting. The included insights/click alarms aggregate all aliases
   sharing each physical function log group.
7. Deploy `sms-runtime-config.json` for separate DEV/PROD Secrets Manager signing keys.
   Store each ARN in AppConfig `analytics-cursor-secret-arn`. Each secret contains at least
   32 random bytes encoded as base64. Keep keys stable across versions; rotation invalidates
   existing cursors. Configure the destination template, allowlist and redirect URL in AppConfig.
8. Apply API Gateway stage method throttling to the public click route and redirect route,
   using the existing stage owner/configuration. The current rollout sets click POST to 50 requests/second
   with burst 100; tune against expected bulk-send traffic and 429 metrics. The stage is not owned
   by these additive templates and is not automatically replaced.
9. Enable insights and automatic tracking for DEV only. Complete live tests below, then
   use the existing controlled rollout process for other environments.

Example migration command (requires PowerShell 7.5+ and AWS CLI):

```text
pwsh -File deployment/migrate-sms-insights.ps1 -Profile default -Region us-east-1 -App gany -Runway dev
```

Rollback: disable the two feature flags first; keep retained tables/indexes/reservations.
Preserve the updated dispatch writer while serving the legacy analytics contract. If a worker
must be rolled back, keep cohort reporting disabled and repeat the accepted-key backfill
before reenabling. Do not delete request reservations to retry uncertain messages.

## Validation and release gates

Run `dotnet run --project tests/SmsInsightsChecks/SmsInsightsChecks.csproj` for reducer,
API-store, cursor, send-replay and bounded-work regression tests against a fake DynamoDB
boundary. It never contacts AWS or sends a message. The 2,000-message / 20,000-click reducer
benchmark must complete within five seconds; it is NOT a network performance test.
Run the existing `tests/TextMessagingChecks -- --routing-only` checks for legacy contracts.
Build the solution and each changed Lambda package before release.
Run `pwsh -File tests/Test-SmsInsightsMigration.ps1` for offline timestamp and index-schema
checks. The migration is read-only unless `-Apply -WritersPaused` is explicitly supplied.

DEV acceptance still requires a consented recipient and test-payment environment: verify
single/bulk/scheduled sends; duplicate HTTP retries; forwarded links; login/checkout handoff;
successful, pending and failed donations; full refund reconciliation; and tenant isolation.
For 100 sequential summary requests against a representative 2,000-message / 20,000-click
cohort, target p95 under 15 seconds and no timeout, report-budget, or reconciliation errors.
Measure actual consumed capacity/latency and narrow limits before general availability if
needed. Do not interpret mock timings as proof of this target.

`tests/Measure-SmsInsights.ps1` runs the live summary benchmark with a SecureString bearer
token and emits p95 latency, evaluated-record and capacity measurements without printing
the token. Supply an authenticated HTTPS summary URL and an isolated representative DEV
cohort. It is a read-only load test, not a donation or message generator.

Read-only AWS readiness check on 2026-11-09, profile `default`, `us-east-1`, alias `gany_dev`:

* Analytics and send functions exist on dotnet10.
* `TextMessageClick` and `TextMessageSendRequest` do not exist.
* `TextMessage` has only `AccountScopeKey-index`; the acceptance index is absent.
* `TransactionAmount` lacks the SMS indexes.
* Send tracking URL/allowlist/template/automatic flag and analytics enable flag are unset.
* The read-only migration plan stops on existing messages with missing/incorrect account
  scope keys. Complete the baseline scope migration before applying the acceptance-key migration.

No AWS resources were mutated during this check. Live acceptance and network performance
remain blocked until baseline infrastructure and configuration are deployed.

Local verification on 2026-11-09: the full SMS solution builds successfully; 50 new insights
checks, 47 existing non-database checks, and 9 migration checks pass. The representative
reducer benchmark completed in 45 ms. Both CloudFormation templates passed AWS template
validation. Existing dependency vulnerability/build warnings remain; no dependencies were
upgraded as part of this change. The legacy broker regression was updated to assert its
current partial-batch retry response instead of expecting an exception with a null context.
