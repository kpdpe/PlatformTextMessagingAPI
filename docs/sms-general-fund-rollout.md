# General Fund SMS tracking — DEV and PROD

General Fund is an Offering (`resource_type: "offering"`), not a Campaign. The
composer submits its actual Offering ID; the backend verifies organization
ownership and binds the outreach identity to the resource type, ID and URL.
Each recipient still receives a distinct SMS message ID and redirect.

## Implementation

- TextMessagingService: automatic Offering tracking, separate URL template, owner
  validation and resource-type binding. Existing Campaign destinations remain valid.
- PlatformLibrary/DataModel: explicit resource-aware SMS validation. Existing
  Campaign validation signatures remain compatible; type, owner and environment
  must match a dispatched message.
- PlatformPaymentAPI/PaymentService: validate Offering attribution before payment
  processing and retain its SMS ID in the giving record.
- PlatformLibrary/PaymentModel: the active recurring scheduler validates and saves
  SMS attribution. Pledge schedules validate the saved pledge's campaign binding.
- Web2.0: General Fund is available in the shared SMS selector; contact and bulk
  composers send an Offering resource type instead of treating it as a Campaign.
- Intake2.0: capture the incoming SMS ID, record an idempotent click, and include it
  in payment requests only for the matching organization/Offering. Attribution is
  scoped to the API environment and expires after 24 hours. Tracking failures do
  not block checkout; repeated click attempts reuse their identifiers.

## Release order

1. Rebuild and deploy affected Lambdas to `gany_dev`, then `gany_prod`:
   `scanpay_send_text_message`, `scanpay_send_bulk_text_messages`,
   `scanpay_schedule_text_message`, `scanpay_one_time_pay`,
   `scanpay_complete_one_time_pay`, `scanpay_complete_payment`,
   `scanpay_create_schedule_payment`, and `scanpay_process_schedule_pay`.
   Include the current shared DataModel and PaymentModel dependencies in payment packages.
   The excluded legacy PaymentService/PaymentScheduler.cs is not the runtime scheduler.
2. Publish Intake2.0 to both hosted checkout environments. Verify the released
   bundle includes SMS capture and that `give/onetime` receives `sms_message_id`.
3. Apply the narrow, conditional configuration update:
   `deployment/set-sms-general-fund-config.ps1 -Apply`. Its default dry run changes
   nothing. It adds only the environment's intake host and General Fund template;
   payment credentials and existing tracking flags remain unchanged.
4. Publish Web2.0, then run recipient-free previews for each environment using
   `deployment/test-sms-general-fund.ps1 -Runway dev|prod -OrganizationID ... -OfferingID ...`.
   Use an Offering owned by that environment's organization. Verify wrong-owner
   previews are rejected. Existing Campaign preview checks must also pass.
5. Complete the authorized controlled DEV SMS/click/test-payment flow, then check
   the resulting message's clicks, successful payment and conversion in insights.
   PROD verification uses previews and reads, not real SMS sends or payments.

| Setting | DEV | PROD |
|---|---|---|
| Intake host | stage.givenow.gogiveanywhere.com | givenow.gogiveanywhere.com |
| `general-fund-url-template` | `https://stage.givenow.gogiveanywhere.com/?data=6000:{account_id}:{offering_id}:us` | `https://givenow.gogiveanywhere.com/?data=6000:{account_id}:{offering_id}:us` |
| Redirect | `https://api.gogiveanywhere.com/dev/sms/l` | `https://api.gogiveanywhere.com/prod/sms/l` |

## Verification and current release status — 2026-11-09

- 53 offline SMS checks passed, including Offering resource/tenant/environment
  isolation, destination construction and existing Campaign behavior.
- Two General Fund checks reject malformed/competing attribution before payment.
- SMS frontend regression suite passed (83 tests); frontend policy checks passed.
- Intake regression suite passed (134 tests); focused SMS/payment-request suite
  passed (12 tests). DEV and PROD Intake builds passed.
- Web2.0 production build passed. General Fund was visible in the authenticated
  DEV organization's SMS composer.
- The user deployed the Lambdas and restricted activation to DEV. General Fund
  AppConfig is applied to DEV only. Single, scheduled and bulk previews passed
  through the Lambda handlers and API Gateway for the actual DEV General Fund.
  An Offering mislabeled as a Campaign was rejected. PROD General Fund AppConfig
  remains unapplied; do not activate PROD without renewed user instruction.
- Existing live DEV and PROD delivery-topic isolation, analytics reads and cursor
  secret access passed. The missing PROD sender alias was restored to verified
  version 2 with stage-scoped API permissions; an authorized organization read
  passed without changing sender settings.
- Hosting was located in account 245092049965 using `giveanywhere-preview-deploy`.
  DEV and PROD Intake2.0 updates are published; completed invalidations and public
  index/tracking-bundle hashes match the tested artifacts. The DEV General Fund
  form renders successfully. No SMS ID was supplied during that browser check.
- Frontend publication uses `deployment/publish-sms-frontends.ps1`; public release
  verification uses `deployment/verify-sms-frontend-release.ps1`. Prior entry points
  and deployment manifests are saved under `artifacts/general-fund-support/releases`;
  old hosted assets are retained for active sessions and rollback.
- Both Web2.0 releases are also published and verified: all four invalidations
  completed, and their public index/tracking bundles match the tested artifacts.

### Frontend deployment targets

| Release | Bucket | CloudFront distribution |
|---|---|---|
| Intake DEV | `givenow2.gogiveanywhere.com` | `E1PIY8XCR3AMMP` |
| Intake PROD | `givenow1.gogiveanywhere.com` | `EP3CSY54R3V37` |
| Web2.0 DEV | `gogiveanywhere2.com` | `EYXLHZQDOM7BL` |
| Web2.0 PROD | `gogiveanywhere1.com` | `E3293012YDHW2L` |

The user owns Lambda builds/deployment. Verified DEV alias versions for this
release are send=23, bulk=28, schedule=21, one-time-pay=544,
complete-one-time-pay=612, complete-payment=51, create-schedule-payment=184 and
process-schedule-pay=162. Activation and preview verification are DEV only.

Do not describe General Fund conversion tracking as live until this release
sequence and the DEV end-to-end check complete. No SMS or payment was created
during implementation verification.

Rollback: restore previous Lambda alias versions and frontend artifacts. Remove
only the General Fund template/host addition if necessary, preserving all other
AppConfig fields. Do not delete message, click or payment records.
