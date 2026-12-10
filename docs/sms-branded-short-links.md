# Branded SMS links

New format: `https://tinyurl.gogiveanywhere.com/s/d/<22-character-token>` for DEV,
and `/s/p/<22-character-token>` for PROD. The token is base64url of the canonical
GUID bytes. All 128 bits of the message identity remain intact; no short-code
lookup table or index is needed. The complete URL is 61 characters rather than
the 77-character DEV API URL (78 for PROD).

The CloudFront viewer-request function recognizes only the reserved `/s/` paths,
validates canonical tokens and sends an uncached 302 to the existing environment's
SMS redirect. That Lambda still validates dispatch and environment, then appends
the original message GUID as `smsid` at checkout. Neither redirect records a click;
checkout records the landing event. Existing TinyUrl paths pass through unchanged,
and previously sent full-GUID SMS links remain valid.

Sending and preview calculations use the same link builder, including segment
costs. Frontend rescheduling decodes the compact ID and replaces the old link
with `{{donation_link}}`, allowing the replacement message to get its own identity.

## Deployment

Rebuild these projects with the updated TextMessagingService and deploy both aliases
(`gany_dev`, `gany_prod`):

| Lambda | Project |
|---|---|
| `scanpay_send_text_message` | `TextMessagingAPISendTextMessage/SendTextMessage.csproj` |
| `scanpay_send_bulk_text_messages` | `TextMessagingAPISendBulkTextMessages/SendBulkTextMessages.csproj` |
| `scanpay_schedule_text_message` | `TextMessagingAPIScheduleTextMessage/ScheduleTextMessage.csproj` |

No payment or existing redirect Lambda changes are required. These sender changes
are inactive until AppConfig selects `tracking-link-format: compact_guid` and
the matching branded `tracking-base-url` in the same conditional update.

- `deployment/deploy-sms-branded-redirect.ps1`: runtime-tests and publishes the edge
  function, backing up the current distribution before association. AWS CLI
  profile `giveanywhere-preview-deploy`, distribution `E3DKB16SA1IKTN`.
- `deployment/set-sms-short-links.ps1`: dry-run configuration plan by default.
  After sender deployment and edge verification, use `-Apply -Runways dev` and
  then `-Apply -Runways prod`. This changes only link format/base URL; it does not
  enable PROD General Fund settings or change payment credentials.
- `deployment/verify-sms-branded-links.ps1 -Runway dev|prod -MessageID <sent-guid>`:
  verifies both redirect hops without loading checkout or recording clicks.
- Existing preview scripts now read the expected link format from AppConfig.

Rollback future sends with `set-sms-short-links.ps1 -Legacy -Apply`. Retain the edge
function while any compact links remain in use; removing it would break those
messages. Previous distribution configuration is saved under `artifacts/sms-short-links`.

## Validation

58 non-database backend checks passed, including GUID byte order, DEV/PROD route
isolation, legacy format and a one-versus-two segment boundary. Edge tests cover
204 random/known message/environment round trips, malformed/noncanonical tokens,
fixed redirect destinations and legacy passthrough. AWS runtime tests cover both
environments, invalid tokens and legacy requests. SMS frontend regression suite
passed (68 tests), and frontend policy checks passed.

AWS reference: [CloudFront Functions event structure](https://docs.aws.amazon.com/AmazonCloudFront/latest/DeveloperGuide/functions-event-structure.html).

## Rollout status — 2026-11-09

- Edge function `giveanywhere-sms-branded-redirect` is published and attached to
  the existing tinyurl distribution. A full configuration comparison confirms
  that only its viewer-request association changed.
- Live DEV compact link resolves the already-delivered test SMS to the same
  checkout `smsid`; querying the opposite environment returns 404. Redirect-only
  checks did not load checkout or create new click events.
- PROD token routing passed AWS runtime checks and the public branded first hop.
  The bounded data lookup found no existing tracked PROD message with a production
  checkout destination, so no new PROD text was generated for validation.
- DEV and PROD frontend compatibility updates are published and verified against
  public files after completed invalidations. Both builds and policy checks passed.
- The user's rebuilds are deployed: single=24, bulk=29, schedule=22 in both
  DEV and PROD. `compact_guid` is now active in both environments. DEV single,
  scheduled and bulk previews passed; PROD Campaign preview passed with a branded
  link. PROD General Fund activation and payment settings were not changed.
- One explicitly requested DEV test was sent with a compact link in a single SMS
  segment, and carrier delivery was confirmed. Message ID:
  `2c5067c7-88bf-499f-b976-ec7519b22d89`. The send's idempotency record and response
  are retained under `artifacts/sms-short-links/dev-test-send*.json`.
