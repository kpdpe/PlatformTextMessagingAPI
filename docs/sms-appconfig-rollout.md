# SMS AppConfig rollout

SMS uses the existing **DynamoDB AppConfig table**, not the AWS AppConfig managed service.
Keys are `AppName=gany`, `Environment=dev|prod`. Settings are in the JSON string
`AppSettings`, at `cloud_services.aws.sms`. Other application settings and both
existing origination pool values are preserved.

| Setting | DEV | PROD |
| --- | --- | --- |
| configuration-set | GGA-DEV-CRM | GGA-PROD-CRM |
| event-topic-arn | giveanywhere-sms-delivery-dev SNS topic | giveanywhere-sms-delivery-prod SNS topic |
| tracking-base-url | https://api.gogiveanywhere.com/dev/sms/l | https://api.gogiveanywhere.com/prod/sms/l |
| tracking-allowed-hosts | stage.gogiveanywhere.com | gogiveanywhere.com |
| donation-url-template | https://stage.gogiveanywhere.com/individual/pledgedonation/{campaign_id} | https://gogiveanywhere.com/individual/pledgedonation/{campaign_id} |
| analytics-cursor-secret-arn | DEV Secrets Manager reference | PROD Secrets Manager reference |
| auto-tracking-enabled | Boolean release flag | Boolean release flag |
| insights-enabled | Boolean release flag | Boolean release flag |

The signing keys are separate Secrets Manager secrets. They are not stored in the
AppConfig document, Lambda environment, source control, or deployment logs. Each
secret contains a random 64-character alphanumeric string that decodes as base64
to 48 bytes. Rotating a key invalidates existing pagination cursors.

Runtime configuration is read consistently once per Lambda invocation and selected
from the invoked alias. DEV and PROD can share a function version without sharing
their runtime settings. Missing configuration fails closed. Old environment flag
fallbacks remain solely for offline helpers called without a Lambda context.

## Deployment

Run from this repository using PowerShell 7.5+ and the `default` AWS profile in
account 145505076425, us-east-1. Scripts throw on AWS errors and do not log secrets.
Package the analytics Lambda first (or run `deployment/build-sms-appconfig.ps1`):
the AppConfig updater loads AWS SDK assemblies from its Release/net10.0/publish
directory. It uses direct SDK reads/writes to preserve the exact AppSettings string
for its conditional update, avoiding differences observed in CLI string decoding.

1. Deploy `deployment/sms-tracking-tables.json` as `giveanywhere-sms-tracking-storage`
   with `CreateEventTable=false`; the existing event table stays managed by
   `giveanywhere-sms-event-storage`. New tables have point-in-time recovery and retain policies.
2. Deploy `deployment/sms-runtime-config.json` as `giveanywhere-sms-runtime-config`
   with CAPABILITY_NAMED_IAM. It creates signing secrets and the runtime read policy.
3. Run `deployment/set-sms-appconfig.ps1 -Apply` to configure both environments with
   the release flags disabled. Updates compare the previous AppSettings string to
   avoid overwriting another administrator's concurrent changes.
4. Run `deployment/complete-sms-indexes.ps1 -TableName <name> -Apply` for TextMessage,
   TransactionAmount and TextMessageConsent. Each table's indexes are created one
   at a time; existing schemas are checked, and every new index must become ACTIVE.
5. Run `deployment/backfill-sms-scope-online.ps1` to inspect the plan, then `-Apply`.
   It only changes derived scope/acceptance keys. All source and previous target
   attributes are compared atomically; a concurrent modification stops the run.
   It never changes message status, batch counters, recipients or payment records.
   Rerun without `-Apply` and require zero pending changes.
6. Run `deployment/build-sms-appconfig.ps1`, then `deployment/deploy-sms-appconfig.ps1`
   for a read-only preflight, then the latter with `-Apply`. Separate packages are
   built for nine Lambdas. Existing runtime/handler/role/network settings must match.
   Obsolete SMS environment variables are removed, versions published, aliases
   updated with revision guards, and uploaded hashes verified.
7. Run `deployment/set-sms-route-throttles.ps1 -Apply` for both stages.
8. Run `deployment/test-sms-appconfig-readiness.ps1`. Require passing storage/config
   checks and verify both aliases contain the updated code before enabling release
   DEV flags with `deployment/set-sms-appconfig.ps1 -Runways dev -Apply -EnableInsights -EnableAutoTracking`.
   Run `deployment/test-sms-runtime.ps1` after deployment to verify delivery trust
   isolation. After enabling, run it with `-ExpectInsightsEnabled` to verify live
   analytics, secret access and pagination; use `-Runways dev` for the DEV checks.
   Also verify send preview generation, then repeat enablement and smoke checks
   with `-Runways prod`. Disable flags again on failure by running the settings
   script with `-Apply -Runways <environment>` and no enable switches.

The user handled Lambda build/deployment. No Lambda code or alias was updated
by the assistant's infrastructure rollout. Nine local release packages and the
read-only deployment preflight passed. Activation was subsequently verified as
recorded below.

| Project directory | Lambda function |
| --- | --- |
| TextMessagingSend | scanpay_send_text_message |
| TextMessagingSendBulk | scanpay_send_bulk_text_messages |
| TextMessagingSchedule | scanpay_schedule_text_message |
| TextMessagingAPIProcessTextMessages | scanpay_process_text_messages |
| TextMessagingAPIProcessScheduledTextMessages | scanpay_process_scheduled_text_messages |
| TextMessagingAPIProcessDeliveryEvents | scanpay_process_delivery_events |
| TextMessagingAPIGetTextMessageAnalytics | scanpay_get_text_message_analytics |
| TextMessagingAPIGetTextMessageLink | scanpay_get_text_message_link |
| TextMessagingAPIRecordTextMessageClick | scanpay_record_text_message_click |

Deploy each project's own assembly/handler and update both `gany_dev` and
`gany_prod`. Use the first three directories above, not the older gitlink folders
named TextMessagingAPISendTextMessage, TextMessagingAPISendBulkTextMessages and
TextMessagingAPIScheduleTextMessage. Keep non-SMS environment variables and all
existing role/network settings. Remove obsolete SMS environment variables after
publishing the AppConfig-aware versions; the new code ignores those old variables.

Build/deployment manifests under ignored `artifacts/sms-appconfig` record package
hashes, previous versions and alias promotion results. Roll back an alias to its
recorded previous version if required; old versions retain their old environment
configuration. Disable the release flags first. Retain additive tables/indexes;
deleting them is not part of a code rollback.

## Verification and limits

Local suites cover AppConfig parsing, fail-closed defaults, separate signing keys,
cursor tampering/tenant binding, automatic tracking, delivery idempotency and
cohort calculations. Deployment checks must additionally verify alias hashes,
trusted-topic isolation, secrets access, live preview generation, authentication,
invalid public links and index-backed analytics.

Initial historical scan found 26 tagged messages, including 13 accepted messages;
13 rows required derived-key backfill. Eight untagged legacy messages remain
excluded. No historical clicks, conversions or attribution are fabricated.

Per-stage throttles are shared across callers: redirect 100 requests/second,
burst 200; click recording 50/second, burst 100; analytics 10/second, burst 20.
These are operational limits, not per-donor rate limiting.

The existing payment functions already contain SMS attribution code. This rollout
does not execute payments or send SMS. A real campaign send, browser landing and
successful/refunded test donation are separate end-to-end validation steps.

## Infrastructure verification — November 9, 2026

Completed for DEV and PROD in account 145505076425, us-east-1:

- Tracking storage, runtime secrets/config permissions, insights permissions and
  monitoring stacks are CREATE_COMPLETE. All four new tracking tables have PITR enabled.
- All required tables and index schemas passed `test-sms-appconfig-readiness.ps1`.
  The sequential index migration finished successfully; no index creation remains running.
- DEV and PROD each passed `migrate-sms-insights.ps1 -Verify`. Thirteen accepted
  tagged messages (12 DEV, one PROD) have canonical acceptance keys. The online
  backfill plan reports zero pending changes across 26 tagged messages. Eight
  unassigned legacy rows remain excluded. Both existing batch counters reconcile.
- Both environment configurations have the correct delivery topic/configuration set,
  redirect route, donation host and separate 48-byte cursor signing key. Both release
  flags remain false, pending Lambda deployment and runtime acceptance checks.
- Public unknown-link GET and click POST returned 404 in both stages. Unauthenticated
  analytics returned 401. Route throttles were read back and both monitoring alarms
  were OK with actions enabled.
- Local validation: 56 analytics/configuration checks, 47 routing checks and nine
  migration checks passed. Nine independent Lambda packages built, and their
  read-only deployment preflight passed. Deployment scripts parse successfully.

At this infrastructure checkpoint, no Lambda code or alias had been modified by
the assistant and all nine DEV/PROD aliases still referenced pre-rollout versions.
The subsequent user deployment and activation are recorded below. Infrastructure
verification alone does not claim a live successful SMS send, delivery receipt,
browser conversion or payment test.

## Post-deployment activation — November 9, 2026

The user deployed the Lambdas. Initial inspection caught seven PROD aliases still
on old versions; those promotions subsequently appeared in AWS. All seven promoted
versions matched their DEV counterparts' non-SMS runtime configuration. No aliases
were changed by the assistant. Current versions in both environments are send 22,
bulk 27, schedule 20, dispatch 10, scheduler 9, delivery 6, analytics 6, redirect 5
and click recording 6.

DEV was enabled and verified first, followed by PROD. Both AppConfig records now
have `auto-tracking-enabled=true` and `insights-enabled=true`. A CLI-based exact-value
condition initially rejected updates; switching the updater to direct SDK reads
and writes resolved the mismatch without weakening concurrency protection. A deep
comparison verified that DEV's non-SMS AppConfig values were preserved.

Both environments passed `test-sms-runtime.ps1 -ExpectInsightsEnabled` and
`test-sms-preview.ps1 -Runway <environment>`: own-topic trust, rejection of the other
environment's topic, index-backed insights, Secrets Manager key access, automatic
campaign tracking identity, environment-specific preview URL and credit estimation.
The preview check uses an existing owned campaign with `preview_only=true` and no
recipient. No SMS message, click event or payment was created by these checks.

Remaining acceptance: use a consented DEV test recipient, follow the real campaign
SMS link in a browser, complete a sandbox donation, and reconcile delivery, click
and conversion reporting. Historical untracked messages do not acquire retroactive
engagement. Frontend dashboard acceptance is separate from these backend checks.
