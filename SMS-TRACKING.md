# SMS delivery and donation tracking

For automatic tracking, retry-safe send API extensions, and opt-in cohort insights, see
[the release 1 backend contract and rollout](docs/sms-insights-release-1.md). The legacy
analytics behavior described below remains compatible.

This implementation extends the existing queue/credit flow. It is source-complete for local verification; AWS resources, indexes, permissions, application releases and real-provider/payment checks must be rolled out separately. No SMS or payment is sent by the regression suite.

## Contracts

Single, scheduled and bulk requests accept these optional fields to enable tracking:

```json
{
  "text_message_campaign_id": "11111111-2222-4333-8444-555555555555",
  "resource_type": "campaign",
  "resource_id": "the-giving-campaign-id",
  "destination_url": "https://your-approved-first-party-host/give?campaignId=the-giving-campaign-id",
  "body": "Help us reach our goal.",
  "to_phone_number": "+15555550100"
}
```

Use one new campaign GUID per outreach effort, and reuse it across batches. Bulk requests can exceed 99 recipients and retain one batch ID. Recipient writes are split internally into transactions of eight, keeping maximum-sized items below the DynamoDB 4 MB transaction limit. A persisted DispatchReady flag blocks scheduler and worker dispatch until the entire audience is saved; legacy batches without the flag remain compatible. Failed or timed-out intake before activation leaves a preparing batch blocked for operator inspection; it is not automatically resumed. API payload, Lambda duration, credits and provider throughput still apply. Deploy the updated workers and scheduler before enabling larger bulk intake because older workers do not enforce the readiness flag. The campaign is immutably bound to the organization/environment, giving campaign and destination. Bulk fields belong at the top level and are inherited by recipient messages; different campaign IDs in one batch are rejected. Untracked sends retain their current contract. Tracking is opt-in through these API fields; this release does not add a campaign picker or an analytics dashboard to the SMS composer.

The service appends a unique first-party redirect URL to each final message body **before** calculating credits. Do not also include the untracked destination in the body. The URL contains only a random message GUID. A forwarded SMS remains attributable to the originating outreach, but donor identity always comes from the actual payment, never from the recipient contact.

New Lambda projects, included in the solution and release inventory:

| Project | Route/source | Behavior |
|---|---|---|
| TextMessagingAPIGetTextMessageLink | Public `GET /sms/l/{message_id}` | No-cache redirect; does not count a click |
| TextMessagingAPIRecordTextMessageClick | Public `POST /sms/clicks` | Idempotent browser landing event |
| TextMessagingAPIGetTextMessageAnalytics | Authenticated `GET /sms/analytics` | Organization metrics, optional campaign/batch/date filters |
| TextMessagingAPIProcessDeliveryEvents | Private SNS subscription | Provider delivery events, deduplication and conditional status updates |

Click body: `sms_message_id`, `click_id`, `visitor_id`, all GUIDs. Organization/campaign/batch and occurrence time come from server records. A link becomes active only after dispatch acceptance is persisted. Public redirects and clicks never return phone numbers, contacts or message bodies. Public telemetry still needs API throttling; browser visitors are not verified humans and previews that execute JavaScript cannot be perfectly excluded.

Analytics filters: `text_message_campaign_id`, `batch_id`, `from_utc` (inclusive), `to_utc` (exclusive). The authenticated Cognito `sub` is resolved through the existing staff-to-organization mapping; a caller-supplied account ID cannot select another tenant. Date filters apply to message creation, landing occurrence and donation occurrence independently. Delivery states describe the current state of messages created in that range. Currency totals are separate; a combined donation amount is null for mixed currencies. Donation conversion is successful transactions / landing events, and may exceed 100%. Estimated segments and provider-reported costs are separate; unknown costs are not treated as zero. The AWS price field is interpreted using its documented thousandths-of-a-US-cent unit; verify provider samples against billing during DEV acceptance.

Message history accepts `next_token` and returns the next cursor. Continue until it is empty, including when a filtered page contains no messages. Reuse the same filters with a cursor. Account, batch, campaign and provider indexes include environment scope. The pending dispatcher uses an environment-scoped pending index rather than a table scan.

## Delivery and consent semantics

`sent` means accepted by the sending API. `TEXT_SUCCESSFUL` is carrier acceptance; only `TEXT_DELIVERED` produces `delivered`. Unsupported provider event types fail visibly for investigation. Terminal delivered/failed/canceled states cannot be overwritten by delayed callbacks. Provider event IDs are deduplicated transactionally with message/counter updates. Events arriving before dispatch persistence are retried through Lambda's asynchronous delivery policy and then retained in the failure queue if still unresolved.

Batch `SentCount` is cumulative provider acceptance, `FailedCount` is dispatch rejection, and `DeliveryFailedCount` is later delivery failure. `DeliveredCount` is a subset of accepted sends. `QueuedCount`, `ScheduledCount` and `SendingCount` are disjoint current pending states. Scheduled completion, cancellation and eligibility rejection update the proper counter atomically. Batch `Status` describes dispatch completion; inspect delivery counters for later carrier outcomes.

Provider delivery failures never trigger a credit refund; only definite synchronous dispatch failures refund the reservation. A crash between provider acceptance and persistence still needs reconciliation; do not reset uncertain `sending` records to queued. Analytics exposes the sending population for investigation.

Phone-only sends now require affirmative current consent. Contact-backed sends also honor phone-level opt-out and still pass CRM eligibility checks. Consent writes keep an environment-tagged audit record and a deterministic account/environment/normalized-phone current record. Newer current records cannot be replaced by older writes. Existing random-ID evidence is read through the AccountID index when no current record exists; latest evidence wins, with opt-out winning equal-time ties. Tagged evidence from another environment is excluded. Old untagged evidence retains its legacy account-wide interpretation and should be reviewed before rollout. Legacy phone values must be valid for their configured country.

Legacy HTTP webhook processing fails closed. Existing Lambda directories in this checkout include unresolved Git links, so the new trusted processor is a normal tracked project rather than placing required code inside an untracked legacy gitlink directory. Remove the old public webhook route during rollout.

## Attribution through payment

Web2.0 and Intake extend their existing attribution service with SMS, preserving the Social wire contract. One primary source is retained: a new eligible SMS landing replaces Social and vice versa. SMS handoff carries `smsid`, `smsclickid`, `smsvisitorid` and `smsat`; the original timestamp preserves the 24-hour window across applications. Navigation/retries reuse the click ID, while a fresh visitor opening a forwarded original SMS link creates a separate browser event. Tracking failures never block checkout.

Payment requests use `sms_message_id`. The shared validator checks the dispatched message's organization, giving campaign and environment. Requests containing both SMS and Social primary attribution are rejected. New pledges and recurring schedules persist SMS attribution; existing pledge/schedule charges use their saved source. Payment completion stores SMS attribution and donation-only amount on the canonical `TransactionAmount` row and serialized `GivingRecord`. Analytics deduplicates by transaction ID and excludes pending, failed and refunded current states. Historical untagged donations are not backfilled.

Changed repositories: PlatformTextMessagingAPI, PlatformLibrary, PlatformPaymentAPI, PlatformDataAPI, PlatformQRCodeAPI, WebApps/Web2.0 and WebApps/GoGiveAnywhere.Intake.

## Rollout order

For the current DEV/PROD deployment, use [the AppConfig rollout guide](docs/sms-appconfig-rollout.md).
It preserves the separately managed event table and uses a conditional online backfill
for derived message keys. The bootstrap sequence below applies to new installations.

1. Pause SMS producers, scheduler, workers and legacy delivery callbacks. Preserve uncertain sends for reconciliation. Back up existing tables and verify legacy messages have correct AppName/Runway. Use the actual alias components (for example `gany` / `dev`).
2. Deploy `deployment/sms-tracking-tables.json` once for the shared tables. Existing text/payment tables are not replaced. New tables retain data on stack deletion.
3. Run `deployment/migrate-sms-tracking.py --profile PROFILE --region REGION --app gany --runway dev` to preview. After reviewing the plan, use `--apply --writers-paused`. Repeat the row backfill for each application/runway. This adds account/batch/campaign/pending/provider indexes to TextMessage, SMS indexes to TransactionAmount, and the legacy consent AccountID index. It backfills message scope keys and batch counters. Wait for every index to become ACTIVE before deploying indexed reads. Consent evidence and payment records are not rewritten.
4. Provision the four new Lambda functions using their defaults and assign appropriate execution roles. Build/publish the updated shared libraries with all SMS Lambdas and affected Payment, CRM pledge, Data LookupTinyUrl and QRCode GetRedirectUrl consumers. The release runner updates existing functions; it does not provision these resources or roles.
5. Create an AWS SMS configuration set. Deploy `deployment/sms-delivery-events.json` with its ARN and the **qualified alias ARN of scanpay_process_delivery_events** as `WebhookAliasArn`. Configure that set's SNS event destination for `TEXT_ALL` using the returned topic ARN. The template restricts provider publishing, Lambda invocation and SNS dead-letter publishing. Lambda async failures also go to the queue; give the processor execution role `sqs:SendMessage` on it. Connect the included alarm to your existing operations notification destination.
6. Configure DynamoDB AppConfig `AppSettings.cloud_services.aws.sms` separately for DEV/PROD: `configuration-set`, `event-topic-arn`, `tracking-base-url` (the environment's `/sms/l` HTTPS route), and `tracking-allowed-hosts` (an explicit JSON array of first-party hosts). Provider configuration requires the configuration set and existing `text-messaging-pool`. The AppConfig-aware Lambdas ignore the former SMS environment variables.
7. Grant narrowly scoped DynamoDB access: producers need campaign/link writes and campaign ownership reads; the processor needs event PutItem plus message/batch read/update; redirect/click handlers need message/link reads and click writes; analytics needs queries on text/click/transaction scope indexes. Payment and pledge validators need message/link reads. Existing consent, credit, CRM queue and subscription permissions still apply.
8. Deploy `deployment/sms-tracking-routes.json` with the existing REST API IDs, Cognito authorizer ID and new unqualified Lambda ARNs. Stage routing uses the existing `runwayAlias` variable. Apply public telemetry throttling, remove the old public webhook route and publish the intended API stages. No function URL should expose the delivery processor.
9. Deploy Web2.0 and Intake together with backend support. Intake SMS tracking URLs follow each environment's existing Social tracking URL. Resume processing only after indexes, configuration and permissions are ready.
10. In DEV, verify one consented test recipient, scheduled/canceled sends, an actual provider receipt, a forwarded link, login/checkout handoff, successful/pending/failed/refunded test payments, saved pledge and recurring attribution, and cross-channel replacement. Compare reported price units to provider billing. These live acceptance checks are not performed by local tests.

## Local verification

Build the SMS solution and modified payment/resolver projects. Run `tests/TextMessagingChecks` against an isolated loopback DynamoDB server on port 18000; it recreates only its local test tables with fake credentials. Docker DynamoDB Local remains supported. `tests/local_dynamo.py` is a Flask-free transport for an installed Moto emulator when Docker is unavailable. Use `--routing-only` for non-database checks.

`node tests/intake-attribution.cjs` verifies the actual Intake service through a local mocked browser/HTTP boundary. In Web2.0, `ng test --watch=false --ts-config=tools/sms-attribution.tsconfig.json --include=src/app/core/query-params/social-attribution.service.spec.ts` runs focused Social/SMS tests. The full existing test configuration currently has unrelated sponsorship spec compile errors; its platform UI checker also reports two pre-existing sponsorship column-alignment errors. The component-file checker passes. No SMS page layout was changed.

Verified locally on 2026-10-01: 58 SMS regression checks against the loopback Moto emulator, 9 focused Web2.0 tests, the Intake behavioral harness, and the existing Social attribution regression harness. SMS, payment completion, TinyUrl and QR redirect projects built successfully. Provider delivery, deployed authorization/IAM, real billing units and live payment/refund reconciliation still require the DEV checks above.

